using Jellyfin.Plugin.DiscoJelly.Audit;
using Jellyfin.Plugin.DiscoJelly.Configuration;
using Jellyfin.Plugin.DiscoJelly.Data;
using Jellyfin.Plugin.DiscoJelly.Sso;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.Session;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;

namespace DiscoJelly.Tests;

/// <summary>
/// M6.2 password tickets (issues #55): hashed 32-byte tokens with a
/// 30-minute TTL, atomic single-use consumption, five-attempt lockout,
/// uniform anti-enumeration messages, revoke-sessions honoured, audit
/// rows, and the embedded set-password page.
/// </summary>
public sealed class PasswordTicketTests : IDisposable
{
    private static readonly DateTimeOffset Start =
        new(2026, 12, 5, 0, 0, 0, TimeSpan.Zero);

    private const string UniformMessage =
        "That password link is invalid or expired.";

    private readonly string _dir = Path.Combine(
        Path.GetTempPath(), "dj-ticket-" + Guid.NewGuid().ToString("N"));

    private readonly DiscoJellyDatabase _db;
    private readonly FakeClock _clock;
    private readonly FakeConfigProvider _config = new();
    private readonly AuditLog _audit;
    private readonly IUserManager _users = Substitute.For<IUserManager>();
    private readonly ISessionManager _sessions = Substitute.For<ISessionManager>();
    private readonly PasswordTicketService _tickets;

    public PasswordTicketTests()
    {
        Directory.CreateDirectory(_dir);
        _db = new DiscoJellyDatabase(Path.Combine(_dir, "test.db"));
        new DiscoJellyMigrator(_db).Migrate();
        _clock = new FakeClock(Start);
        _audit = new AuditLog(_db, _config, _clock, NullLogger<AuditLog>.Instance);
        _tickets = new PasswordTicketService(
            _db, _config, _users, _sessions, _audit, _clock);
    }

    public void Dispose() => Directory.Delete(_dir, true);

    // --- issue ------------------------------------------------------------

    [Fact]
    public async Task Issue_StoresOnlyHash_ReturnsUrlSafeTokenOnce()
    {
        var user = Guid.NewGuid();
        var token = await _tickets.IssueAsync(user, "discord:42", revokeSessions: true);

        // 32 random bytes as unpadded base64url: 43 chars, URL-safe.
        Assert.Equal(43, token.Length);
        Assert.All(token, c =>
            Assert.Contains(c, "ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz0123456789-_"));

        var stored = await QueryTickets();
        var row = Assert.Single(stored);
        Assert.Equal(64, row.token_hash.Length);
        Assert.DoesNotContain(token, row.token_hash, StringComparison.Ordinal);
        Assert.Equal(1, row.revoke_sessions);

        var audits = await AuditRows();
        Assert.Contains(audits, a => a.Action == "password_issued");
        Assert.DoesNotContain(audits, a => a.Details.Contains(token));
    }

    // --- consume ----------------------------------------------------------

    [Fact]
    public async Task SetPassword_ConsumesExactlyOnce()
    {
        var user = Guid.NewGuid();
        var token = await _tickets.IssueAsync(user, "system", revokeSessions: false);

        await _tickets.SetPasswordAsync(token, "correct-horse-battery");
        await _users.Received(1).ChangePassword(user, "correct-horse-battery");
        Assert.Empty(await QueryTickets());

        var ex = await Assert.ThrowsAsync<KeyNotFoundException>(
            () => _tickets.SetPasswordAsync(token, "another-password"));
        Assert.Equal(UniformMessage, ex.Message);
    }

    [Fact]
    public async Task SetPassword_RevokeSessionsFlag_Honoured()
    {
        var withRevoke = Guid.NewGuid();
        var without = Guid.NewGuid();
        var t1 = await _tickets.IssueAsync(withRevoke, "system", revokeSessions: true);
        var t2 = await _tickets.IssueAsync(without, "system", revokeSessions: false);

        await _tickets.SetPasswordAsync(t1, "password-one-long");
        await _tickets.SetPasswordAsync(t2, "password-two-long");

        await _sessions.Received(1).RevokeUserTokens(withRevoke, null);
        await _sessions.DidNotReceive().RevokeUserTokens(without, Arg.Any<string?>());
    }

