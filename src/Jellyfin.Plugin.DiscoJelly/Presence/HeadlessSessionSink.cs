using System.Collections.Concurrent;
using System.Text.Json;
using Jellyfin.Plugin.DiscoJelly.Configuration;
using Jellyfin.Plugin.DiscoJelly.Sso;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.DiscoJelly.Presence;

/// <summary>
/// Primary presence sink (M3.6/#36): per-user Discord Social SDK headless
/// sessions against <c>POST /users/@me/headless-sessions</c> (shape and
/// semantics cited in docs/research/headless-sessions.md — M3.1 GO).
///
/// Behaviour under test in HeadlessSessionSinkTests:
/// session token is carried and rotated on every response (a stale token
/// is rejected); sessions expire after 20 minutes and are recreated;
/// OAuth grants refresh at 80% of their lifetime; HTTP 429 honours
/// Retry-After and never hammers; StopAsync schedules the configured
/// clear delay and an Update cancels it; plugin shutdown clears
/// immediately. Rate limiting is a 5-per-20s token bucket per user with
/// excess updates coalesced to the newest state.
/// </summary>
public sealed class HeadlessSessionSink : IPresenceSink
{
    /// <summary>Headless session lifetime (research doc: 20 minutes).</summary>
    public static readonly TimeSpan SessionTtl = TimeSpan.FromMinutes(20);

    /// <summary>Recreate the session once older than this (80% of TTL).</summary>
    public static readonly TimeSpan SessionRefreshAt = TimeSpan.FromMinutes(14);

    /// <summary>Rate-limit window (research doc: 5 / 20s).</summary>
    public static readonly TimeSpan RateWindow = TimeSpan.FromSeconds(20);

    /// <summary>Sends allowed per window per user.</summary>
    public const int RateCapacity = 5;

    // Relative to the HttpClient BaseAddress (https://discord.com/api/v10/) —
    // no leading slash so the base's final segment is preserved.
    private const string HeadlessPath = "users/@me/headless-sessions";

    private readonly HttpClient _http;
    private readonly IPresenceLinkStore _links;
    private readonly IPluginConfigProvider _config;
    private readonly ArtworkResolver _artwork;
    private readonly IDiscordOAuthService _oauth;
    private readonly ILogger<HeadlessSessionSink> _logger;
    private readonly Func<DateTimeOffset> _now;
    private readonly object _gate = new();
    private readonly ConcurrentDictionary<Guid, UserSession> _sessions = new();

    /// <summary>
    /// Initializes a new instance of the <see cref="HeadlessSessionSink"/> class.
    /// </summary>
    /// <param name="http">Discord API client.</param>
    /// <param name="links">Presence link store.</param>
    /// <param name="config">Config provider.</param>
    /// <param name="artwork">Artwork resolver.</param>
    /// <param name="oauth">OAuth service (grant refresh/revoke).</param>
    /// <param name="logger">Logger.</param>
    public HeadlessSessionSink(
        HttpClient http,
        IPresenceLinkStore links,
        IPluginConfigProvider config,
        ArtworkResolver artwork,
        IDiscordOAuthService oauth,
        ILogger<HeadlessSessionSink> logger)
        : this(http, links, config, artwork, oauth, logger, () => DateTimeOffset.UtcNow)
    {
    }

    /// <summary>Test seam: injected clock.</summary>
    internal HeadlessSessionSink(
        HttpClient http,
        IPresenceLinkStore links,
        IPluginConfigProvider config,
        ArtworkResolver artwork,
        IDiscordOAuthService oauth,
        ILogger<HeadlessSessionSink> logger,
        Func<DateTimeOffset> now)
    {
        _http = http;
        _links = links;
        _config = config;
        _artwork = artwork;
        _oauth = oauth;
        _logger = logger;
        _now = now;
    }

    /// <inheritdoc />
    public string Name => "headless-session";

    /// <inheritdoc />
    public bool IsAvailable => HeadlessSpike.Go;

