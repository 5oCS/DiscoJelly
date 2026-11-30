using System.Threading.Channels;
using Jellyfin.Plugin.DiscoJelly.Configuration;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.Session;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.DiscoJelly.Gamification;

/// <summary>
/// Event → session → stats pipeline (issue #49).
///
/// <list type="bullet">
/// <item>subscribes to <c>ISessionManager.PlaybackStart/Progress/Stopped</c>
/// (the same payloads the <c>/Sessions/*/Playing*</c> REST endpoints raise);</item>
/// <item>feeds ordered tick samples through <see cref="PlaybackTimeCalculator"/>
/// (paused/seek/stall/clamp rules live there, not here);</item>
/// <item>writes through a <b>single-writer channel</b> — one consumer loop
/// owns all SQLite writes, so concurrent events can never interleave
/// transactions (WAL's one-writer rule is respected by construction);</item>
/// <item><b>orphan recovery</b> at start: rows left open by a crash are
/// closed (ended_at := started_at) and their credited ticks land in stats;</item>
/// <item><b>retention</b>: sessions older than
/// <c>GamificationRetentionMonths</c> are deleted monthly — aggregates are
/// lifetime and are never pruned;</item>
/// <item>after every stats write the <see cref="IAchievementUnlockSink"/>
/// hook fires (M5.4 wires AchievementService in); sink failures are logged,
/// never propagated — tracking must not break playback.</item>
/// </list>
/// Disabled via <c>GamificationEnabled</c> (default off): no subscription,
/// no writes.
/// </summary>
public sealed class PlaybackTrackingService : IHostedService
{
    private static readonly TimeSpan WriterDrainTimeout = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan RetentionInterval = TimeSpan.FromDays(30);

    private readonly ISessionManager _sessions;
    private readonly PlaybackSessionStore _store;
    private readonly IPluginConfigProvider _config;
    private readonly IAchievementUnlockSink? _sink;
    private readonly TimeProvider _time;
    private readonly ILogger<PlaybackTrackingService> _log;
    private readonly Channel<WorkItem> _queue = Channel.CreateUnbounded<WorkItem>(
        new UnboundedChannelOptions { SingleReader = true });

    private readonly Dictionary<string, SessionCalc> _active = new();
    private Task? _writer;
    private CancellationTokenSource? _retentionCts;

    /// <summary>What arrived on the writer queue.</summary>
    private abstract record WorkItem;

    private sealed record StartItem(PlaybackProgressEventArgs Event, DateTimeOffset Wall) : WorkItem;

    private sealed record ProgressItem(PlaybackProgressEventArgs Event, DateTimeOffset Wall) : WorkItem;

    private sealed record StopItem(PlaybackStopEventArgs Event, DateTimeOffset Wall) : WorkItem;

    private sealed record RecoveryItem : WorkItem;

    private sealed record RetentionItem : WorkItem;

    /// <summary>Per-session calculator state (samples + last counted).</summary>
    private sealed class SessionCalc
    {
        public required Guid UserId { get; init; }

        public required string ItemKind { get; init; }

        public List<TickSample> Samples { get; } = new();

        public long CountedTicks { get; set; }

        public DateTimeOffset LastWall { get; set; }
    }

    /// <summary>Initializes a new instance of the <see cref="PlaybackTrackingService"/> class.</summary>
    /// <param name="sessions">Session manager (event source).</param>
    /// <param name="store">Persistence.</param>
    /// <param name="config">Live config (enable flag, retention).</param>
    /// <param name="sink">Achievement hook (optional until M5.4 registers it).</param>
    /// <param name="logger">Logger.</param>
    /// <param name="timeProvider">Clock (injectable for deterministic tests).</param>
    public PlaybackTrackingService(
        ISessionManager sessions,
        PlaybackSessionStore store,
        IPluginConfigProvider config,
        IAchievementUnlockSink? sink = null,
        ILogger<PlaybackTrackingService>? logger = null,
        TimeProvider? timeProvider = null)
    {
        _sessions = sessions;
        _store = store;
        _config = config;
        _sink = sink;
        _log = logger ?? Microsoft.Extensions.Logging.Abstractions.NullLogger<PlaybackTrackingService>.Instance;
        _time = timeProvider ?? TimeProvider.System;
    }

    private DateTimeOffset Now => _time.GetUtcNow();