    [Fact]
    public async Task SetPassword_AuditsPasswordReset()
    {
        var user = Guid.NewGuid();
        var token = await _tickets.IssueAsync(user, "system", revokeSessions: false);
        await _tickets.SetPasswordAsync(token, "correct-horse-battery");

        var audits = await AuditRows();
        Assert.Contains(audits, a => a.Action == "password_reset");
    }

    // --- expiry + lockout -------------------------------------------------

    [Fact]
    public async Task Peek_ExpiredTicket_UniformMessageAndRowSwept()
    {
        var user = Guid.NewGuid();
        var token = await _tickets.IssueAsync(user, "system", revokeSessions: false);

        _clock.Advance(TimeSpan.FromMinutes(31));

        var ex = await Assert.ThrowsAsync<KeyNotFoundException>(
            () => _tickets.PeekAsync(token));
        Assert.Equal(UniformMessage, ex.Message);

        // Issue-time sweep removes it on the next issue for that user.
        await _tickets.IssueAsync(user, "system", revokeSessions: false);
        var rows = await QueryTickets();
        Assert.Single(rows);
    }

    [Fact]
    public async Task RecordAttempt_LocksAfterFive_UniformUntilWindowPasses()
    {
        var user = Guid.NewGuid();
        var token = await _tickets.IssueAsync(user, "system", revokeSessions: false);

        for (var i = 0; i < 4; i++)
        {
            Assert.False(await _tickets.RecordAttemptAsync(token));
        }

        Assert.True(await _tickets.RecordAttemptAsync(token));

        var locked = await Assert.ThrowsAsync<KeyNotFoundException>(
            () => _tickets.PeekAsync(token));
        Assert.Equal(UniformMessage, locked.Message);

        _clock.Advance(TimeSpan.FromMinutes(15) + TimeSpan.FromSeconds(1));

        // Window elapsed: the ticket is usable again (attempts persist).
        var ticket = await _tickets.PeekAsync(token);
        Assert.Equal(user, ticket.UserId);
    }

    [Fact]
    public async Task UnknownExpiredAndConsumed_AreIndistinguishable()
    {
        var user = Guid.NewGuid();
        var expired = await _tickets.IssueAsync(user, "system", revokeSessions: false);
        var consumed = await _tickets.IssueAsync(user, "system", revokeSessions: false);
        await _tickets.SetPasswordAsync(consumed, "correct-horse-battery");
        _clock.Advance(TimeSpan.FromMinutes(31));

        var unknown = await Assert.ThrowsAsync<KeyNotFoundException>(
            () => _tickets.PeekAsync("not-a-real-token"));
        var old = await Assert.ThrowsAsync<KeyNotFoundException>(
            () => _tickets.PeekAsync(expired));
        var gone = await Assert.ThrowsAsync<KeyNotFoundException>(
            () => _tickets.PeekAsync(consumed));

        Assert.Equal(unknown.Message, old.Message);
        Assert.Equal(unknown.Message, gone.Message);
        Assert.Equal(UniformMessage, unknown.Message);
    }

    // --- revoke-all -------------------------------------------------------

    [Fact]
    public async Task RevokeAll_DropsOutstandingTicketsAndAudits()
    {
        var user = Guid.NewGuid();
        await _tickets.IssueAsync(user, "system", revokeSessions: false);
        await _tickets.IssueAsync(user, "system", revokeSessions: false);
        var other = Guid.NewGuid();
        var keep = await _tickets.IssueAsync(other, "system", revokeSessions: false);

        Assert.Equal(2, await _tickets.RevokeAllAsync(user, "admin:1"));
        Assert.DoesNotContain(
            await QueryTickets(), r => r.user_id == user.ToString());
        Assert.Single(await QueryTickets());

        // The other user's ticket is untouched.
        var ticket = await _tickets.PeekAsync(keep);
        Assert.Equal(other, ticket.UserId);

        var audits = await AuditRows();
        Assert.Contains(audits, a => a.Action == "password_tickets_revoked");
    }

    // --- page + endpoint --------------------------------------------------

