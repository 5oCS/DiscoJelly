using Jellyfin.Data;
using Jellyfin.Data.Enums;
using Jellyfin.Database.Implementations.Entities;
using Jellyfin.Database.Implementations.Enums;
using Jellyfin.Plugin.DiscoJelly.Audit;
using Jellyfin.Plugin.DiscoJelly.Configuration;
using Jellyfin.Plugin.DiscoJelly.Data;
using Jellyfin.Plugin.DiscoJelly.Onboarding;
using Jellyfin.Plugin.DiscoJelly.Sso;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.Session;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;

namespace DiscoJelly.Tests;

/// <summary>
/// M6.3 onboarding (issues #56): the full state-machine matrix —
/// duplicate pending, expiry, approve-creates+links+roles+password,
/// reject+cooldown, double-click idempotency, and the owner-role spoof
/// guard — plus message-id routing for the fixed button custom ids.
/// </summary>
public sealed class OnboardingTests : IDisposable
{
    private static readonly DateTimeOffset Start =
        new(2026, 12, 10, 0, 0, 0, TimeSpan.Zero);

    private const string OwnerRole = "777";
    private const string OtherRole = "888";
    private const string GuildId = "999000111";

    private readonly string _dir = Path.Combine(
        Path.GetTempPath(), "dj-onb-" + Guid.NewGuid().ToString("N"));

    private readonly DiscoJellyDatabase _db;
    private readonly FakeClock _clock;
    private readonly FakeConfigProvider _config = new();
    private readonly AuditLog _audit;
    private readonly SqliteLinkStore _links;
    private readonly PasswordTicketService _passwords;
    private readonly IUserManager _users = Substitute.For<IUserManager>();
    private readonly IRoleSyncService _roles = Substitute.For<IRoleSyncService>();
    private readonly FakeDelivery _delivery = new();
    private readonly OnboardingService _service;

    public OnboardingTests()
    {
        Directory.CreateDirectory(_dir);
        _db = new DiscoJellyDatabase(Path.Combine(_dir, "test.db"));
        new DiscoJellyMigrator(_db).Migrate();
        _clock = new FakeClock(Start);
        _audit = new AuditLog(_db, _config, _clock, NullLogger<AuditLog>.Instance);
        _links = new SqliteLinkStore(
            _db, () => _dir, NullLogger<SqliteLinkStore>.Instance);
        _passwords = new PasswordTicketService(
            _db, _config, _users, Substitute.For<ISessionManager>(), _audit, _clock);

        _config.Config.OnboardingOwnerRoleIds.Add(OwnerRole);

        // Memoized: every call returns the SAME instance so id assertions
        // against the created user stay stable across re-queries.
        User? created = null;
        _users.CreateUserAsync(Arg.Any<string>()).Returns(call =>
        {
            created ??= new User(
                call.Arg<string>(),
                "Jellyfin.Server.Implementations.Users.DefaultAuthenticationProvider",
                "Jellyfin.Server.Implementations.Users.DefaultPasswordResetProvider")
            {
                Id = Guid.NewGuid()
            };
            return created;
        });

        _service = new OnboardingService(
            _db, _users, _links, _roles, _passwords, _audit, _config,
            _delivery, _clock);
    }

    public void Dispose() => Directory.Delete(_dir, true);

    // --- request ----------------------------------------------------------

    [Fact]
    public async Task Request_CreatesPending_DeliversReview_RoutesMessageBack()
    {
        var outcome = await _service.RequestAsync(
            "42", "neo", GuildId, CancellationToken.None);

        Assert.Equal(RequestStatus.Pending, outcome.Status);
        Assert.Equal(1, _delivery.SendCalls);
        Assert.Equal(GuildId, _delivery.LastGuildId);

        // The review message id routes a button click back to the request.
        var requestId = await _service.GetRequestIdByMessageIdAsync("msg-1");
        Assert.NotNull(requestId);
        var request = await _service.GetRequestAsync(requestId!.Value);
        Assert.Equal(RequestState.Pending, request!.State);
        Assert.Equal("42", request.DiscordId);
        Assert.Equal(GuildId, request.GuildId);

        Assert.Null(await _service.GetRequestIdByMessageIdAsync("no-such-message"));

        var audits = await AuditRows();
        Assert.Contains(audits, a => a.Action == "onboarding_requested");
    }

    [Fact]
    public async Task Request_DuplicatePending_IsPoliteAndDoesNotReDeliver()
    {
        await _service.RequestAsync("42", "neo", GuildId, CancellationToken.None);
        var second = await _service.RequestAsync(
            "42", "neo", GuildId, CancellationToken.None);

        Assert.Equal(RequestStatus.AlreadyPending, second.Status);
        Assert.Equal(1, _delivery.SendCalls);
    }

    [Fact]
    public async Task Request_WhenDeliveryFails_RollsBackSoRetryWorks()
    {
        _delivery.NextDelivered = false;

        var failed = await _service.RequestAsync(
            "42", "neo", GuildId, CancellationToken.None);
        Assert.Equal(RequestStatus.ReviewUnavailable, failed.Status);

        _delivery.NextDelivered = true;
        var retry = await _service.RequestAsync(
            "42", "neo", GuildId, CancellationToken.None);
        Assert.Equal(RequestStatus.Pending, retry.Status);
    }

