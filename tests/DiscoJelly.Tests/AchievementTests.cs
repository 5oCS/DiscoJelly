using DiscoJelly.Tests;
using Jellyfin.Plugin.DiscoJelly.Configuration;
using Jellyfin.Plugin.DiscoJelly.Data;
using Jellyfin.Plugin.DiscoJelly.Gamification;
using Jellyfin.Plugin.DiscoJelly.Sso;
using NSubstitute;
using Xunit;

namespace Jellyfin.Plugin.DiscoJelly.Tests;

/// <summary>
/// M5.4 (#50) — AchievementService: unlock-once + announce-once, DM failure
/// never rolls back, custom config merge, night/binge logic on a fake clock,
/// recompute after definition changes.
/// </summary>
public sealed class AchievementTests : IDisposable
{
    private readonly string _dir = Path.Combine(
        Path.GetTempPath(), "discojelly-ach-" + Guid.NewGuid().ToString("N"));
    private readonly string _dbPath;
    private readonly DiscoJellyDatabase _db;
    private readonly AchievementStore _store;
    private readonly FakeConfigProvider _config = new() { Config = new PluginConfiguration() };
    private readonly FakeGateway _gateway = new();
    private readonly ILinkStore _links = Substitute.For<ILinkStore>();
    private readonly FakeItemInfo _items = new();
    private readonly TestClock _clock = new();
    private readonly CapturingLogger<AchievementAnnouncer> _announcerLog = new();
    private readonly CapturingLogger<AchievementService> _serviceLog = new();
    private readonly Guid _user = Guid.NewGuid();

