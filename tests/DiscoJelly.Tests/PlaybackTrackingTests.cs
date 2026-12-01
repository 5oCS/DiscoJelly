using DiscoJelly.Tests;
using Jellyfin.Plugin.DiscoJelly.Configuration;
using Jellyfin.Plugin.DiscoJelly.Data;
using Jellyfin.Plugin.DiscoJelly.Gamification;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.Session;
using MediaBrowser.Model.Dto;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;

namespace DiscoJelly.Tests;

/// <summary>
/// M5.3 (#49) — event → session → stats pipeline against a real temp-file
/// SQLite database. Jellyfin event plumbing is exercised through an
/// ISessionManager substitute (Raise), the clock through an injectable
/// TimeProvider, and every tick expectation is hand-computed from the
/// calculator's rule table.
/// </summary>
public sealed class PlaybackTrackingTests : IDisposable
{
    private readonly string _dir;
    private readonly DiscoJellyDatabase _db;
    private readonly PlaybackSessionStore _store;
    private readonly FakeConfigProvider _config;
    private readonly ISessionManager _sessions;
    private readonly TestClock _clock;
    private readonly FakeSink _sink;
    private readonly CapturingLogger<PlaybackTrackingService> _log;

    public PlaybackTrackingTests()
    {
        _dir = Path.Combine(Path.GetTempPath(), "discojelly-m5t-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_dir);
        _db = new DiscoJellyDatabase(Path.Combine(_dir, "discojelly.db"));
        // Production runs this via DatabaseStartupService; the harness does it itself.
        new DiscoJellyMigrator(_db).Migrate();
        _store = new PlaybackSessionStore(_db);
        _config = new FakeConfigProvider { Config = new PluginConfiguration { GamificationEnabled = true } };
        _sessions = Substitute.For<ISessionManager>();
        _clock = new TestClock();
        _sink = new FakeSink();
        _log = new CapturingLogger<PlaybackTrackingService>();
    }

    public void Dispose()
    {
        try
        {
            Directory.Delete(_dir, recursive: true);
        }
        catch (IOException)
        {
            // temp dir — best effort
        }
    }

    private static long Sec(double seconds) => (long)(seconds * 10_000_000);

    private PlaybackTrackingService NewService()
        => new(_sessions, _store, _config, _sink, _log, _clock);

    private Guid _user = Guid.NewGuid();

    private SessionInfo NewSession(string id = "sess-1")
        => new(_sessions, NullLogger<SessionInfo>.Instance) { Id = id, UserId = _user };

    private void RaiseStart(SessionInfo session, long positionTicks = 0)
        => _sessions.PlaybackStart += Raise.EventWith(
            this,
            new PlaybackProgressEventArgs { Session = session, PlaybackPositionTicks = positionTicks });

    private void RaiseProgress(SessionInfo session, long positionTicks, bool paused = false)
        => _sessions.PlaybackProgress += Raise.EventWith(
            this,
            new PlaybackProgressEventArgs
            {
                Session = session,
                PlaybackPositionTicks = positionTicks,
                IsPaused = paused,
            });

    private void RaiseStop(SessionInfo session, long positionTicks)
        => _sessions.PlaybackStopped += Raise.EventWith(
            this,
            new PlaybackStopEventArgs { Session = session, PlaybackPositionTicks = positionTicks });

    private (long Ticks, long Sessions) Stats()
        => _store.GetStats(_user)
           ?? throw new InvalidOperationException("expected a playback_stats row");

    private bool StatsSessionsIs(int sessions)
        => _store.GetStats(_user)?.Sessions == sessions;

    private static async Task WaitFor(Func<bool> condition, string what)
    {
        // 30 s budget (was 10 s, was 3 s): the wait is not about slow
        // code — every value assertion below is deterministic — but about
        // wall-clock drift on shared storage. Measured on this host, one
        // SQLite commit ranges from ~2 ms (idle) to 20-90 ms (background
        // load on the hypervisor), so draining 101 events is ~0.2 s idle
        // or up to ~13 s under I/O pressure. 30 s covers the observed
        // slow-disk tail; a genuinely stuck writer still fails fast enough
        // to keep CI useful.
        for (var i = 0; i < 1500; i++)
        {
            if (condition())
            {
                return;
            }

            await Task.Delay(20);
        }

        Assert.Fail($"timed out waiting for: {what}");
    }

    [Fact]
    public async Task StartProgressStop_WritesSessionAndStats_ExactlyOnce()
    {
        var service = NewService();
        await service.StartAsync(CancellationToken.None);

        var session = NewSession();
        RaiseStart(session); // baseline at t0
        _clock.Advance(TimeSpan.FromSeconds(10));
        RaiseProgress(session, Sec(10));
        _clock.Advance(TimeSpan.FromSeconds(10));
        RaiseProgress(session, Sec(20));
        RaiseStop(session, Sec(20));

        await WaitFor(() => StatsSessionsIs(1), "stats sessions=1");
        var stats = Stats();
        Assert.Equal(Sec(20), stats.Ticks); // 10s + 10s hand-computed
        Assert.Equal(1, stats.Sessions);
        Assert.Empty(_store.GetOpenSessions());
        Assert.Single(_sink.Calls); // exactly one achievement hook per stop
        Assert.Equal(new StatsTotals(_user, Sec(20), 1), _sink.Calls[0]);
        await service.StopAsync(CancellationToken.None);
    }

    [Fact]
    public async Task PausedProgress_NeverCredits()
    {
        var service = NewService();
        await service.StartAsync(CancellationToken.None);

        var session = NewSession();
        RaiseStart(session);
        _clock.Advance(TimeSpan.FromSeconds(5));
        RaiseProgress(session, Sec(5));
        _clock.Advance(TimeSpan.FromSeconds(30));
        RaiseProgress(session, Sec(5), paused: true); // frozen
        _clock.Advance(TimeSpan.FromSeconds(30));
        RaiseProgress(session, Sec(5), paused: true);
        _clock.Advance(TimeSpan.FromSeconds(5));
        RaiseProgress(session, Sec(10));
        RaiseStop(session, Sec(10));

        await WaitFor(() => StatsSessionsIs(1), "stop credited");
        Assert.Equal(Sec(10), Stats().Ticks); // 5 + 0 + 0 + 5
        await service.StopAsync(CancellationToken.None);
    }

    [Fact]
    public async Task Stop_IsIdempotent()
    {
        var service = NewService();
        await service.StartAsync(CancellationToken.None);

        var session = NewSession();
        RaiseStart(session);
        _clock.Advance(TimeSpan.FromSeconds(3));
        RaiseProgress(session, Sec(3));
        RaiseStop(session, Sec(3));
        await WaitFor(() => StatsSessionsIs(1), "first stop");

        RaiseStop(session, Sec(3)); // second stop: no double credit
        await Task.Delay(100);
        Assert.Equal(1, Stats().Sessions);
        Assert.Single(_sink.Calls);
        await service.StopAsync(CancellationToken.None);
    }

    [Fact]
    public async Task TrackSwitchWithoutStop_ClosesFirstOpensSecond()
    {
        var service = NewService();
        await service.StartAsync(CancellationToken.None);

        var session = NewSession();
        RaiseStart(session);
        _clock.Advance(TimeSpan.FromSeconds(10));
        RaiseProgress(session, Sec(10));

        // Same session id, new item — no stop event (client switched tracks).
        RaiseStart(session);
        _clock.Advance(TimeSpan.FromSeconds(7));
        RaiseProgress(session, Sec(7));
        RaiseStop(session, Sec(7));

        await WaitFor(() => StatsSessionsIs(2), "two finished sessions");
        var stats = Stats();
        Assert.Equal(Sec(17), stats.Ticks); // 10s (first) + 7s (second)
        Assert.Equal(2, stats.Sessions);
        Assert.Equal(2, _sink.Calls.Count); // hook fired per close
        await service.StopAsync(CancellationToken.None);
    }

    [Fact]
    public async Task OrphanRecovery_ClosesLeftOpenSession_AndFiresHook()
    {
        // Simulate a crash: session opened + credited, service never saw stop.
        var startedAt = _clock.NowUnix();
        _store.Open("sess-orphan", _user, Guid.NewGuid(), startedAt);
        _store.RecordProgress("sess-orphan", Sec(5), Sec(5), startedAt + 60, _user);

        var service = NewService();
        await service.StartAsync(CancellationToken.None);

        await WaitFor(() => _store.GetOpenSessions().Count == 0, "orphan closed");
        var stats = Stats();
        Assert.Equal(1, stats.Sessions); // orphan became a finished session
        Assert.Equal(Sec(5), stats.Ticks); // credited ticks preserved
        Assert.Contains(_log.Entries, e => e.Message.Contains("recovered", StringComparison.Ordinal));
        Assert.Single(_sink.Calls);
        await service.StopAsync(CancellationToken.None);
    }

    [Fact]
    public async Task Retention_DeletesOldSessions_KeepsStats()
    {
        var service = NewService();
        await service.StartAsync(CancellationToken.None);

        // One 13-month-old finished session, one fresh.
        var oldStart = _clock.NowUnix() - (13L * 30 * 24 * 60 * 60);
        _store.Open("sess-old", _user, Guid.NewGuid(), oldStart);
        _store.RecordProgress("sess-old", Sec(60), Sec(60), oldStart + 60, _user);
        _store.Close("sess-old", oldStart + 60, Sec(60), deltaTicks: 0);

        var freshStart = _clock.NowUnix() - 60;
        _store.Open("sess-new", _user, Guid.NewGuid(), freshStart);
        _store.RecordProgress("sess-new", Sec(30), Sec(30), freshStart + 30, _user);
        _store.Close("sess-new", freshStart + 30, Sec(30), deltaTicks: 0);

        var before = Stats();
        var deleted = service.ApplyRetention();

        Assert.Equal(1, deleted); // only the 13-month-old row
        var remaining = QuerySessionIds();
        Assert.Contains("sess-new", remaining);
        Assert.DoesNotContain("sess-old", remaining);
        var after = Stats();
        Assert.Equal(before.Ticks, after.Ticks); // aggregates are lifetime
        Assert.Equal(before.Sessions, after.Sessions);
        await service.StopAsync(CancellationToken.None);
    }

    [Fact]
    public async Task SingleWriter_SequentialHundredProgressEvents_AccumulateExactly()
    {
        var service = NewService();
        await service.StartAsync(CancellationToken.None);

        var session = NewSession();
        RaiseStart(session);
        for (var i = 1; i <= 100; i++)
        {
            _clock.Advance(TimeSpan.FromSeconds(1));
            RaiseProgress(session, Sec(i));
        }

        RaiseStop(session, Sec(100));
        await WaitFor(() => StatsSessionsIs(1), "hundred events drained");

        var swStats = Stats();
        if (swStats.Ticks != Sec(100))
        {
            Assert.Fail($"ticks={swStats.Ticks} sessions={swStats.Sessions} " +
                $"log=[{string.Join(" | ", _log.Entries.Select(e => e.Level + ":" + e.Message))}] " +
                $"rows=[{string.Join(",", QuerySessionIds())}]");
        }
        await service.StopAsync(CancellationToken.None);
    }

    [Fact]
    public async Task ConcurrentEvents_CannotCorrupt_AndNeverExceedWallTime()
    {
        var service = NewService();
        await service.StartAsync(CancellationToken.None);

        var session = NewSession();
        RaiseStart(session);

        // 20 racing progress events, each advancing the clock 0.5 s. Arrival
        // order is nondeterministic, so exact ticks are not asserted — the
        // invariants are: one session row, one stats row, no lost session
        // count, and counted time never exceeds elapsed wall time.
        var gate = new object();
        long position = 0;
        Parallel.For(0, 20, _ =>
        {
            lock (gate)
            {
                _clock.Advance(TimeSpan.FromSeconds(0.5));
                position += Sec(1) / 2; // +0.5 s of media per event
                RaiseProgress(session, position);
            }
        });

        RaiseStop(session, position);
        await WaitFor(() => StatsSessionsIs(1), "racing events drained");

        var stats = Stats();
        Assert.Equal(1, stats.Sessions);
        var wallElapsed = Sec(10); // 20 × 0.5 s
        Assert.True(stats.Ticks >= 0 && stats.Ticks <= wallElapsed,
            $"ticks {stats.Ticks} must stay within wall time {wallElapsed}");
        await service.StopAsync(CancellationToken.None);
    }

    [Fact]
    public async Task Disabled_WritesNothing()
    {
        _config.Config = new PluginConfiguration { GamificationEnabled = false };
        var service = NewService();
        await service.StartAsync(CancellationToken.None);

        var session = NewSession();
        RaiseStart(session);
        _clock.Advance(TimeSpan.FromSeconds(10));
        RaiseProgress(session, Sec(10));
        RaiseStop(session, Sec(10));
        await Task.Delay(100);

        Assert.Empty(_store.GetOpenSessions());
        Assert.Null(_store.GetStats(_user));
        Assert.Empty(_sink.Calls);
        await service.StopAsync(CancellationToken.None);
    }

    private List<string> QuerySessionIds()
    {
        var ids = new List<string>();
        using var connection = _db.Open();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT jellyfin_session_id FROM playback_sessions;";
        using var reader = command.ExecuteReader();
        while (reader.Read())
        {
            ids.Add(reader.GetString(0));
        }

        return ids;
    }

    /// <summary>Deterministic clock injected into the service.</summary>
    private sealed class TestClock : TimeProvider
    {
        private DateTimeOffset _now = DateTimeOffset.UnixEpoch.AddDays(20000);

        public override DateTimeOffset GetUtcNow() => _now;

        public void Advance(TimeSpan by) => _now += by;

        public long NowUnix() => _now.ToUnixTimeSeconds();

        public double NowUnixFractional() => _now.ToUnixTimeSeconds() + (_now.Ticks % 10_000_000) / 10_000_000.0;
    }

    /// <summary>Records achievement-hook invocations.</summary>
    private sealed class FakeSink : IAchievementUnlockSink
    {
        public List<StatsTotals> Calls { get; } = new();

        public Task OnStatsUpdatedAsync(StatsTotals totals)
        {
            lock (Calls)
            {
                Calls.Add(totals);
            }

            return Task.CompletedTask;
        }
    }


}
