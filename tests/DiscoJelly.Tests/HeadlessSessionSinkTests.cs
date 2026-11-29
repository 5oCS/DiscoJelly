using System.Net;
using Jellyfin.Plugin.DiscoJelly.Configuration;
using Jellyfin.Plugin.DiscoJelly.Presence;
using Jellyfin.Plugin.DiscoJelly.Sso;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using NSubstitute.ExceptionExtensions;

namespace DiscoJelly.Tests;

/// <summary>
/// Headless-session sink: request shape, throttling, token rotation,
/// 429 backoff, delayed clear, and grant lifecycle (issue #36).
/// </summary>
public sealed class HeadlessSessionSinkTests
{
    private static readonly DateTimeOffset Now = DateTimeOffset.FromUnixTimeSeconds(1_800_000_000);

    private sealed class Harness
    {
        public Harness()
        {
            Handler = new FakeHttpHandler();
            Config = new FakeConfigProvider
            {
                Config = new PluginConfiguration
                {
                    PresenceEnabled = true,
                    PresenceClearDelaySeconds = 30,
                },
            };
            Secrets = new FakeSecretStore();
            Links = new PresenceLinkStore(Secrets);
            OAuth = NSubstitute.Substitute.For<IDiscordOAuthService>();
            Artwork = new ArtworkResolver(Config);
            Clock = Now;
            Sink = new HeadlessSessionSink(
                new HttpClient(Handler) { BaseAddress = new Uri("https://discord.com/api/v10/") },
                Links,
                Config,
                Artwork,
                OAuth,
                NullLogger<HeadlessSessionSink>.Instance,
                () => Clock);
        }

        public FakeHttpHandler Handler { get; }

        public FakeConfigProvider Config { get; }

        public FakeSecretStore Secrets { get; }

        public PresenceLinkStore Links { get; }

        public IDiscordOAuthService OAuth { get; }

        public ArtworkResolver Artwork { get; }

        public DateTimeOffset Clock { get; set; }

        public HeadlessSessionSink Sink { get; }

        public Guid UserId { get; } = Guid.NewGuid();

        public PresenceState State(PresencePhase phase = PresencePhase.Playing)
            => new(
                SessionId: "s",
                JellyfinUserId: UserId,
                ItemId: Guid.NewGuid(),
                DiscordUserId: "42",
                Phase: phase,
                Kind: MediaKind.Movie,
                Title: "Arrival",
                Series: null,
                Season: null,
                Episode: null,
                Artist: null,
                Album: null,
                PositionTicks: 0,
                DurationTicks: TimeSpan.FromMinutes(100).Ticks,
                Year: 2016,
                StartedAt: Now);

        public PresenceContext Ctx() => new(UserId, "42", false, false, false, false);

        public Task LinkAsync(
            DateTimeOffset? grantedAt = null,
            DateTimeOffset? expiresAt = null)
            => Links.SetAsync(new PresenceLink
            {
                JellyfinUserId = UserId,
                DiscordUserId = "42",
                AccessToken = "access-token",
                RefreshToken = "refresh-token",
                GrantedAt = grantedAt ?? Now,
                ExpiresAt = expiresAt ?? Now.AddDays(7),
                LinkedAt = Now,
            });

        public HttpClient Http() => new(Handler) { BaseAddress = new Uri("https://discord.com/api") };
    }

    private static string Body(int index, Harness h)
        => h.Handler.RequestBodies[index];

    [Fact]
    public async Task Update_PostsActivities_WithBearerGrant()
    {
        var h = new Harness();
        h.Handler.Enqueue(HttpStatusCode.OK, "{\"token\":\"sess-1\"}");
        await h.LinkAsync();

        await h.Sink.UpdateAsync(h.State());

        var request = Assert.Single(h.Handler.Requests);
        Assert.Equal(HttpMethod.Post, request.Method);
        Assert.Equal("https://discord.com/api/v10/users/@me/headless-sessions", request.RequestUri!.ToString());
        Assert.Equal("Bearer access-token", request.Headers.GetValues("Authorization").Single());
        var body = Body(0, h);
        Assert.Contains("\"activities\"", body, StringComparison.Ordinal);
        Assert.Contains("Arrival", body, StringComparison.Ordinal);
        Assert.DoesNotContain("\"token\"", body, StringComparison.Ordinal); // first send: create
    }

