using System.Text.Json;
using Jellyfin.Plugin.DiscoJelly.Authentication;
using Jellyfin.Plugin.DiscoJelly.Audit;
using Jellyfin.Plugin.DiscoJelly.Configuration;
using Jellyfin.Plugin.DiscoJelly.Data;
using Jellyfin.Plugin.DiscoJelly.Presence;
using Jellyfin.Plugin.DiscoJelly.Sso;
using Jellyfin.Database.Implementations.Entities;
using MediaBrowser.Controller.Library;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;

namespace DiscoJelly.Tests;

/// <summary>
/// M6.1 account linking (issues #54): hashed one-time link codes with a
/// 10-minute TTL, single-use claim, uniqueness in both directions, the
/// unlink cascade (presence grants + role re-evaluation), the audit trail,
/// and the one-time import of the legacy M2 sso-links.json file.
/// </summary>
public sealed class AccountLinkTests : IDisposable
{
    private static readonly DateTimeOffset Start =
        new(2026, 12, 1, 0, 0, 0, TimeSpan.Zero);

    private readonly string _dir = Path.Combine(
        Path.GetTempPath(), "dj-link-" + Guid.NewGuid().ToString("N"));

    private readonly DiscoJellyDatabase _db;
    private readonly FakeClock _clock;
    private readonly FakeConfigProvider _config = new();
    private readonly AuditLog _audit;
    private readonly IPresenceLinkStore _presence = Substitute.For<IPresenceLinkStore>();
    private readonly IRoleSyncService _roles = Substitute.For<IRoleSyncService>();
    private readonly IUserManager _users = Substitute.For<IUserManager>();
    private readonly SqliteLinkStore _links;
    private readonly AccountLinkService _service;

    public AccountLinkTests()
    {
        Directory.CreateDirectory(_dir);
        _db = new DiscoJellyDatabase(Path.Combine(_dir, "test.db"));
        new DiscoJellyMigrator(_db).Migrate();
        _clock = new FakeClock(Start);
        _audit = new AuditLog(_db, _config, _clock, NullLogger<AuditLog>.Instance);
        _links = new SqliteLinkStore(
            _db, () => _dir, NullLogger<SqliteLinkStore>.Instance);
        _service = new AccountLinkService(
            _db, _links, _presence, _roles, _users, _audit, _config, _clock);
    }

    public void Dispose()
    {
        Directory.Delete(_dir, true);
    }

    private Guid MockUser(string name = "alice")
    {
        var id = Guid.NewGuid();
        _users.GetUserById(id).Returns(new User(
            name,
            "Jellyfin.Server.Implementations.Users.DefaultAuthenticationProvider",
            "Jellyfin.Server.Implementations.Users.DefaultPasswordResetProvider"));
        return id;
    }

    private async Task<List<AuditRow>> AuditRows() =>
        (await _audit.RecentAsync(100, CancellationToken.None)).ToList();

    // --- Issue -------------------------------------------------------------

    [Fact]
    public async Task Issue_StoresOnlyAHash_NeverThePlaintext()
    {
        var user = MockUser();
        var code = await _service.IssueAsync(user, "system");

        Assert.Equal(8, code.Length);
        Assert.All(code, c =>
            Assert.Contains(c, "23456789ABCDEFGHJKMNPQRSTUVWXYZ"));

        // No plaintext in the database: codes are keyed by SHA-256.
        var stored = await QueryLinkCodes();
        var row = Assert.Single(stored);
        Assert.Equal(64, row.token_hash.Length);
        Assert.DoesNotContain(code, row.token_hash, StringComparison.OrdinalIgnoreCase);

        var audits = await AuditRows();
        Assert.Contains(audits, a => a.Action == "link_code_issued");
        Assert.DoesNotContain(audits, a => a.Details.Contains(code));
    }

    [Fact]
    public async Task Issue_WhenAlreadyLinked_Throws()
    {
        var user = MockUser();
        await _links.LinkAsync(user, "111", "d1", null);
        await Assert.ThrowsAsync<InvalidOperationException>(
            () => _service.IssueAsync(user, "system"));
    }

    [Fact]
    public async Task Issue_MissingUser_Throws()
    {
        await Assert.ThrowsAsync<ArgumentException>(
            () => _service.IssueAsync(Guid.NewGuid(), "system"));
    }

    // --- Claim -------------------------------------------------------------

    [Fact]
    public async Task Claim_HappyPath_CreatesLinkAndAuditsBothSteps()
    {
        var user = MockUser();
        var code = await _service.IssueAsync(user, "admin", issuedTo: "42");

        var entry = await _service.ClaimAsync(code, "42", "neo");

        Assert.Equal(user, entry.JellyfinUserId);
        Assert.Equal("42", entry.DiscordId);
        Assert.Equal("neo", entry.DiscordUsername);
        // The store stamps LinkedAt from the wall clock (no injected clock).
        Assert.True(
            (DateTimeOffset.UtcNow - entry.LinkedAt).Duration() < TimeSpan.FromMinutes(5),
            $"unexpected LinkedAt {entry.LinkedAt}");

        var audits = await AuditRows();
        Assert.Contains(audits, a => a.Action == "link_code_issued");
        var linked = Assert.Single(audits, a => a.Action == "linked");
        Assert.Equal("discord:42", linked.Actor);

        // Code table emptied by the claim.
        Assert.Empty(await QueryLinkCodes());
    }