    public AchievementTests()
    {
        Directory.CreateDirectory(_dir);
        _dbPath = Path.Combine(_dir, "discojelly.db");
        _db = new DiscoJellyDatabase(_dbPath);
        new DiscoJellyMigrator(_db).Migrate();
        _store = new AchievementStore(_db);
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

    private AchievementService NewService()
    {
        var announcer = new AchievementAnnouncer(
            _config, _gateway, _links, _announcerLog);
        return new AchievementService(
            _store, _items, _config, announcer, _clock, _serviceLog);
    }

    private void LinkUser(string discordId = "424242424242424242")
        => _links.FindByJellyfinUserAsync(_user, Arg.Any<CancellationToken>())
            .Returns(new LinkEntry
            {
                JellyfinUserId = _user,
                DiscordId = discordId,
                DiscordUsername = "tester",
            });

    private void InsertStats(Guid userId, Guid itemId, long totalTicks, long plays = 1)
    {
        using var connection = _db.Open();
        using var command = connection.CreateCommand();
        command.CommandText = """
            INSERT INTO playback_stats (user_id, item_id, play_count, total_ticks, last_played)
            VALUES ($u, $i, $p, $t, 1796000000);
            """;
        command.Parameters.AddWithValue("$u", userId.ToString());
        command.Parameters.AddWithValue("$i", itemId.ToString());
        command.Parameters.AddWithValue("$p", plays);
        command.Parameters.AddWithValue("$t", totalTicks);
        command.ExecuteNonQuery();
    }

    private void InsertSession(Guid userId, Guid itemId, long startedAtUnix)
    {
        using var connection = _db.Open();
        using var command = connection.CreateCommand();
        command.CommandText = """
            INSERT INTO playback_sessions
                (user_id, jellyfin_session_id, item_id, started_at, ended_at, counted_ticks)
            VALUES ($u, $s, $i, $t, $t, 0);
            """;
        command.Parameters.AddWithValue("$u", userId.ToString());
        command.Parameters.AddWithValue("$s", "sess-" + Guid.NewGuid().ToString("N"));
        command.Parameters.AddWithValue("$i", itemId.ToString());
        command.Parameters.AddWithValue("$t", startedAtUnix);
        command.ExecuteNonQuery();
    }

    // ---------------------------------------------------------------- tests

    [Fact]
    public async Task ThresholdCrossing_UnlocksOnce_AnnouncesOnce()
    {
        // custom "first watch": any watch ticks at all
        _config.Config.CustomAchievementsJson =
            """[{"id":"first_watch","name":"First Watch","description":"Watch anything","metric":"watch_ticks","threshold":1}]""";
        LinkUser();
        var service = NewService();

        InsertStats(_user, Guid.NewGuid(), totalTicks: 100);

        var first = await service.EvaluateAsync(_user);
        Assert.Equal(new[] { "first_watch" }, first);

        var second = await service.EvaluateAsync(_user);
        Assert.Empty(second); // idempotent — no double unlock

        Assert.Contains("first_watch", _store.GetUnlocks(_user));
        Assert.Single(_gateway.DirectMessages); // announced exactly once
        Assert.Contains("First Watch", _gateway.DirectMessages[0].Content);
    }

    [Fact]
    public async Task DmFailure_NeverRollsBackUnlock()
    {
        _config.Config.CustomAchievementsJson =
            """[{"id":"first_watch","name":"First Watch","description":"d","metric":"watch_ticks","threshold":1}]""";
        LinkUser();
        _gateway.FailNextSend = true; // DM blows up on the first announce
        var service = NewService();
        InsertStats(_user, Guid.NewGuid(), totalTicks: 100);

        var first = await service.EvaluateAsync(_user); // must not throw
        Assert.Equal(new[] { "first_watch" }, first);

        // unlock survives the announcement failure
        Assert.Contains("first_watch", _store.GetUnlocks(_user));
        Assert.Empty(_gateway.DirectMessages);

        // and a later evaluation stays silent (no re-announce)
        var second = await service.EvaluateAsync(_user);
        Assert.Empty(second);
        Assert.Empty(_gateway.DirectMessages);
        Assert.Contains(_announcerLog.Entries,
            e => e.Message.Contains("announcement failed", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task UnlinkedUser_SkipsDm_ButUnlockStands()
    {
        _config.Config.CustomAchievementsJson =
            """[{"id":"first_watch","name":"First Watch","description":"d","metric":"watch_ticks","threshold":1}]""";
        // no link configured — FindByJellyfinUserAsync returns null by default
        var service = NewService();
        InsertStats(_user, Guid.NewGuid(), totalTicks: 100);

        await service.EvaluateAsync(_user);

        Assert.Contains("first_watch", _store.GetUnlocks(_user));
        Assert.Empty(_gateway.DirectMessages);
        Assert.Contains(_announcerLog.Entries,
            e => e.Message.Contains("no Discord link", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void CustomDefinitions_MergeOverSeeds_AndSkipInvalid()
    {
        // override a seed (film_fan 50 -> 1) + add a new one + one broken row
        _config.Config.CustomAchievementsJson = """
            [
              {"id":"film_fan","name":"Film Fan (Easy)","description":"one movie","metric":"movies","threshold":1},
              {"id":"first_watch","name":"First Watch","description":"anything","metric":"watch_ticks","threshold":1},
              {"id":"broken","name":"No Metric","metric":"not_a_metric","threshold":5}
            ]
            """;
        var service = NewService();

        var defs = service.LoadDefinitions();
        var filmFan = Assert.Single(defs, d => d.Id == "film_fan");
        Assert.Equal(1, filmFan.Threshold); // custom wins over seed
        Assert.Equal("Film Fan (Easy)", filmFan.Name);
        Assert.Contains(defs, d => d.Id == "first_watch"); // custom added
        Assert.Contains(defs, d => d.Id == "no_life"); // seeds kept
        Assert.DoesNotContain(defs, d => d.Id == "broken"); // invalid skipped
        Assert.Contains(_serviceLog.Entries,
            e => e.Message.Contains("Custom achievements", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task NightOwl_FiresForAfter0200Local_NotForDaytime()
    {
        // TestClock's local zone is UTC: 02:30Z counts, 12:00Z does not
        var nightStart = new DateTimeOffset(2024, 10, 4, 2, 30, 0, TimeSpan.Zero)
            .ToUnixTimeSeconds();
        InsertSession(_user, Guid.NewGuid(), nightStart);
        var service = NewService();

        var unlocked = await service.EvaluateAsync(_user);
        Assert.Contains("night_owl", unlocked);

        // daytime session for a fresh user never unlocks it
        var dayUser = Guid.NewGuid();
        var dayStart = new DateTimeOffset(2024, 10, 5, 12, 0, 0, TimeSpan.Zero)
            .ToUnixTimeSeconds();
        InsertSession(dayUser, Guid.NewGuid(), dayStart);
        var dayUnlocked = await service.EvaluateAsync(dayUser);
        Assert.DoesNotContain("night_owl", dayUnlocked);
    }

    [Fact]
    public void BingeWatcher_CountsLocalDaysWithThreeDistinctEpisodes()
    {
        var service = NewService();
        var day1 = new DateTimeOffset(2024, 10, 4, 20, 0, 0, TimeSpan.Zero);
        var day2 = day1.AddDays(1);
        var day3 = day1.AddDays(2);

        // three distinct episodes on each of three days + one extra movie day
        // (movies must NOT count toward the binge)
        foreach (var day in new[] { day1, day2, day3 })
        {
            for (var i = 0; i < 3; i++)
            {
                var episode = Guid.NewGuid();
                _items.Set(episode, AchievementItemKind.Episode, seriesId: Guid.NewGuid());
                InsertSession(_user, episode, day.AddHours(i).ToUnixTimeSeconds());
            }
        }

        var movieDay = Guid.NewGuid();
        _items.Set(movieDay, AchievementItemKind.Movie);
        InsertSession(_user, movieDay, day1.AddHours(9).ToUnixTimeSeconds());
        InsertStats(_user, movieDay, 100); // MovieCount reads playback_stats

        var metrics = service.ComputeMetrics(_user);
        Assert.Equal(3, metrics[AchievementMetric.BingeDays]);
        Assert.Equal(1, metrics[AchievementMetric.MovieCount]);
    }

    [Fact]
    public async Task Recompute_PicksUpRaisedThresholds()
    {
        // threshold too high to unlock...
        _config.Config.CustomAchievementsJson =
            """[{"id":"first_watch","name":"First Watch","description":"d","metric":"watch_ticks","threshold":1000000}]""";
        var service = NewService();
        InsertStats(_user, Guid.NewGuid(), totalTicks: 500);
        Assert.Empty(await service.EvaluateAsync(_user));
        Assert.Empty(_store.GetUnlocks(_user));

        // ...admin lowers it, recompute unlocks (issue #50 recompute command)
        _config.Config.CustomAchievementsJson =
            """[{"id":"first_watch","name":"First Watch","description":"d","metric":"watch_ticks","threshold":100}]""";
        var recompute = await service.RecomputeAsync(_user);
        Assert.Equal(new[] { "first_watch" }, recompute);
        Assert.Contains("first_watch", _store.GetUnlocks(_user));
    }

    [Fact]
    public async Task SeriesAndEpisodeMetrics_UseItemKinds()
    {
        var movie = Guid.NewGuid();
        var ep1 = Guid.NewGuid();
        var ep2 = Guid.NewGuid();
        var seriesA = Guid.NewGuid();
        var seriesB = Guid.NewGuid();
        _items.Set(movie, AchievementItemKind.Movie);
        _items.Set(ep1, AchievementItemKind.Episode, seriesId: seriesA);
        _items.Set(ep2, AchievementItemKind.Episode, seriesId: seriesB);
        InsertStats(_user, movie, 100);
        InsertStats(_user, ep1, 100);
        InsertStats(_user, ep2, 100);

        var service = NewService();
        var metrics = service.ComputeMetrics(_user);
        Assert.Equal(1, metrics[AchievementMetric.MovieCount]);
        Assert.Equal(2, metrics[AchievementMetric.EpisodeCount]);
        Assert.Equal(2, metrics[AchievementMetric.SeriesCount]);
    }

    [Fact]
    public async Task ChannelMode_PostsToConfiguredChannel()
    {
        _config.Config.AnnouncementMode = "channel";
        _config.Config.AnnouncementChannelId = "123456789012345678"; // 18 digits (M0 lesson)
        _config.Config.CustomAchievementsJson =
            """[{"id":"first_watch","name":"First Watch","description":"d","metric":"watch_ticks","threshold":1}]""";
        var service = NewService();
        InsertStats(_user, Guid.NewGuid(), totalTicks: 100);

        await service.EvaluateAsync(_user);

        Assert.Single(_gateway.ChannelMessages);
        Assert.Equal("123456789012345678", _gateway.ChannelMessages[0].ChannelId);
        Assert.Empty(_gateway.DirectMessages);
    }

    [Fact]
    public async Task DisabledMode_UnlocksSilently()
    {
        _config.Config.AnnouncementMode = "disabled";
        _config.Config.CustomAchievementsJson =
            """[{"id":"first_watch","name":"First Watch","description":"d","metric":"watch_ticks","threshold":1}]""";
        var service = NewService();
        InsertStats(_user, Guid.NewGuid(), totalTicks: 100);

        await service.EvaluateAsync(_user);

        Assert.Contains("first_watch", _store.GetUnlocks(_user));
        Assert.Empty(_gateway.DirectMessages);
        Assert.Empty(_gateway.ChannelMessages);
    }

    [Fact]
    public void ParseCustom_AcceptsIssueSlugs()
    {
        Assert.True(SeedAchievements.TryParseMetric("watch_ticks", out var ticks));
        Assert.Equal(AchievementMetric.WatchTicks, ticks);
        Assert.True(SeedAchievements.TryParseMetric("binge_days", out var binge));
        Assert.Equal(AchievementMetric.BingeDays, binge);
        Assert.True(SeedAchievements.TryParseMetric("MovieCount", out var movies));
        Assert.Equal(AchievementMetric.MovieCount, movies);
        Assert.False(SeedAchievements.TryParseMetric("nonsense", out _));
    }

    // ---------------------------------------------------------------- fakes

    private sealed class FakeItemInfo : IGamificationItemInfo
    {
        private readonly Dictionary<Guid, (AchievementItemKind Kind, Guid? Series)> _items = new();

        public void Set(Guid id, AchievementItemKind kind, Guid? seriesId = null)
            => _items[id] = (kind, seriesId);

        public AchievementItemKind KindOf(Guid itemId)
            => _items.TryGetValue(itemId, out var entry) ? entry.Kind : AchievementItemKind.Other;

        public Guid? SeriesIdOf(Guid itemId)
            => _items.TryGetValue(itemId, out var entry) ? entry.Series : null;

        public string TitleOf(Guid itemId) => "item-" + itemId.ToString("N")[..6];
    }

    private sealed class TestClock : TimeProvider
    {
        private DateTimeOffset _now = DateTimeOffset.UnixEpoch.AddDays(20000);

        public override DateTimeOffset GetUtcNow() => _now;

        // deterministic night-window math: treat the server as UTC
        public override TimeZoneInfo LocalTimeZone => TimeZoneInfo.Utc;

        public void Advance(TimeSpan by) => _now += by;
    }
}