    /// <inheritdoc />
    public Task StartAsync(PresenceContext ctx, CancellationToken ct = default)
    {
        // Sessions are created lazily on the first send — StartAsync only
        // marks the user as live so StopAsync knows there is something to
        // clear.
        GetOrAdd(ctx.JellyfinUserId);
        return Task.CompletedTask;
    }

    /// <inheritdoc />
    public async Task UpdateAsync(PresenceState state, CancellationToken ct = default)
    {
        var session = GetOrAdd(state.JellyfinUserId);
        await session.Gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            // A queued clear from a previous stop must not fire — the user
            // is active again.
            session.CancelClear();

            session.Pending = state;
            while (session.Pending is not null && session.Bucket.TryTake())
            {
                var next = session.Pending;
                session.Pending = null;
                if (next is null)
                {
                    break;
                }

                await SendAsync(session, next, ct).ConfigureAwait(false);
            }
        }
        finally
        {
            session.Gate.Release();
        }
    }

    /// <inheritdoc />
    public async Task StopAsync(PresenceContext ctx, bool immediate = false, CancellationToken ct = default)
    {
        if (!_sessions.TryGetValue(ctx.JellyfinUserId, out var session))
        {
            return;
        }

        await session.Gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            // A stop after unplayed updates has nothing to clear.
            if (session.Token is null && !session.StartedSent)
            {
                return;
            }

            // Whatever is still pending goes out now: a stop must not be
            // swallowed by the rate window.
            if (session.Pending is not null)
            {
                var pending = session.Pending;
                session.Pending = null;
                await SendAsync(session, pending, ct).ConfigureAwait(false);
            }

            if (immediate)
            {
                session.CancelClear();
                await ClearAsync(session, ctx, CancellationToken.None).ConfigureAwait(false);
                return;
            }

            var delay = TimeSpan.FromSeconds(
                Math.Clamp(_config.Current.PresenceClearDelaySeconds, 0, 3600));
            session.ScheduleClear(async token =>
                await ClearAsync(session, ctx, token).ConfigureAwait(false), delay, _logger);
        }
        finally
        {
            session.Gate.Release();
        }
    }

    /// <summary>Test/ops hook: number of tracked per-user sessions.</summary>
    internal int SessionCount => _sessions.Count;

    private UserSession GetOrAdd(Guid userId)
        => _sessions.GetOrAdd(userId, _ => new UserSession(() => _now(), RateCapacity, RateWindow));

    private async Task SendAsync(UserSession session, PresenceState state, CancellationToken ct)
    {
        if (state.DiscordUserId is null)
        {
            return;
        }

        var link = await _links.GetAsync(state.JellyfinUserId, ct).ConfigureAwait(false);
        if (link is null || link.DiscordUserId != state.DiscordUserId)
        {
            // Unlinked mid-flight — nothing to publish.
            return;
        }

        if (link.ExpiresAt is null || link.GrantedAt is null)
        {
            return;
        }

        var now = _now();
        var lifetime = link.ExpiresAt.Value - link.GrantedAt.Value;
        var refreshAt = link.GrantedAt.Value + TimeSpan.FromTicks(lifetime.Ticks * 8 / 10);
        if (now >= refreshAt)
        {
            var refreshed = await RefreshGrantAsync(link, ct).ConfigureAwait(false);
            if (refreshed is null)
            {
                return; // RefreshGrantAsync already dropped the dead link.
            }

            link = refreshed;
        }

        var activity = BuildActivity(state);
        using var request = new HttpRequestMessage(HttpMethod.Post, HeadlessPath);
        request.Content = new StringContent(
            JsonSerializer.Serialize(session.Token is null
                ? new Dictionary<string, object?> { ["activities"] = new[] { activity } }
                : new Dictionary<string, object?> { ["activities"] = new[] { activity }, ["token"] = session.Token }),
            System.Text.Encoding.UTF8,
            "application/json");
        request.Headers.TryAddWithoutValidation("Authorization", "Bearer " + link.AccessToken);

        using var response = await _http.SendAsync(request, ct).ConfigureAwait(false);

        if (response.StatusCode == System.Net.HttpStatusCode.TooManyRequests)
        {
            var retryAfter = ReadRetryAfter(response);
            _logger.LogWarning(
                "Headless session 429 for user {User}; backing off {Delay}s.",
                state.JellyfinUserId, retryAfter.TotalSeconds);
            await Task.Delay(retryAfter, ct).ConfigureAwait(false);
            using var retry = new HttpRequestMessage(HttpMethod.Post, HeadlessPath)
            {
                Content = request.Content
            };
            retry.Headers.TryAddWithoutValidation("Authorization", "Bearer " + link.AccessToken);
            using var retryResponse = await _http.SendAsync(retry, ct).ConfigureAwait(false);
            if (!retryResponse.IsSuccessStatusCode)
            {
                _logger.LogWarning(
                    "Headless session retry failed with {Status} for user {User}.",
                    (int)retryResponse.StatusCode, state.JellyfinUserId);
                return;
            }

            await StoreTokenAsync(session, retryResponse, ct).ConfigureAwait(false);
            session.StartedSent = true;
            return;
        }

        if (response.StatusCode == System.Net.HttpStatusCode.Unauthorized ||
            response.StatusCode == System.Net.HttpStatusCode.Forbidden)
        {
            // Stale session token or dead grant — recreate once without the
            // token; never hammer.
            if (session.Token is not null)
            {
                session.Token = null;
                session.CreatedAt = null;
                await SendAsync(session, state, ct).ConfigureAwait(false);
            }
            else
            {
                _logger.LogWarning(
                    "Headless session rejected ({Status}) for user {User} — check the stored grant.",
                    (int)response.StatusCode, state.JellyfinUserId);
            }

            return;
        }

        if (!response.IsSuccessStatusCode)
        {
            _logger.LogWarning(
                "Headless session send failed with {Status} for user {User}.",
                (int)response.StatusCode, state.JellyfinUserId);
            return;
        }

        await StoreTokenAsync(session, response, ct).ConfigureAwait(false);
        session.StartedSent = true;
    }

    private async Task StoreTokenAsync(UserSession session, HttpResponseMessage response, CancellationToken ct)
    {
        var body = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
        session.Token = TryReadToken(body);
        session.CreatedAt = _now();
    }

    private static string? TryReadToken(string body)
    {
        if (string.IsNullOrWhiteSpace(body))
        {
            return null;
        }

        try
        {
            using var doc = JsonDocument.Parse(body);
            return doc.RootElement.TryGetProperty("token", out var token)
                ? token.GetString()
                : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static TimeSpan ReadRetryAfter(HttpResponseMessage response)
    {
        if (response.Headers.TryGetValues("Retry-After", out var values))
        {
            foreach (var value in values)
            {
                if (double.TryParse(value, System.Globalization.NumberStyles.Float,
                        System.Globalization.CultureInfo.InvariantCulture, out var seconds))
                {
                    return TimeSpan.FromSeconds(Math.Clamp(seconds, 0, 60));
                }
            }
        }

        return TimeSpan.FromSeconds(1);
    }

    private Dictionary<string, object?> BuildActivity(PresenceState state)
    {
        var poster = _artwork.Resolve(state.ItemId, _now());
        var payload = PresenceMapper.ToActivity(state, poster, _now());
        return PrivacyFilter.Apply(payload).ToDictionary(
            kv => kv.Key,
            kv => kv.Value,
            StringComparer.Ordinal);
    }

    private async Task<PresenceLink?> RefreshGrantAsync(PresenceLink link, CancellationToken ct)
    {
        if (string.IsNullOrEmpty(link.RefreshToken))
        {
            _logger.LogWarning(
                "Presence grant for user {User} expired and has no refresh token; unlinking.",
                link.JellyfinUserId);
            await _links.DeleteAsync(link.JellyfinUserId, ct).ConfigureAwait(false);
            return null;
        }

        try
        {
            var fresh = await _oauth.RefreshTokenAsync(link.RefreshToken, ct).ConfigureAwait(false);
            var updated = link with
            {
                AccessToken = fresh.AccessToken,
                RefreshToken = string.IsNullOrEmpty(fresh.RefreshToken)
                    ? link.RefreshToken
                    : fresh.RefreshToken,
                GrantedAt = _now(),
                ExpiresAt = _now() + TimeSpan.FromSeconds(fresh.ExpiresIn)
            };
            await _links.SetAsync(updated, ct).ConfigureAwait(false);
            return updated;
        }
        catch (DiscordOAuthException ex) when (ex.StatusCode == 400)
        {
            // invalid_grant: Discord considers the grant dead — drop the
            // link (fires Unlinked, tracker clears, no hammering).
            _logger.LogWarning(
                "Presence grant refresh rejected for user {User}; unlinking.",
                link.JellyfinUserId);
            await _links.DeleteAsync(link.JellyfinUserId, ct).ConfigureAwait(false);
            return null;
        }
        catch (DiscordOAuthException ex)
        {
            _logger.LogWarning(ex, "Presence grant refresh failed transiently.");
            return null;
        }
    }

    private async Task ClearAsync(UserSession session, PresenceContext ctx, CancellationToken ct)
    {
        if (session.Token is null)
        {
            return;
        }

        var token = session.Token;
        session.Token = null;
        session.CreatedAt = null;
        session.StartedSent = false;

        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, HeadlessPath + "/delete");
            request.Content = new StringContent(
                JsonSerializer.Serialize(new Dictionary<string, string> { ["token"] = token }),
                System.Text.Encoding.UTF8,
                "application/json");
            using var response = await _http.SendAsync(request, ct).ConfigureAwait(false);
            _logger.LogDebug(
                "Headless session cleared for user {User}: {Status}.",
                ctx.JellyfinUserId, (int)response.StatusCode);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
        {
            _logger.LogDebug(ex, "Headless session clear failed (best effort).");
        }
    }

    private sealed class UserSession
    {
        private readonly Func<DateTimeOffset> _now;
        private CancellationTokenSource? _clearCts;
        private int _generation;

        public UserSession(Func<DateTimeOffset> now, int capacity, TimeSpan window)
        {
            _now = now;
            Bucket = new TokenBucket(capacity, window, now);
        }

        public SemaphoreSlim Gate { get; } = new(1, 1);

        public TokenBucket Bucket { get; }

        public string? Token { get; set; }

        public DateTimeOffset? CreatedAt { get; set; }

        public PresenceState? Pending { get; set; }

        public bool StartedSent { get; set; }

        /// <summary>Bumped on every update/cancel so a clear that raced past
        /// its delay can tell it is stale and abort.</summary>
        public int Generation => Volatile.Read(ref _generation);

        public void CancelClear()
        {
            Interlocked.Increment(ref _generation);
            _clearCts?.Cancel();

            // Deliberately not disposed: a clear task may still hold the
            // token, and Dispose-then-use races are noisier than the tiny
            // CTS we would reclaim (it is collected with the task).
            _clearCts = null;
        }

        public void ScheduleClear(
            Func<CancellationToken, Task> clear, TimeSpan delay, ILogger logger)
        {
            CancelClear();
            var generation = _generation;

            if (delay <= TimeSpan.Zero)
            {
                _ = Task.Run(() => RunClearIfCurrentAsync(generation, clear));
                return;
            }

            var cts = new CancellationTokenSource();
            _clearCts = cts;
            _ = Task.Run(async () =>
            {
                try
                {
                    await Task.Delay(delay, cts.Token).ConfigureAwait(false);
                    await RunClearIfCurrentAsync(generation, clear).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    // An update arrived — the clear is intentionally dropped.
                }
                catch (Exception ex)
                {
                    logger.LogWarning(ex, "Scheduled presence clear failed.");
                }
            });
        }

        private async Task RunClearIfCurrentAsync(
            int generation, Func<CancellationToken, Task> clear)
        {
            if (generation != Generation)
            {
                return;
            }

            // Serialize with in-flight updates so the clear cannot wipe a
            // token that was just rotated.
            await Gate.WaitAsync().ConfigureAwait(false);
            try
            {
                if (generation != Generation)
                {
                    return;
                }

                await clear(CancellationToken.None).ConfigureAwait(false);
            }
            finally
            {
                Gate.Release();
            }
        }
    }
}