    [Fact]
    public void Page_RendersFormWithHiddenToken()
    {
        var html = PasswordPage.Render("tok-abc", null);
        Assert.Contains("id=\"token\"", html);
        Assert.Contains("value=\"tok-abc\"", html);
        Assert.Contains("id=\"pwform\"", html);
        Assert.Contains("/DiscordAuth/Password", html);
    }

    [Fact]
    public void Page_ErrorViewIsGeneric_NoForm()
    {
        var html = PasswordPage.Render(null, UniformMessage);
        Assert.Contains(UniformMessage, html);
        Assert.DoesNotContain("id=\"pwform\"", html);
    }

    [Fact]
    public async Task Endpoint_WeakPassword_CountsTowardLockout()
    {
        var user = Guid.NewGuid();
        var token = await _tickets.IssueAsync(user, "system", revokeSessions: false);
        var controller = NewController();

        for (var i = 0; i < 4; i++)
        {
            var res = await controller.SetPassword(
                new DiscordAuthController.PasswordSetRequest(token, "short", "short"),
                CancellationToken.None);
            var bad = Assert.IsType<BadRequestObjectResult>(res);
            Assert.Contains("at least 8 characters", bad.Value!.ToString());
        }

        // Fifth weak attempt locks the ticket: even a strong password now
        // gets the uniform rejection.
        await controller.SetPassword(
            new DiscordAuthController.PasswordSetRequest(token, "short", "short"),
            CancellationToken.None);
        var locked = await controller.SetPassword(
            new DiscordAuthController.PasswordSetRequest(
                token, "a-strong-password", "a-strong-password"),
            CancellationToken.None);
        var lockedBad = Assert.IsType<BadRequestObjectResult>(locked);
        Assert.Contains(UniformMessage, lockedBad.Value!.ToString());
    }

    [Fact]
    public async Task Endpoint_HappyPath_SetsPasswordAndRevokesSessions()
    {
        var user = Guid.NewGuid();
        var token = await _tickets.IssueAsync(user, "system", revokeSessions: true);
        var controller = NewController();

        var res = await controller.SetPassword(
            new DiscordAuthController.PasswordSetRequest(
                token, "a-strong-password", "a-strong-password"),
            CancellationToken.None);

        Assert.IsType<OkObjectResult>(res);
        await _users.Received(1).ChangePassword(user, "a-strong-password");
        await _sessions.Received(1).RevokeUserTokens(user, null);
    }

    [Fact]
    public async Task Endpoint_PasswordPage_WithBadToken_RendersGenericError()
    {
        var controller = NewController();
        var res = await controller.SetPasswordPage("bogus-token", CancellationToken.None);

        var page = Assert.IsType<ContentResult>(res);
        Assert.Contains(UniformMessage, page.Content);
        Assert.DoesNotContain("id=\"pwform\"", page.Content);
    }

    private DiscordAuthController NewController() => new(
        new OAuthStateStore(NullLogger<OAuthStateStore>.Instance),
        Substitute.For<IDiscordOAuthService>(),
        new SsoHandoffStore(),
        Substitute.For<ILinkStore>(),
        new FakeSecretStore(),
        _config,
        _sessions,
        _users,
        Substitute.For<IRoleSyncService>(),
        _tickets,
        NullLogger<DiscordAuthController>.Instance)
    {
        ControllerContext = new Microsoft.AspNetCore.Mvc.ControllerContext()
    };

    // --- helpers ----------------------------------------------------------

    private async Task<List<(string token_hash, int revoke_sessions, string user_id)>>
        QueryTickets()
    {
        var rows = new List<(string, int, string)>();
        var conn = _db.Open();
        await using (conn.ConfigureAwait(false))
        {
            var cmd = conn.CreateCommand();
            cmd.CommandText =
                "SELECT token_hash, revoke_sessions, user_id FROM password_tickets";
            await using (var reader = await cmd.ExecuteReaderAsync())
            {
                while (await reader.ReadAsync())
                {
                    rows.Add((reader.GetString(0), reader.GetInt32(1), reader.GetString(2)));
                }
            }
        }

        return rows;
    }

    private async Task<List<AuditRow>> AuditRows() =>
        (await _audit.RecentAsync(100, CancellationToken.None)).ToList();
}
