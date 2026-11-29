using System.Collections.Concurrent;
using Jellyfin.Plugin.DiscoJelly.Configuration;
using Jellyfin.Plugin.DiscoJelly.Presence;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.Audio;
using MediaBrowser.Controller.Entities.TV;
using MediaBrowser.Controller.Entities.Movies;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.Session;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.DiscoJelly.Tracking;

/// <summary>
/// Jellyfin playback → presence pipeline (M3.3/#33): subscribes to
/// PlaybackStart / PlaybackProgress / PlaybackStopped, keeps one presence
/// session per (play session, user), and drives the sink through the
/// decision layer. Event handlers never throw into Jellyfin's event bus and
/// never block it: work runs on the thread pool, sink calls are serialized
/// per user.
///
/// Progress semantics (asserted by PlaybackTimelineTests):
/// automated ticks are ignored (Jellyfin generates them server-side);
/// position comes from client-reported ticks, never wall time (2× playback
/// stays correct); pause gaps emit nothing (delta 0 = no state change);
/// backward seeks reset the baseline and emit once; stalls (no progress for
/// N seconds) simply produce no updates; stopping emits Stopped and lets
/// the sink apply the configured clear delay.
/// </summary>
public sealed class PlaybackTracker : IHostedService
{
    /// <summary>A stopped presence resumes as the same session when the same
    /// item restarts within this window (no flicker on back-to-back episodes
    /// or a quick pause/stop/start).</summary>
    public static readonly TimeSpan ResumeWindow = TimeSpan.FromMinutes(5);

    private readonly IPluginConfigProvider _config;
    private readonly ISessionManager _sessions;
    private readonly IPresenceLinkStore _links;
    private readonly SinkSelector _selector;
    private readonly PresenceDecision _decision;
    private readonly ArtworkResolver _artwork;
    private readonly ILogger<PlaybackTracker> _logger;

    private readonly object _gate = new();
    private readonly object _inflightGate = new();
    private readonly List<Task> _inflight = new();
    private readonly Dictionary<string, PlaybackEntry> _entries = new();
    private readonly Dictionary<Guid, UserPipeline> _users = new();
    private readonly ConcurrentDictionary<Guid, string?> _discordIdCache = new();

    /// <summary>
    /// Initializes a new instance of the <see cref="PlaybackTracker"/> class.
    /// </summary>
    /// <param name="config">Config provider.</param>
    /// <param name="links">Presence link store.</param>
    /// <param name="selector">Sink preference order.</param>
    /// <param name="decision">Decision layer.</param>
    /// <param name="artwork">Artwork resolver.</param>
    /// <param name="logger">Logger.</param>
    public PlaybackTracker(
        IPluginConfigProvider config,
        ISessionManager sessions,
        IPresenceLinkStore links,
        SinkSelector selector,
        PresenceDecision decision,
        ArtworkResolver artwork,
        ILogger<PlaybackTracker> logger)
    {
        _config = config;
        _sessions = sessions;
        _links = links;
        _selector = selector;
        _decision = decision;
        _artwork = artwork;
        _logger = logger;
        _links.Linked += OnLinked;
        _links.Unlinked += OnUnlinked;
    }

    /// <summary>Most recent decision per user — the admin "why is nothing
    /// showing" answer (M3.8/#38 status API).</summary>
    public IReadOnlyDictionary<Guid, (PresenceAction Action, PresenceAction Reason)> LastDecisions
    {
        get
        {
            lock (_gate)
            {
                return _users.ToDictionary(
                    u => u.Key,
                    u => u.Value.LastDecision);
            }
        }
    }

    /// <inheritdoc />
    public Task StartAsync(CancellationToken cancellationToken)
    {
        Attach(_sessions);
        return Task.CompletedTask;
    }

    /// <inheritdoc />
    public Task StopAsync(CancellationToken cancellationToken)
    {
        Detach(_sessions);

        // Shutdown: clear what we published, immediately — a stale activity
        // outliving the server is worse than a missing one.
        List<UserPipeline> active;
        lock (_gate)
        {
            active = _users.Values.Where(u => u.Started).ToList();
            _entries.Clear();
        }

        foreach (var user in active)
        {
            try
            {
                user.Gate.Wait(cancellationToken);
                if (user.Sink is not null && user.Context is not null)
                {
                    user.Sink.StopAsync(user.Context, immediate: true, cancellationToken)
                        .GetAwaiter().GetResult();
                }
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Presence clear on shutdown failed for a user");
            }
            finally
            {
                user.Gate.Release();
            }
        }

        return Task.CompletedTask;
    }

