using Jellyfin.Plugin.DiscoJelly.Data;
using Jellyfin.Plugin.DiscoJelly.Gamification;
using Xunit;

namespace Jellyfin.Plugin.DiscoJelly.Tests;

/// <summary>
/// M5.5 (#51) — LeaderboardService: period bounds (local day, Monday-start
/// week, month/year rollovers), privacy (private excluded, anonymous
/// masked), requester self-row, tie-breaks, metric sources (sessions for
/// bounded periods, stats for all-time).
/// </summary>
public sealed class LeaderboardTests : IDisposable
{
    private readonly string _dir = Path.Combine(
        Path.GetTempPath(), "discojelly-lb-" + Guid.NewGuid().ToString("N"));
    private readonly string _dbPath;
    private readonly DiscoJellyDatabase _db;
    private readonly FakeItems _items = new();
    private readonly FakeUsers _users = new();
    private readonly TestClock _clock = new(new DateTimeOffset(
        2024, 10, 2, 15, 0, 0, TimeSpan.Zero)); // a Wednesday (UTC)
    private readonly LeaderboardService _service;
    private readonly Guid _requester = Guid.NewGuid();

    public LeaderboardTests()
    {
        Directory.CreateDirectory(_dir);
        _dbPath = Path.Combine(_dir, "discojelly.db");
        _db = new DiscoJellyDatabase(_dbPath);
        new DiscoJellyMigrator(_db).Migrate();
        _service = new LeaderboardService(_db, _items, _users, _clock);
    }

    public void Dispose()
    {
        try
        {
            Directory.Delete(_dir, recursive: true);
        }
        catch (IOException)
        {
            // best effort
        }
    }

    // ---------------------------------------------------------------- harness

    private static long Ts(DateTimeOffset when) => when.ToUnixTimeSeconds();

    private void InsertSession(
        Guid user, Guid item, DateTimeOffset ended, long ticks)
    {
        using var connection = _db.Open();
        using var command = connection.CreateCommand();
        command.CommandText = """
            INSERT INTO playback_sessions
                (user_id, jellyfin_session_id, item_id, started_at, ended_at, counted_ticks)
            VALUES ($u, $s, $i, $st, $e, $t);
            """;
        command.Parameters.AddWithValue("$u", user.ToString());
        command.Parameters.AddWithValue("$s", "sess-" + Guid.NewGuid().ToString("N"));
        command.Parameters.AddWithValue("$i", item.ToString());
        command.Parameters.AddWithValue("$st", Ts(ended.AddSeconds(-60)));
        command.Parameters.AddWithValue("$e", Ts(ended));
        command.Parameters.AddWithValue("$t", ticks);
        command.ExecuteNonQuery();
    }

    private void InsertStats(Guid user, Guid item, long totalTicks, long lastPlayed)
    {
        using var connection = _db.Open();
        using var command = connection.CreateCommand();
        command.CommandText = """
            INSERT INTO playback_stats (user_id, item_id, play_count, total_ticks, last_played)
            VALUES ($u, $i, 1, $t, $l);
            """;
        command.Parameters.AddWithValue("$u", user.ToString());
        command.Parameters.AddWithValue("$i", item.ToString());
        command.Parameters.AddWithValue("$t", totalTicks);
        command.Parameters.AddWithValue("$l", lastPlayed);
        command.ExecuteNonQuery();
    }

    // ---------------------------------------------------------------- periods

    [Fact]
    public void WeekPeriod_StartsMonday_SundayBelongsToPreviousWeek()
    {
        // clock: Wed 2024-10-02. This week = Mon 09-30 .. Sun 10-06.
        var sunday = new DateTimeOffset(2024, 9, 29, 20, 0, 0, TimeSpan.Zero); // last week
        var monday = new DateTimeOffset(2024, 9, 30, 8, 0, 0, TimeSpan.Zero);
        var wednesday = new DateTimeOffset(2024, 10, 2, 12, 0, 0, TimeSpan.Zero);
        var user = Guid.NewGuid();
        InsertSession(user, Guid.NewGuid(), sunday, ticks: 100);
        InsertSession(user, Guid.NewGuid(), monday, ticks: 200);
        InsertSession(user, Guid.NewGuid(), wednesday, ticks: 400);

        var rows = _service.Top(
            user, LeaderboardMetric.WatchTime, LeaderboardPeriod.Week);

        var self = Assert.Single(rows);
        Assert.Equal(600, self.Value); // monday + wednesday only
    }