    /// <inheritdoc />
    public Task StartAsync(CancellationToken cancellationToken)
    {
        if (!_config.Current.GamificationEnabled)
        {
            _log.LogInformation("DiscoJelly gamification tracking is disabled (GamificationEnabled=false)");
            return Task.CompletedTask;
        }

        _sessions.PlaybackStart += OnStart;
        _sessions.PlaybackProgress += OnProgress;
        _sessions.PlaybackStopped += OnStopped;
        _log.LogInformation("Playback tracking active (gamification enabled)");

        _writer = Task.Run(WriterLoopAsync);
        _queue.Writer.TryWrite(new RecoveryItem());

        _retentionCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        _ = Task.Run(() => RetentionLoopAsync(_retentionCts.Token));
        return Task.CompletedTask;
    }

    /// <inheritdoc />
    public async Task StopAsync(CancellationToken cancellationToken)
    {
        _sessions.PlaybackStart -= OnStart;
        _sessions.PlaybackProgress -= OnProgress;
        _sessions.PlaybackStopped -= OnStopped;
        _retentionCts?.Cancel();
        _queue.Writer.TryComplete();

        if (_writer is not null)
        {
            var drained = await Task.WhenAny(_writer, Task.Delay(WriterDrainTimeout, cancellationToken))
                .ConfigureAwait(false);
            if (drained != _writer)
            {
                _log.LogWarning("Playback tracking writer did not drain within {Timeout}", WriterDrainTimeout);
            }
        }
    }

    /// <summary>Run retention once (also invoked by the monthly loop; tests
    /// call this directly). Returns deleted session rows.</summary>
    public int ApplyRetention()
    {
        if (!_config.Current.GamificationEnabled)
        {
            return 0;
        }

        var months = Math.Max(1, _config.Current.GamificationRetentionMonths);
        var cutoff = Now.AddMonths(-months).ToUnixTimeSeconds();
        var deleted = _store.ApplyRetention(cutoff);
        if (deleted > 0)
        {
            _log.LogInformation(
                "DiscoJelly retention: deleted {Count} session row(s) older than {Months} month(s)",
                deleted, months);
        }

        return deleted;
    }

    private void OnStart(object? sender, PlaybackProgressEventArgs e)
        => _queue.Writer.TryWrite(new StartItem(e, Now));

    private void OnProgress(object? sender, PlaybackProgressEventArgs e)
        => _queue.Writer.TryWrite(new ProgressItem(e, Now));

    private void OnStopped(object? sender, PlaybackStopEventArgs e)
        => _queue.Writer.TryWrite(new StopItem(e, Now));

    private async Task WriterLoopAsync()
    {
        await foreach (var item in _queue.Reader.ReadAllAsync().ConfigureAwait(false))
        {
            try
            {
                switch (item)
                {
                    case StartItem s:
                        HandleStart(s.Event, s.Wall);
                        break;
                    case ProgressItem p:
                        HandleProgress(p.Event, p.Wall);
                        break;
                    case StopItem s2:
                        HandleStop(s2.Event, s2.Wall);
                        break;
                    case RecoveryItem:
                        HandleRecovery();
                        break;
                    case RetentionItem:
                        ApplyRetention();
                        break;
                }
            }
            catch (Exception ex)
            {
                // Never let a tracking fault escape the writer or break
                // playback — log and keep consuming.
                _log.LogError(ex, "Playback tracking work item failed");
            }
        }
    }

    private async Task RetentionLoopAsync(CancellationToken ct)
    {
        try
        {
            while (!ct.IsCancellationRequested)
            {
                await Task.Delay(RetentionInterval, ct).ConfigureAwait(false);
                _queue.Writer.TryWrite(new RetentionItem());
            }
        }
        catch (OperationCanceledException)
        {
            // host shutdown
        }
    }

    private void HandleStart(PlaybackProgressEventArgs e, DateTimeOffset wall)
    {
        if (!TryExtract(e, out var sessionKey, out var userId, out var itemId, out var itemKind))
        {
            return;
        }

        var startedAt = wall.ToUnixTimeSeconds();
        var (closed, _) = _store.Open(sessionKey, userId, itemId, startedAt);
        if (closed is not null)
        {
            FireHook(closed);
        }

        var calc = new SessionCalc { UserId = userId, ItemKind = itemKind };
        calc.Samples.Add(ToSample(e, wall));
        calc.LastWall = wall;
        _active[sessionKey] = calc;
        _log.LogInformation(
            "Tracking start: session {Session} user {User} item {Item} ({Kind})",
            sessionKey, userId, itemId, itemKind);
    }