    /// <summary>Subscribe to Jellyfin's playback events.</summary>
    /// <param name="sessions">Session manager.</param>
    public void Attach(ISessionManager sessions)
    {
        sessions.PlaybackStart += OnPlaybackStart;
        sessions.PlaybackProgress += OnPlaybackProgress;
        sessions.PlaybackStopped += OnPlaybackStopped;
    }

    /// <summary>Unsubscribe (test teardown / host shutdown).</summary>
    /// <param name="sessions">Session manager.</param>
    public void Detach(ISessionManager sessions)
    {
        sessions.PlaybackStart -= OnPlaybackStart;
        sessions.PlaybackProgress -= OnPlaybackProgress;
        sessions.PlaybackStopped -= OnPlaybackStopped;
    }

    /// <summary>
    /// Force-clear one user's presence right now (used by unlink — M3.7/#37:
    /// unlinking must not wait for the next stop event).
    /// </summary>
    /// <param name="jellyfinUserId">Jellyfin user id.</param>
    /// <returns>Task.</returns>
    public async Task ClearUserAsync(Guid jellyfinUserId)
    {
        UserPipeline? user;
        lock (_gate)
        {
            _users.TryGetValue(jellyfinUserId, out user);
        }

        if (user is null || !user.Started || user.Sink is null || user.Context is null)
        {
            return;
        }

        await user.Gate.WaitAsync().ConfigureAwait(false);
        try
        {
            if (user.Sink is not null && user.Context is not null)
            {
                await user.Sink.StopAsync(user.Context, immediate: true).ConfigureAwait(false);
            }

            user.Started = false;
        }
        finally
        {
            user.Gate.Release();
        }
    }

    private void OnPlaybackStart(object? sender, PlaybackProgressEventArgs e)
        => Handle(e, isStart: true, isStop: false);

    private void OnPlaybackProgress(object? sender, PlaybackProgressEventArgs e)
        => Handle(e, isStart: false, isStop: false);

    private void OnPlaybackStopped(object? sender, PlaybackStopEventArgs e)
        => Handle(e, isStart: false, isStop: true);

    private void Handle(PlaybackProgressEventArgs e, bool isStart, bool isStop)
    {
        // Fire-and-forget: Jellyfin raises these synchronously; never block
        // or throw into its event bus.
        RunTracked(async () =>
        {
            try
            {
                await ProcessAsync(e, isStart, isStop).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Presence pipeline failed for a playback event");
            }
        });
    }

    /// <summary>
    /// Test seam: waits for every dispatched pipeline task (bounded book —
    /// production impact is a fixed-size list append). Lets tests raise a
    /// Jellyfin event and deterministically observe its effects.
    /// </summary>
    /// <returns>Completes when all in-flight dispatches have finished.</returns>
    public Task WhenProcessedAsync()
    {
        lock (_inflightGate)
        {
            return Task.WhenAll(_inflight);
        }
    }

    private void RunTracked(Func<Task> op)
    {
        Task task;
        lock (_inflightGate)
        {
            task = Task.Run(op);
            _inflight.Add(task);

            // Keep the book bounded: only the most recent dispatches matter.
            if (_inflight.Count > 128)
            {
                _inflight.RemoveRange(0, _inflight.Count - 128);
            }

            // Drop completed tasks opportunistically.
            _inflight.RemoveAll(static t => t.IsCompleted);
        }
    }

    private async Task ProcessAsync(PlaybackProgressEventArgs e, bool isStart, bool isStop)
    {
        if (e.Item is null || e.Users is null || e.Users.Count == 0)
        {
            return;
        }

        // Server-generated theme playback is never presence-worthy (both the
        // webhook plugin and jellyfin-rpc filter it — research doc).
        if (e.Item.IsThemeMedia)
        {
            return;
        }

        var cfg = _config.Current;
        var kind = Classify(e.Item);
        var playSession = e.PlaySessionId ?? e.Session?.Id ?? e.Item.Id.ToString();
        var now = DateTimeOffset.UtcNow;

        foreach (var user in e.Users)
        {
            if (user is null)
            {
                continue;
            }

            await ProcessUserAsync(
                user.Id, cfg, kind, e, playSession, isStart, isStop, now).ConfigureAwait(false);
        }
    }