    [Fact]
    public void TodayPeriod_ExcludesYesterday()
    {
        var yesterday = new DateTimeOffset(2024, 10, 1, 23, 0, 0, TimeSpan.Zero);
        var today = new DateTimeOffset(2024, 10, 2, 9, 0, 0, TimeSpan.Zero);
        var user = Guid.NewGuid();
        InsertSession(user, Guid.NewGuid(), yesterday, ticks: 100);
        InsertSession(user, Guid.NewGuid(), today, ticks: 50);

        var rows = _service.Top(
            user, LeaderboardMetric.WatchTime, LeaderboardPeriod.Today);
        Assert.Equal(50, Assert.Single(rows).Value);
    }

    [Fact]
    public void MonthAndYear_RolloverBoundaries()
    {
        // clock moved to 2025-01-15
        _clock.Set(new DateTimeOffset(2025, 1, 15, 10, 0, 0, TimeSpan.Zero));
        var user = Guid.NewGuid();
        var dec31 = new DateTimeOffset(2024, 12, 31, 22, 0, 0, TimeSpan.Zero);
        var jan2 = new DateTimeOffset(2025, 1, 2, 8, 0, 0, TimeSpan.Zero);
        InsertSession(user, Guid.NewGuid(), dec31, ticks: 100);
        InsertSession(user, Guid.NewGuid(), jan2, ticks: 30);

        var month = _service.Top(
            user, LeaderboardMetric.WatchTime, LeaderboardPeriod.Month);
        Assert.Equal(30, Assert.Single(month).Value); // January only

        var year = _service.Top(
            user, LeaderboardMetric.WatchTime, LeaderboardPeriod.Year);
        Assert.Equal(30, Assert.Single(year).Value); // 2025 only
    }

    [Fact]
    public void AllTime_ReadsStats_BoundedReadsSessions()
    {
        var user = Guid.NewGuid();
        var item = Guid.NewGuid();
        // stats say 1000 lifetime ticks, but only 100 landed in closed sessions
        InsertStats(user, item, totalTicks: 1000, lastPlayed: Ts(_clock.GetUtcNow()));
        InsertSession(user, item, _clock.GetUtcNow(), ticks: 100);

        var allTime = _service.Top(
            user, LeaderboardMetric.WatchTime, LeaderboardPeriod.AllTime);
        Assert.Equal(1000, Assert.Single(allTime).Value);

        var today = _service.Top(
            user, LeaderboardMetric.WatchTime, LeaderboardPeriod.Today);
        Assert.Equal(100, Assert.Single(today).Value);
    }

    // ---------------------------------------------------------------- privacy

    [Fact]
    public void PrivateUser_IsExcludedEntirely()
    {
        var publicUser = Guid.NewGuid();
        var privateUser = Guid.NewGuid();
        var outsider = Guid.NewGuid(); // a third user ranking around the hole
        var item = Guid.NewGuid();
        var now = _clock.GetUtcNow();
        InsertSession(publicUser, item, now, ticks: 100);
        InsertSession(privateUser, item, now, ticks: 9999); // better, but private
        InsertSession(outsider, item, now, ticks: 50);
        _service.SetVisibility(privateUser, "private");

        var rows = _service.Top(
            publicUser, LeaderboardMetric.WatchTime, LeaderboardPeriod.Week);

        Assert.Equal(2, rows.Count); // public + outsider, never the private user
        Assert.Equal(publicUser.ToString(), rows[0].DisplayUserId);
        Assert.DoesNotContain(rows, r => r.DisplayUserId == privateUser.ToString());
        // ranking skips the private hole: outsider is 2nd, not 3rd
        Assert.Equal(
            2,
            _service.RankOf(outsider, LeaderboardMetric.WatchTime, LeaderboardPeriod.Week));
        // a private user asking about THEMSELVES still gets a self-row (#51),
        // alongside the same public rows everyone else sees
        var selfView = _service.Top(
            privateUser, LeaderboardMetric.WatchTime, LeaderboardPeriod.Week);
        Assert.Contains(selfView, r => r.IsRequester && r.Value == 9999);
        Assert.Equal(3, selfView.Count);
    }