    private void HandleProgress(PlaybackProgressEventArgs e, DateTimeOffset wall)
    {
        if (!TryExtract(e, out var sessionKey, out var userId, out _, out var itemKind))
        {
            return;
        }

        var now = wall;
        if (!_active.TryGetValue(sessionKey, out var calc))
        {
            // Progress without a start (client skipped it, or the process
            // restarted mid-play): open retroactively — first sample is the
            // baseline, so nothing is credited before this point.
            _store.Open(sessionKey, userId, Guid.Empty, now.ToUnixTimeSeconds());
            calc = new SessionCalc { UserId = userId, ItemKind = itemKind };
            _active[sessionKey] = calc;
        }

        calc.Samples.Add(ToSample(e, now));
        calc.LastWall = now;

        var result = PlaybackTimeCalculator.Calculate(
            calc.Samples,
            StallWindow,
            ResumeWindow);
        var delta = result.CountedTicks - calc.CountedTicks;
        calc.CountedTicks = result.CountedTicks;

        _log.LogDebug(
            "Tracking progress: session {Session} samples {Samples} counted {Counted} delta {Delta} wall {Wall:o} gap {GapTicks}",
            sessionKey,
            calc.Samples.Count,
            result.CountedTicks,
            delta,
            now,
            calc.Samples.Count > 1
                ? (now - calc.Samples[^2].WallClock).Ticks
                : -1L);
        _store.RecordProgress(sessionKey, result.CountedTicks, delta, now.ToUnixTimeSeconds(), userId);
    }

    private void HandleStop(PlaybackStopEventArgs e, DateTimeOffset wall)
    {
        if (!TryExtract(e, out var sessionKey, out var userId, out _, out _))
        {
            return;
        }

        if (!_active.Remove(sessionKey, out var calc))
        {
            return; // not tracking this session (stopped twice / never started)
        }

        // Ticks were already credited incrementally by RecordProgress, so
        // the close credits only the session count (delta 0). The stop
        // position itself is never trusted: a raw item position can be
        // ahead of the honest counted total after seeks.
        var endedAt = wall.ToUnixTimeSeconds();
        var closed = _store.Close(
            sessionKey,
            endedAt,
            calc.CountedTicks,
            deltaTicks: 0);
        if (closed is not null)
        {
            FireHook(closed);
            _log.LogInformation(
                "Tracking stop: session {Session} credited {Ticks} ticks ({Sessions} total for user)",
                sessionKey, calc.CountedTicks, closed.TotalSessions);
        }
    }

    private void HandleRecovery()
    {
        var open = _store.GetOpenSessions();
        if (open.Count == 0)
        {
            return;
        }

        foreach (var row in open)
        {
            // ended_at := started_at: we know the session began, but not
            // when it actually died — never invent an end wall.
            var closed = _store.Close(
                row.SessionKey,
                row.StartedAtUnix,
                row.PositionTicks,
                deltaTicks: 0);
            if (closed is not null)
            {
                FireHook(closed);
            }
        }

        _log.LogWarning(
            "DiscoJelly tracking: recovered {Count} orphaned playback session(s) left open by a restart/crash",
            open.Count);
    }

    private void FireHook(CloseResult closed)
    {
        if (_sink is null)
        {
            return;
        }

        try
        {
            _sink.OnStatsUpdatedAsync(
                    new StatsTotals(closed.UserId, closed.TotalTicks, closed.TotalSessions))
                .ContinueWith(
                    t => _log.LogWarning(t.Exception, "Achievement evaluation failed"),
                    TaskContinuationOptions.OnlyOnFaulted);
        }
        catch (Exception ex)
        {
            _log.LogWarning(ex, "Achievement evaluation hook failed");
        }
    }

    // Jellyfin's progress events carry no playback-speed field (MediaInfo is
    // a BaseItemDto), so samples assume 1.0 — documented: the calculator is
    // speed-independent for credit anyway, and the guard only ever clamps.
    private static TickSample ToSample(PlaybackProgressEventArgs e, DateTimeOffset wall)
        => new(e.PlaybackPositionTicks ?? 0, wall, 1.0, e.IsPaused);

    private static bool TryExtract(
        PlaybackProgressEventArgs e,
        out string sessionKey,
        out Guid userId,
        out Guid itemId,
        out string itemKind)
    {
        sessionKey = e.Session?.Id ?? e.PlaySessionId ?? string.Empty;
        userId = e.Session?.UserId ?? (e.Users is { Count: > 0 } u ? u[0].Id : Guid.Empty);
        itemId = e.Item?.Id ?? Guid.Empty;
        itemKind = e.Item?.GetType().Name ?? "Unknown";

        if (sessionKey.Length == 0 || userId == Guid.Empty)
        {
            sessionKey = string.Empty;
            userId = Guid.Empty;
            itemId = Guid.Empty;
            itemKind = "Unknown";
            return false;
        }

        return true;
    }

    // Calculator windows (documented defaults for the stats pipeline).
    private static readonly TimeSpan StallWindow = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan ResumeWindow = TimeSpan.FromMinutes(5);
}