    [Fact]
    public async Task Request_AfterRejection_BlocksForCooldownThenAllows()
    {
        await _service.RequestAsync("42", "neo", GuildId, CancellationToken.None);
        var requestId = _delivery.LastRequest!.RequestId;
        await _service.DecideAsync(
            requestId, "1", new[] { OwnerRole }, approve: false,
            reason: "not yet", CancellationToken.None);

        var blocked = await _service.RequestAsync(
            "42", "neo", GuildId, CancellationToken.None);
        Assert.Equal(RequestStatus.OnCooldown, blocked.Status);
        Assert.Equal(Start.AddHours(24), blocked.CooldownUntil);

        _clock.Advance(TimeSpan.FromHours(24) + TimeSpan.FromSeconds(1));
        var allowed = await _service.RequestAsync(
            "42", "neo", GuildId, CancellationToken.None);
        Assert.Equal(RequestStatus.Pending, allowed.Status);
    }

    [Fact]
    public async Task Request_StalePending_AutoExpiresWithNotice()
    {
        await _service.RequestAsync("42", "neo", GuildId, CancellationToken.None);
        var staleId = _delivery.LastRequest!.RequestId;

        _clock.Advance(TimeSpan.FromHours(49));

        // Any later request sweeps the stale one first.
        await _service.RequestAsync("43", "trinity", GuildId, CancellationToken.None);

        var stale = await _service.GetRequestAsync(staleId);
        Assert.Equal(RequestState.Expired, stale!.State);

        var audits = await AuditRows();
        Assert.Contains(audits, a => a.Action == "onboarding_expired");
        Assert.Contains(
            _delivery.RequesterNotices,
            m => m.Contains("expired", StringComparison.OrdinalIgnoreCase));
    }

    // --- decisions --------------------------------------------------------

    [Fact]
    public async Task Decide_NonOwner_IsRejectedAndNothingHappens()
    {
        await _service.RequestAsync("42", "neo", GuildId, CancellationToken.None);
        var requestId = _delivery.LastRequest!.RequestId;

        var outcome = await _service.DecideAsync(
            requestId, "5", new[] { OtherRole }, approve: true,
            reason: null, CancellationToken.None);

        Assert.Equal(DecideStatus.NotAuthorized, outcome.Status);
        var request = await _service.GetRequestAsync(requestId);
        Assert.Equal(RequestState.Pending, request!.State);
        await _users.DidNotReceiveWithAnyArgs().CreateUserAsync(default!);
    }

    [Fact]
    public async Task Decide_NoOwnerRolesConfigured_FailsClosed()
    {
        _config.Config.OnboardingOwnerRoleIds.Clear();
        await _service.RequestAsync("42", "neo", GuildId, CancellationToken.None);
        var requestId = _delivery.LastRequest!.RequestId;

        var outcome = await _service.DecideAsync(
            requestId, "1", new[] { OwnerRole }, approve: true,
            reason: null, CancellationToken.None);

        Assert.Equal(DecideStatus.NotAuthorized, outcome.Status);
    }

    [Fact]
    public async Task Approve_CreatesUser_BindsDirectly_SyncsRoles_IssuesPassword()
    {
        await _service.RequestAsync("42", "neo", GuildId, CancellationToken.None);
        var requestId = _delivery.LastRequest!.RequestId;

        var outcome = await _service.DecideAsync(
            requestId, "1", new[] { OwnerRole }, approve: true,
            reason: null, CancellationToken.None);

        Assert.Equal(DecideStatus.Approved, outcome.Status);
        Assert.Equal("neo", outcome.Username);

        // User created exactly once, non-admin.
        await _users.Received(1).CreateUserAsync("neo");
        var created = await _users.CreateUserAsync("neo");
        await _users.Received(1).UpdateUserAsync(Arg.Any<User>());

        // Direct M6.1 bind — no code round trip.
        var entry = await _links.FindByDiscordUserAsync(
            "42", CancellationToken.None);
        Assert.NotNull(entry);
        Assert.Equal(created.Id, entry!.JellyfinUserId);

        // M2.6 mapping ran with a null known-role list (fetch from Discord).
        await _roles.Received(1).SyncAsync(
            Arg.Any<User>(), "42", null, Arg.Any<CancellationToken>());

        // M6.2 password setup ticket issued for the new user.
        var audits = await AuditRows();
        Assert.Contains(audits, a => a.Action == "password_issued");
        Assert.Contains(
            _delivery.RequesterNotices,
            m => m.Contains("Set your password", StringComparison.Ordinal));

        // Requester DM'd the welcome, request recorded as approved.
        Assert.Contains(audits, a => a.Action == "onboarding_approved");
        var request = await _service.GetRequestAsync(requestId);
        Assert.Equal(RequestState.Approved, request!.State);
        Assert.Equal("1", request.DecidedBy);
    }