    private async Task ProcessUserAsync(
        Guid userId,
        PluginConfiguration cfg,
        MediaKind kind,
        PlaybackProgressEventArgs e,
        string playSession,
        bool isStart,
        bool isStop,
        DateTimeOffset now)
    {
        var item = e.Item!;
        var key = $"{playSession}:{userId}";
        var reported = Math.Max(0, e.PlaybackPositionTicks ?? 0);

        string sessionId;
        long display;
        PresencePhase phase;

        lock (_gate)
        {
            if (isStart || !_entries.TryGetValue(key, out var entry))
            {
                entry = new PlaybackEntry();
                _entries[key] = entry;
            }

            if (isStart)
            {
                // Resume within the window keeps the same presence session id
                // so pause/stop/start does not flicker.
                if (TryResume(userId, item.Id, now, out var resumedSession, out var resumedStart))
                {
                    entry.SessionId = resumedSession;
                    entry.StartedAt = resumedStart;
                }
                else
                {
                    entry.SessionId = Guid.NewGuid().ToString("N");
                    entry.StartedAt = now;
                }

                entry.BaselineTicks = reported;
                entry.LastTicks = reported;
                entry.Paused = false;
                entry.ItemId = item.Id;
            }
            else if (!isStop)
            {
                // Jellyfin generates automated ticks server-side (resume
                // sync, trickplay) — they are not the user's position.
                if (e.IsAutomated)
                {
                    return;
                }

                var transitioned = e.IsPaused != entry.Paused;
                if (transitioned)
                {
                    entry.Paused = e.IsPaused;
                }

                var delta = reported - entry.LastTicks;
                if (!transitioned && delta == 0)
                {
                    // Pause gap or stall: nothing changed, emit nothing.
                    return;
                }

                if (delta < 0)
                {
                    // Backward seek: reset the baseline, emit once.
                    entry.BaselineTicks = reported;
                }

                entry.LastTicks = reported;
            }

            sessionId = entry.SessionId;

            // Displayed position is the client's latest reported ticks —
            // "displayed position comes from ticks, not wall time" (#33).
            display = entry.LastTicks;
            phase = entry.Paused ? PresencePhase.Paused : PresencePhase.Playing;
        }

        var ctx = await BuildContextAsync(userId, item, cfg).ConfigureAwait(false);
        var state = new PresenceState(
            SessionId: sessionId,
            JellyfinUserId: userId,
            ItemId: item.Id,
            DiscordUserId: ctx.DiscordUserId,
            Phase: isStop ? PresencePhase.Stopped : phase,
            Kind: kind,
            Title: item.Name ?? string.Empty,
            Series: item is Episode ep ? ep.SeriesName : null,
            Season: item.ParentIndexNumber,
            Episode: item.IndexNumber,
            Artist: item is Audio audio ? audio.Artists.FirstOrDefault() ?? audio.Name : null,
            Album: item is Audio songAlbum && !string.IsNullOrEmpty(songAlbum.Album)
                ? songAlbum.Album
                : null,
            PositionTicks: isStop ? Math.Max(0, e.PlaybackPositionTicks ?? display) : display,
            DurationTicks: item.RunTimeTicks ?? 0,
            Year: item.ProductionYear,
            StartedAt: GetStartedAt(key, now));

        var (action, reason) = _decision.Evaluate(ctx, state);

        var pipeline = GetPipeline(userId);
        pipeline.LastDecision = (action, reason);

        if (isStop)
        {
            // #33: emit the final Stopped state, then schedule the delayed
            // stop — Discord sees the session end, the sink clears after the
            // configured clear delay.
            if (pipeline.Started)
            {
                await PublishAsync(pipeline, ctx, state, reason).ConfigureAwait(false);
            }

            await ClearAsync(pipeline, ctx, reason, userId).ConfigureAwait(false);
        }
        else if (action == PresenceAction.Ok)
        {
            await PublishAsync(pipeline, ctx, state, reason).ConfigureAwait(false);
        }
        else
        {
            await ClearAsync(pipeline, ctx, reason, userId).ConfigureAwait(false);
        }

        if (isStop)
        {
            lock (_gate)
            {
                RememberStopped(userId, state.ItemId, state.SessionId, now, state.StartedAt);
                _entries.Remove(key);
            }
        }
    }

    private async Task PublishAsync(
        UserPipeline pipeline,
        PresenceContext ctx,
        PresenceState state,
        PresenceAction reason)
    {
        await pipeline.Gate.WaitAsync().ConfigureAwait(false);
        try
        {
            var sink = pipeline.Sink;
            if (!pipeline.Started || sink is null)
            {
                sink = _selector.Select(ctx) ?? NullSink.Instance;
                pipeline.Sink = sink;
                pipeline.Context = ctx;
                await sink.StartAsync(ctx).ConfigureAwait(false);
                pipeline.Started = true;
                _logger.LogDebug(
                    "Presence started via sink {Sink} for user {User} ({Reason})",
                    sink.Name, ctx.JellyfinUserId, reason);
            }

            await sink.UpdateAsync(state).ConfigureAwait(false);
        }
        finally
        {
            pipeline.Gate.Release();
        }
    }