    [Fact]
    public async Task Claim_IsSingleUse_SecondAttemptUniformlyRejected()
    {
        var user = MockUser();
        var code = await _service.IssueAsync(user, "admin");

        await _service.ClaimAsync(code, "42", "neo");
        var ex = await Assert.ThrowsAsync<KeyNotFoundException>(
            () => _service.ClaimAsync(code, "43", "morpheus"));
        Assert.Equal("That link code is invalid or expired.", ex.Message);
    }

    [Fact]
    public async Task Claim_ExpiredCode_SameMessageAsUnknownCode()
    {
        var user = MockUser();
        var code = await _service.IssueAsync(user, "admin");

        _clock.Advance(TimeSpan.FromMinutes(10) + TimeSpan.FromSeconds(1));

        var expired = await Assert.ThrowsAsync<KeyNotFoundException>(
            () => _service.ClaimAsync(code, "42", "neo"));

        var unknown = await Assert.ThrowsAsync<KeyNotFoundException>(
            () => _service.ClaimAsync("ZZZZZZZZ", "42", "neo"));

        // Anti-enumeration: expired and unknown are indistinguishable.
        Assert.Equal(unknown.Message, expired.Message);

        // The expired row was swept, not left behind.
        Assert.Empty(await QueryLinkCodes());
    }

    [Fact]
    public async Task Claim_DiscordTakenElsewhere_RejectsWithoutConsumingCode()
    {
        var first = MockUser("first");
        await _links.LinkAsync(first, "42", "neo", null);

        var second = MockUser("second");
        var code = await _service.IssueAsync(second, "admin");

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(
            () => _service.ClaimAsync(code, "42", "neo"));
        Assert.Contains("already linked to a different Jellyfin user", ex.Message);

        // The failed claim must not burn the code: a free Discord id works.
        var entry = await _service.ClaimAsync(code, "43", "trinity");
        Assert.Equal(second, entry.JellyfinUserId);
    }

    [Fact]
    public async Task Claim_WhenJellyfinUserLinkedMeanwhile_Rejects()
    {
        var user = MockUser();
        var code = await _service.IssueAsync(user, "admin");

        // Linked through a different channel after the code was issued.
        await _links.LinkAsync(user, "42", "neo", null);

        await Assert.ThrowsAsync<InvalidOperationException>(
            () => _service.ClaimAsync(code, "43", "trinity"));
    }

    [Fact]
    public async Task Claim_FlipsProvider_WhenSsoOnlyForLinked()
    {
        var user = MockUser();
        ((User)_users.GetUserById(user)!).AuthenticationProviderId =
            "Jellyfin.Server.Implementations.Users.DefaultAuthenticationProvider";
        _users.UpdateUserAsync(Arg.Any<User>()).Returns(Task.CompletedTask);
        _config.Config.SsoOnlyForLinked = true;

        var code = await _service.IssueAsync(user, "admin");
        await _service.ClaimAsync(code, "42", "neo");

        Assert.Equal(
            DiscoJellyAuthenticationProvider.ProviderId,
            ((User)_users.GetUserById(user)!).AuthenticationProviderId);
        await _users.Received(1).UpdateUserAsync(Arg.Any<User>());
    }

    // --- Unlink ------------------------------------------------------------

    [Fact]
    public async Task Unlink_ClearsPresenceReEvaluatesRolesAndAudits()
    {
        var user = MockUser();
        await _links.LinkAsync(user, "42", "neo", null);

        var ok = await _service.UnlinkAsync(user, "admin:42");

        Assert.True(ok);
        Assert.Null(await _links.FindByJellyfinUserAsync(user));

        // Presence grant cleared (M3.7).
        await _presence.Received(1).DeleteAsync(user, Arg.Any<CancellationToken>());

        // Role re-evaluation with an empty Discord role set (honours
        // RevokeOnRoleLoss inside the reconciler).
        await _roles.Received(1).SyncAsync(
            Arg.Any<User>(), "42",
            Arg.Is<IReadOnlyList<string>>(r => r.Count == 0),
            Arg.Any<CancellationToken>());

        var audits = await AuditRows();
        Assert.Contains(audits, a => a.Action == "unlinked");
    }

    [Fact]
    public async Task Unlink_WhenNotLinked_IsNoOp()
    {
        var user = MockUser();
        Assert.False(await _service.UnlinkAsync(user, "admin:42"));
        await _presence.DidNotReceive().DeleteAsync(
            Arg.Any<Guid>(), Arg.Any<CancellationToken>());
        Assert.Empty(await AuditRows());
    }

    // --- LinkStore (v2 + legacy import) -----------------------------------