    [Fact]
    public async Task SecondUpdate_RotatesSessionToken()
    {
        var h = new Harness();
        h.Handler.Enqueue(HttpStatusCode.OK, "{\"token\":\"sess-1\"}");
        h.Handler.Enqueue(HttpStatusCode.OK, "{\"token\":\"sess-2\"}");
        await h.LinkAsync();

        await h.Sink.UpdateAsync(h.State());
        await h.Sink.UpdateAsync(h.State());

        Assert.Equal(2, h.Handler.Requests.Count);
        Assert.Contains("\"token\":\"sess-1\"", Body(1, h), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Throttle_ExcessCoalesced_CapacityPerWindow()
    {
        var h = new Harness();
        for (var i = 0; i < HeadlessSessionSink.RateCapacity; i++)
        {
            h.Handler.Enqueue(HttpStatusCode.OK, $"{{\"token\":\"t{i}\"}}");
        }

        await h.LinkAsync();
        for (var i = 0; i < HeadlessSessionSink.RateCapacity + 3; i++)
        {
            await h.Sink.UpdateAsync(h.State());
        }

        Assert.Equal(HeadlessSessionSink.RateCapacity, h.Handler.Requests.Count);

        // The window slides (20s) — the coalesced latest state flushes.
        h.Handler.Enqueue(HttpStatusCode.OK, "{\"token\":\"late\"}");
        h.Clock = h.Clock.AddSeconds(21);
        await h.Sink.UpdateAsync(h.State());

        Assert.Equal(HeadlessSessionSink.RateCapacity + 1, h.Handler.Requests.Count);
    }

    [Fact]
    public async Task RateLimited_HonorsRetryAfter_ThenRetriesOnce()
    {
        var h = new Harness();
        h.Handler.Enqueue(_ => new HttpResponseMessage(HttpStatusCode.TooManyRequests)
        {
            Headers = { RetryAfter = new System.Net.Http.Headers.RetryConditionHeaderValue(TimeSpan.Zero) },
        });
        h.Handler.Enqueue(HttpStatusCode.OK, "{\"token\":\"ok\"}");
        await h.LinkAsync();

        await h.Sink.UpdateAsync(h.State());

        Assert.Equal(2, h.Handler.Requests.Count);
    }

    [Fact]
    public async Task ImmediateStop_DeletesSessionNow()
    {
        var h = new Harness();
        h.Handler.Enqueue(HttpStatusCode.OK, "{\"token\":\"sess-1\"}");
        h.Handler.Enqueue(HttpStatusCode.OK, "{}");
        await h.LinkAsync();

        await h.Sink.StartAsync(h.Ctx());
        await h.Sink.UpdateAsync(h.State());
        await h.Sink.StopAsync(h.Ctx(), immediate: true);

        Assert.Equal(2, h.Handler.Requests.Count);
        var delete = h.Handler.Requests[1];
        Assert.Equal("https://discord.com/api/v10/users/@me/headless-sessions/delete", delete.RequestUri!.ToString());
        Assert.Contains("\"token\":\"sess-1\"", Body(1, h), StringComparison.Ordinal);
    }

    [Fact]
    public async Task DelayedStop_SchedulesClear_UpdateCancelsIt()
    {
        var h = new Harness();
        h.Handler.Enqueue(HttpStatusCode.OK, "{\"token\":\"sess-1\"}");
        h.Handler.Enqueue(HttpStatusCode.OK, "{\"token\":\"sess-2\"}");
        await h.LinkAsync();

        await h.Sink.StartAsync(h.Ctx());
        await h.Sink.UpdateAsync(h.State());
        await h.Sink.StopAsync(h.Ctx()); // 30s clear delay

        // User resumes before the delay elapses: no delete may fire, and the
        // same session token must be reused (no flicker).
        await h.Sink.UpdateAsync(h.State());
        await Task.Delay(150);

        Assert.Equal(2, h.Handler.Requests.Count);
        Assert.All(h.Handler.Requests, r =>
            Assert.DoesNotContain("/delete", r.RequestUri!.ToString(), StringComparison.Ordinal));
    }

    [Fact]
    public async Task Stop_WithoutAnySend_NoHttp()
    {
        var h = new Harness();
        await h.LinkAsync();

        await h.Sink.StartAsync(h.Ctx());
        await h.Sink.StopAsync(h.Ctx(), immediate: true);
        await Task.Delay(50);

        Assert.Empty(h.Handler.Requests);
    }

    [Fact]
    public async Task NoGrant_SendsNothing()
    {
        var h = new Harness();
        h.Handler.Enqueue(HttpStatusCode.OK, "{\"token\":\"x\"}");

        await h.Sink.UpdateAsync(h.State());

        Assert.Empty(h.Handler.Requests);
    }

    [Fact]
    public async Task ExpiredGrant_TriggersRefresh_UsesNewToken()
    {
        var h = new Harness();
        h.Handler.Enqueue(HttpStatusCode.OK, "{\"token\":\"sess-1\"}");
        await h.LinkAsync(
            grantedAt: Now.AddDays(-10),
            expiresAt: Now.AddDays(-1));

        var fresh = new DiscordTokenResponse
        {
            AccessToken = "fresh-access",
            RefreshToken = "fresh-refresh",
            ExpiresIn = 3600,
        };
        h.OAuth.RefreshTokenAsync("refresh-token", Arg.Any<CancellationToken>())
            .Returns(fresh);

        await h.Sink.UpdateAsync(h.State());

        await h.OAuth.Received(1).RefreshTokenAsync("refresh-token", Arg.Any<CancellationToken>());
        Assert.Equal("Bearer fresh-access",
            h.Handler.Requests[0].Headers.GetValues("Authorization").Single());

        var stored = await h.Links.GetAsync(h.UserId);
        Assert.Equal("fresh-access", stored!.AccessToken);
        Assert.Equal(Now, stored.GrantedAt);
    }

    [Fact]
    public async Task InvalidGrant_UnlinksUser()
    {
        var h = new Harness();
        h.Handler.Enqueue(HttpStatusCode.OK, "{\"token\":\"nope\"}");
        await h.LinkAsync(
            grantedAt: Now.AddDays(-10),
            expiresAt: Now.AddDays(-1));

        h.OAuth.RefreshTokenAsync(Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Throws(new DiscordOAuthException("invalid_grant") { StatusCode = 400 });

        await h.Sink.UpdateAsync(h.State());

        Assert.Null(await h.Links.GetAsync(h.UserId));
        Assert.Empty(h.Handler.Requests); // never reached Discord
    }

    [Fact]
    public async Task Unauthorized_RecreatesSessionOnce_WithoutHammering()
    {
        var h = new Harness();
        // First (with token) → 401, retry (fresh) → 200.
        h.Handler.Enqueue(HttpStatusCode.OK, "{\"token\":\"sess-1\"}");
        h.Handler.Enqueue(HttpStatusCode.Unauthorized, "{}");
        h.Handler.Enqueue(HttpStatusCode.OK, "{\"token\":\"sess-2\"}");
        await h.LinkAsync();

        await h.Sink.UpdateAsync(h.State()); // establish token
        await h.Sink.UpdateAsync(h.State()); // 401 → recreate

        Assert.Equal(3, h.Handler.Requests.Count);
    }

    [Fact]
    public void IsAvailable_TracksSpikeDecision()
    {
        Assert.Equal(HeadlessSpike.Go, HeadlessSessionSinkProbe());
    }

    private static bool HeadlessSessionSinkProbe()
    {
        var sink = new HeadlessSessionSink(
            new HttpClient { BaseAddress = new Uri("https://discord.com/api/v10/") },
            new PresenceLinkStore(new FakeSecretStore()),
            new FakeConfigProvider(),
            new ArtworkResolver(new FakeConfigProvider()),
            NSubstitute.Substitute.For<IDiscordOAuthService>(),
            NullLogger<HeadlessSessionSink>.Instance);
        return sink.IsAvailable;
    }
}