    private async Task ClearAsync(
        UserPipeline pipeline,
        PresenceContext ctx,
        PresenceAction reason,
        Guid userId)
    {
        await pipeline.Gate.WaitAsync().ConfigureAwait(false);
        try
        {
            if (pipeline.Started && pipeline.Sink is not null)
            {
                // Normal stop keeps the configured delay; hard gates (opt-out,
                // privacy) still clear through the same path — the delay only
                // shortens staleness, it never prevents the clear.
                await pipeline.Sink.StopAsync(ctx, immediate: false).ConfigureAwait(false);
                _logger.LogDebug(
                    "Presence cleared for user {User}: {Reason}", userId, reason);
            }

            pipeline.Started = false;
            pipeline.Sink = null;
        }
        finally
        {
            pipeline.Gate.Release();
        }
    }

    private UserPipeline GetPipeline(Guid userId)
    {
        lock (_gate)
        {
            if (!_users.TryGetValue(userId, out var pipeline))
            {
                pipeline = new UserPipeline();
                _users[userId] = pipeline;
            }

            return pipeline;
        }
    }

    private DateTimeOffset GetStartedAt(string key, DateTimeOffset now)
    {
        lock (_gate)
        {
            return _entries.TryGetValue(key, out var entry) ? entry.StartedAt : now;
        }
    }

    private async Task<PresenceContext> BuildContextAsync(
        Guid userId, BaseItem item, PluginConfiguration cfg)
    {
        string? discordId;
        if (_discordIdCache.TryGetValue(userId, out var cached))
        {
            discordId = cached;
        }
        else
        {
            var link = await _links.GetAsync(userId).ConfigureAwait(false);
            discordId = link?.DiscordUserId;
            _discordIdCache[userId] = discordId;
        }

        var privateTags = cfg.PresencePrivateTags;
        var hasPrivateTag = item.Tags is { Length: > 0 } &&
            item.Tags.Any(t => privateTags.Contains(t, StringComparer.OrdinalIgnoreCase));

        return new PresenceContext(
            JellyfinUserId: userId,
            DiscordUserId: discordId,
            UserOptOut: cfg.PresenceOptOutUserIds.Contains(userId),
            ItemIsPrivate: item.IsHidden,
            HasPrivateTag: hasPrivateTag,
            HideFromResume: item.IsVirtualItem);
    }

    private void OnLinked(Guid userId)
    {
        // A fresh link only invalidates the cached Discord id — there is
        // nothing published to clear (NotLinked users never start).
        _discordIdCache.TryRemove(userId, out _);
    }

    private void OnUnlinked(Guid userId)
    {
        _discordIdCache.TryRemove(userId, out _);

        // Unlink must clear presence immediately (M3.7/#37), not wait for
        // the next stop event.
        RunTracked(async () =>
        {
            try
            {
                await ClearUserAsync(userId).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Immediate presence clear failed for user {User}", userId);
            }
        });
    }

    private static MediaKind Classify(BaseItem item)
    {
        if (item is Movie)
        {
            return MediaKind.Movie;
        }

        if (item is Episode)
        {
            return MediaKind.Episode;
        }

        if (item is Audio)
        {
            return MediaKind.Song;
        }

        // Deny-by-default: anything else is Unknown and never publishes.
        return MediaKind.Unknown;
    }

    private bool TryResume(
        Guid userId, Guid itemId, DateTimeOffset now,
        out string sessionId, out DateTimeOffset startedAt)
    {
        lock (_gate)
        {
            if (_stopped.TryGetValue(userId, out var last) &&
                last.ItemId == itemId &&
                now - last.StoppedAt <= ResumeWindow)
            {
                sessionId = last.SessionId;
                startedAt = last.StartedAt;
                return true;
            }
        }

        sessionId = string.Empty;
        startedAt = now;
        return false;
    }

    private void RememberStopped(
        Guid userId, Guid itemId, string sessionId, DateTimeOffset now, DateTimeOffset startedAt)
    {
        _stopped[userId] = (itemId, sessionId, now, startedAt);
    }

    private readonly Dictionary<Guid, (Guid ItemId, string SessionId, DateTimeOffset StoppedAt, DateTimeOffset StartedAt)> _stopped = new();

    private sealed class PlaybackEntry
    {
        public string SessionId { get; set; } = string.Empty;

        public Guid ItemId { get; set; }

        public long BaselineTicks { get; set; }

        public long LastTicks { get; set; }

        public bool Paused { get; set; }

        public DateTimeOffset StartedAt { get; set; }
    }

    private sealed class UserPipeline
    {
        public SemaphoreSlim Gate { get; } = new(1, 1);

        public IPresenceSink? Sink { get; set; }

        public PresenceContext? Context { get; set; }

        public bool Started { get; set; }

        public (PresenceAction Action, PresenceAction Reason) LastDecision { get; set; }
            = (PresenceAction.Ok, PresenceAction.NotLinked);
    }
}