    [Fact]
    public void AnonymousUser_IsMasked()
    {
        var anonymous = Guid.NewGuid();
        var now = _clock.GetUtcNow();
        InsertSession(anonymous, Guid.NewGuid(), now, ticks: 500);
        _service.SetVisibility(anonymous, "anonymous");

        var rows = _service.Top(
            anonymous, LeaderboardMetric.WatchTime, LeaderboardPeriod.AllTime);

        var self = Assert.Single(rows);
        Assert.True(self.IsAnonymous);
        Assert.Equal("Anonymous", self.DisplayName);
        Assert.Equal(string.Empty, self.DisplayUserId); // no id in response
        Assert.True(self.IsRequester); // still the requester's own row
    }

    [Fact]
    public void PrivateRequester_StillSeesSelfRow()
    {
        var other = Guid.NewGuid();
        var now = _clock.GetUtcNow();
        InsertSession(other, Guid.NewGuid(), now, ticks: 100);
        InsertSession(_requester, Guid.NewGuid(), now, ticks: 5); // worse + private
        _service.SetVisibility(_requester, "private");

        var rows = _service.Top(
            _requester, LeaderboardMetric.WatchTime, LeaderboardPeriod.Week);

        var self = Assert.Single(rows, r => r.IsRequester);
        Assert.Equal(5, self.Value);
        // the public competitor stays visible next to the private requester
        Assert.Contains(rows, r => !r.IsRequester && r.Value == 100);
    }

    [Fact]
    public void RequesterOutsideTopN_IsAppendedWithTrueRank()
    {
        // requester is rank 3 of 3 with topN=1
        var now = _clock.GetUtcNow();
        var a = Guid.NewGuid();
        var b = Guid.NewGuid();
        InsertSession(a, Guid.NewGuid(), now, ticks: 300);
        InsertSession(b, Guid.NewGuid(), now, ticks: 200);
        InsertSession(_requester, Guid.NewGuid(), now, ticks: 100);

        var rows = _service.Top(
            _requester, LeaderboardMetric.WatchTime, LeaderboardPeriod.Week,
            topN: 1);

        Assert.Equal(2, rows.Count); // leader + appended self
        Assert.Equal(1, rows[0].Rank);
        var self = Assert.Single(rows, r => r.IsRequester);
        Assert.Equal(3, self.Rank); // true position, not renumbered
        Assert.Equal(
            3,
            _service.RankOf(
                _requester, LeaderboardMetric.WatchTime, LeaderboardPeriod.Week));
    }

    [Fact]
    public void ZeroActivityRequester_GetsZeroValueSelfRow()
    {
        var rows = _service.Top(
            _requester, LeaderboardMetric.WatchTime, LeaderboardPeriod.AllTime);
        var self = Assert.Single(rows);
        Assert.Equal(0, self.Value);
        Assert.True(self.IsRequester);
    }

    // ---------------------------------------------------------------- ranking