    [Fact]
    public async Task Approve_EvenWhenSyncGrantsAdmin_ForcesNonAdmin()
    {
        // Simulate a mapping that would elevate the fresh account.
        _roles.When(r => r.SyncAsync(
                Arg.Any<User>(), Arg.Any<string>(), null,
                Arg.Any<CancellationToken>()))
            .Do(call => call.Arg<User>().SetPermission(
                PermissionKind.IsAdministrator, true));

        await _service.RequestAsync("42", "neo", GuildId, CancellationToken.None);
        var outcome = await _service.DecideAsync(
            _delivery.LastRequest!.RequestId, "1", new[] { OwnerRole },
            approve: true, reason: null, CancellationToken.None);

        Assert.Equal(DecideStatus.Approved, outcome.Status);
        var created = await _users.CreateUserAsync("neo");
        Assert.False(created.HasPermission(PermissionKind.IsAdministrator));
    }

    [Fact]
    public async Task Approve_UsernameCollision_GetsSuffix()
    {
        _users.GetUserByName("neo").Returns(new User(
            "neo",
            "Jellyfin.Server.Implementations.Users.DefaultAuthenticationProvider",
            "Jellyfin.Server.Implementations.Users.DefaultPasswordResetProvider"));

        await _service.RequestAsync("42", "neo", GuildId, CancellationToken.None);
        var outcome = await _service.DecideAsync(
            _delivery.LastRequest!.RequestId, "1", new[] { OwnerRole },
            approve: true, reason: null, CancellationToken.None);

        Assert.Equal(DecideStatus.Approved, outcome.Status);
        Assert.Equal("neo_2", outcome.Username);
        await _users.Received(1).CreateUserAsync("neo_2");
    }

    [Fact]
    public async Task Approve_DoubleClick_IsIdempotent()
    {
        await _service.RequestAsync("42", "neo", GuildId, CancellationToken.None);
        var requestId = _delivery.LastRequest!.RequestId;

        var first = await _service.DecideAsync(
            requestId, "1", new[] { OwnerRole }, approve: true,
            reason: null, CancellationToken.None);
        var second = await _service.DecideAsync(
            requestId, "1", new[] { OwnerRole }, approve: true,
            reason: null, CancellationToken.None);

        Assert.Equal(DecideStatus.Approved, first.Status);
        Assert.Equal(DecideStatus.AlreadyDecided, second.Status);
        await _users.Received(1).CreateUserAsync(Arg.Any<string>());
    }

    [Fact]
    public async Task Reject_DmsReason_SetsCooldown_Audits()
    {
        await _service.RequestAsync("42", "neo", GuildId, CancellationToken.None);
        var requestId = _delivery.LastRequest!.RequestId;

        var outcome = await _service.DecideAsync(
            requestId, "1", new[] { OwnerRole }, approve: false,
            reason: "try later", CancellationToken.None);

        Assert.Equal(DecideStatus.Rejected, outcome.Status);
        Assert.Contains(
            _delivery.RequesterNotices,
            m => m.Contains("rejected", StringComparison.OrdinalIgnoreCase)
                 && m.Contains("try later", StringComparison.Ordinal));

        var request = await _service.GetRequestAsync(requestId);
        Assert.Equal(RequestState.Rejected, request!.State);
        Assert.Equal(Start.AddHours(24), request.CooldownUntil);

        var audits = await AuditRows();
        Assert.Contains(audits, a => a.Action == "onboarding_rejected");
        await _users.DidNotReceiveWithAnyArgs().CreateUserAsync(default!);
    }

    [Fact]
    public async Task Decide_UnknownRequest_IsNotFound()
    {
        var outcome = await _service.DecideAsync(
            Guid.NewGuid(), "1", new[] { OwnerRole }, approve: true,
            reason: null, CancellationToken.None);
        Assert.Equal(DecideStatus.NotFound, outcome.Status);
    }

    // --- helpers ----------------------------------------------------------

    private sealed class FakeDelivery : IOnboardingDelivery
    {
        public bool NextDelivered { get; set; } = true;
        public int SendCalls { get; private set; }
        public string? LastGuildId { get; private set; }
        public OnboardingRequest? LastRequest { get; private set; }
        public List<string> RequesterNotices { get; } = new();

        public Task<ReviewDelivery> SendReviewAsync(
            OnboardingRequest request, string? guildId, CancellationToken ct)
        {
            SendCalls++;
            LastGuildId = guildId;
            LastRequest = request;
            return Task.FromResult(new ReviewDelivery(
                NextDelivered, UsedFallback: false,
                NextDelivered ? new[] { "msg-1" } : Array.Empty<string>()));
        }

        public Task<bool> NotifyRequesterAsync(
            string discordId, string message, CancellationToken ct)
        {
            RequesterNotices.Add(message);
            return Task.FromResult(true);
        }
    }

    private async Task<List<AuditRow>> AuditRows() =>
        (await _audit.RecentAsync(100, CancellationToken.None)).ToList();
}