    [Fact]
    public async Task LinkStore_UniqueInBothDirections()
    {
        var a = Guid.NewGuid();
        var b = Guid.NewGuid();
        await _links.LinkAsync(a, "42", "neo", null);

        // Same Jellyfin user re-link: idempotent update.
        await _links.LinkAsync(a, "42", "neo-v2", null);
        var entry = await _links.FindByJellyfinUserAsync(a);
        Assert.Equal("neo-v2", entry!.DiscordUsername);

        // Same Discord claimed by a different Jellyfin user: loud failure.
        await Assert.ThrowsAsync<InvalidOperationException>(
            () => _links.LinkAsync(b, "42", "morpheus", null));
    }

    [Fact]
    public async Task LinkStore_ImportsLegacyJsonOnceAndKeepsBackup()
    {
        var a = Guid.NewGuid();
        var b = Guid.NewGuid();
        var legacy = new List<LinkEntry>
        {
            new()
            {
                JellyfinUserId = a,
                DiscordId = "42",
                DiscordUsername = "neo",
                OriginalProviderId = null,
                LinkedAt = Start
            },
            new()
            {
                JellyfinUserId = b,
                DiscordId = "43",
                DiscordUsername = "trinity",
                OriginalProviderId = null,
                LinkedAt = Start
            }
        };
        File.WriteAllText(
            Path.Combine(_dir, "sso-links.json"),
            JsonSerializer.Serialize(legacy, new JsonSerializerOptions
            {
                WriteIndented = true,
                DefaultIgnoreCondition =
                    System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull
            }));

        // First store import: two links land, the file is renamed away.
        var first = new SqliteLinkStore(
            _db, () => _dir, NullLogger<SqliteLinkStore>.Instance);
        var imported = await first.GetAllAsync();
        Assert.Equal(2, imported.Count);
        Assert.False(File.Exists(Path.Combine(_dir, "sso-links.json")));
        Assert.True(File.Exists(Path.Combine(_dir, "sso-links.json.imported")));

        // A second store over the same table does not re-import.
        File.WriteAllText(
            Path.Combine(_dir, "sso-links.json"),
            JsonSerializer.Serialize(new List<LinkEntry>(), new JsonSerializerOptions()));
        var second = new SqliteLinkStore(
            _db, () => _dir, NullLogger<SqliteLinkStore>.Instance);
        Assert.Equal(2, (await second.GetAllAsync()).Count);
    }

    // --- Admin direct link (issue #101, B) --------------------------------

    [Fact]
    public async Task AdminLink_HappyPath_CreatesLink_AndAuditsAsAdmin()
    {
        var user = MockUser();

        var entry = await _service.AdminLinkAsync(user, "424242424242424242", "neo");

        Assert.Equal(user, entry.JellyfinUserId);
        Assert.Equal("424242424242424242", entry.DiscordId);
        Assert.Equal("neo", entry.DiscordUsername);

        var audits = await AuditRows();
        var linked = Assert.Single(audits, a => a.Action == "linked");
        Assert.Equal("admin", linked.Actor);
    }

    [Fact]
    public async Task AdminLink_UnknownJellyfinUser_Throws()
    {
        await Assert.ThrowsAsync<KeyNotFoundException>(
            () => _service.AdminLinkAsync(Guid.NewGuid(), "424242424242424242", null));
    }

    [Fact]
    public async Task AdminLink_MalformedDiscordId_Throws()
    {
        var user = MockUser();
        await Assert.ThrowsAsync<ArgumentException>(
            () => _service.AdminLinkAsync(user, "not-a-snowflake", null));
    }

    [Fact]
    public async Task AdminLink_DiscordTakenElsewhere_Throws()
    {
        var first = MockUser("first");
        await _links.LinkAsync(first, "424242424242424242", "neo", null);

        var second = MockUser("second");
        var ex = await Assert.ThrowsAsync<InvalidOperationException>(
            () => _service.AdminLinkAsync(second, "424242424242424242", "neo"));
        Assert.Contains("already linked to a different Jellyfin user", ex.Message);
    }

    [Fact]
    public async Task AdminLink_JellyfinTakenElsewhere_Throws()
    {
        var user = MockUser();
        await _links.LinkAsync(user, "424242424242424242", "neo", null);

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(
            () => _service.AdminLinkAsync(user, "434343434343434343", "trinity"));
        Assert.Contains("already linked to a different Discord account", ex.Message);
    }

    // --- helpers -----------------------------------------------------------

    private async Task<List<(string token_hash, string jellyfin_user_id)>> QueryLinkCodes()
    {
        var rows = new List<(string, string)>();
        var conn = _db.Open();
        await using (conn.ConfigureAwait(false))
        {
            var cmd = conn.CreateCommand();
            cmd.CommandText =
                "SELECT token_hash, jellyfin_user_id FROM link_codes";
            await using (var reader = await cmd.ExecuteReaderAsync())
            {
                while (await reader.ReadAsync())
                {
                    rows.Add((reader.GetString(0), reader.GetString(1)));
                }
            }
        }

        return rows;
    }
}