    [Fact]
    public void TieBreak_EarlierLastActivityWins()
    {
        var early = Guid.NewGuid();
        var late = Guid.NewGuid();
        var item = Guid.NewGuid();
        var monday = new DateTimeOffset(2024, 9, 30, 8, 0, 0, TimeSpan.Zero);
        var wednesday = new DateTimeOffset(2024, 10, 2, 8, 0, 0, TimeSpan.Zero);
        InsertSession(early, item, monday, ticks: 100);
        InsertSession(late, item, wednesday, ticks: 100); // same value

        var rows = _service.Top(
            _requester, LeaderboardMetric.WatchTime, LeaderboardPeriod.Week);

        // early + late + the requester's zero self-row (always included)
        Assert.Equal(3, rows.Count);
        Assert.Equal(early.ToString(), rows[0].DisplayUserId); // earlier last_played
        Assert.Equal(late.ToString(), rows[1].DisplayUserId);
        Assert.Equal(1, rows[0].Rank);
        Assert.Equal(2, rows[1].Rank);
        var self = Assert.Single(rows, r => r.IsRequester);
        Assert.Equal(3, self.Rank);
        Assert.Equal(0, self.Value);
    }

    [Fact]
    public void MovieAndSeriesMetrics_CountDistinctKinds()
    {
        var movie = Guid.NewGuid();
        var ep1 = Guid.NewGuid();
        var ep2 = Guid.NewGuid();
        var seriesA = Guid.NewGuid();
        var seriesB = Guid.NewGuid();
        _items.Set(movie, AchievementItemKind.Movie);
        _items.Set(ep1, AchievementItemKind.Episode, seriesA);
        _items.Set(ep2, AchievementItemKind.Episode, seriesA); // same series
        var now = _clock.GetUtcNow();
        InsertSession(_requester, movie, now, ticks: 10);
        InsertSession(_requester, ep1, now, ticks: 10);
        InsertSession(_requester, ep2, now, ticks: 10);

        var movies = _service.Top(
            _requester, LeaderboardMetric.MovieCount, LeaderboardPeriod.Today);
        Assert.Equal(1, Assert.Single(movies).Value);

        var episodes = _service.Top(
            _requester, LeaderboardMetric.EpisodeCount, LeaderboardPeriod.Today);
        Assert.Equal(2, Assert.Single(episodes).Value);

        var series = _service.Top(
            _requester, LeaderboardMetric.SeriesCount, LeaderboardPeriod.Today);
        Assert.Equal(1, Assert.Single(series).Value); // ep1+ep2 share seriesA
        _ = seriesB; // documented: distinct series only
    }

    [Fact]
    public void SetVisibility_RejectsUnknownValues()
    {
        Assert.Throws<ArgumentException>(
            () => _service.SetVisibility(_requester, "secret"));
        _service.SetVisibility(_requester, "Private"); // case-insensitive
        Assert.Equal("private", _service.GetVisibility(_requester));
        Assert.Equal("public", _service.GetVisibility(Guid.NewGuid())); // default
    }

    // ---------------------------------------------------------------- fakes

    private sealed class FakeItems : IGamificationItemInfo
    {
        private readonly Dictionary<Guid, (AchievementItemKind Kind, Guid? Series)> _map = new();

        public void Set(Guid id, AchievementItemKind kind, Guid? series = null)
            => _map[id] = (kind, series);

        public AchievementItemKind KindOf(Guid itemId)
            => _map.TryGetValue(itemId, out var e) ? e.Kind : AchievementItemKind.Other;

        public Guid? SeriesIdOf(Guid itemId)
            => _map.TryGetValue(itemId, out var e) ? e.Series : null;

        public string TitleOf(Guid itemId) => "item-" + itemId.ToString("N")[..6];
    }

    private sealed class FakeUsers : IGamificationUsers
    {
        public string DisplayNameOf(Guid userId) => "user-" + userId.ToString("N")[..6];
    }

    private sealed class TestClock : TimeProvider
    {
        private DateTimeOffset _now;

        public TestClock(DateTimeOffset start) => _now = start;

        public override DateTimeOffset GetUtcNow() => _now;

        public override TimeZoneInfo LocalTimeZone => TimeZoneInfo.Utc;

        public void Set(DateTimeOffset when) => _now = when;
    }
}
