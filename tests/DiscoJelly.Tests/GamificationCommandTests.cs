using DiscoJelly.Tests;
using Discord;
using Discord.WebSocket;
using Jellyfin.Plugin.DiscoJelly.Commands;
using Jellyfin.Plugin.DiscoJelly.Configuration;
using Jellyfin.Plugin.DiscoJelly.Data;
using Jellyfin.Plugin.DiscoJelly.Gamification;
using Jellyfin.Plugin.DiscoJelly.Sso;
using Microsoft.Extensions.Logging;
using NSubstitute;
using Xunit;

namespace Jellyfin.Plugin.DiscoJelly.Tests;

/// <summary>
/// M5.6 (#52) — /account, /leaderboard, /achievements: exact embed
/// snapshots (CI-pinned), privacy toggle persistence, component routing
/// (published vs dispatched), cooldown, ephemeral policy.
/// </summary>
public sealed class GamificationCommandTests : IDisposable
{
    private const ulong DiscordUser = 777;

    private readonly string _dir = Path.Combine(
        Path.GetTempPath(), "discojelly-cmd-" + Guid.NewGuid().ToString("N"));
    private readonly DiscoJellyDatabase _db;
    private readonly PlaybackSessionStore _playback;
    private readonly AchievementStore _achievements;
    private readonly LeaderboardService _boards;
    private readonly AchievementService _achievementService;
    private readonly GamificationCommands _commands;
    private readonly CommandRegistry _registry;
    private readonly FakeConfigProvider _config = new() { Config = new PluginConfiguration() };
    private readonly ILinkStore _links = Substitute.For<ILinkStore>();
    private readonly FixedItems _items = new();
    private readonly FixedUsers _users = new();
    private readonly TestClock _clock = new(new DateTimeOffset(
        2026, 6, 15, 12, 0, 0, TimeSpan.Zero));

    private readonly Guid _user = Guid.Parse("aaaaaaaa-aaaa-aaaa-aaaa-aaaaaaaaaaaa");
    private readonly Guid _rival = Guid.Parse("bbbbbbbb-bbbb-bbbb-bbbb-bbbbbbbbbbbb");
    private readonly Guid _movie = Guid.Parse("11111111-1111-1111-1111-111111111111");
    private readonly Guid _movie2 = Guid.Parse("22222222-2222-2222-2222-222222222222");

    public GamificationCommandTests()
    {
        Directory.CreateDirectory(_dir);
        _db = new DiscoJellyDatabase(Path.Combine(_dir, "discojelly.db"));
        new DiscoJellyMigrator(_db).Migrate();
        _playback = new PlaybackSessionStore(_db);
        _achievements = new AchievementStore(_db);
        _boards = new LeaderboardService(_db, _items, _users, _clock);
        var announcer = new AchievementAnnouncer(
            _config, new FakeGateway(), _links,
            new CapturingLogger<AchievementAnnouncer>());
        _achievementService = new AchievementService(
            _achievements, _items, _config, announcer, _clock,
            new CapturingLogger<AchievementService>());

        _items.Set(_movie, AchievementItemKind.Movie, title: "The Matrix");
        _items.Set(_movie2, AchievementItemKind.Movie, title: "Alien");

        _links.FindByDiscordUserAsync(DiscordUser.ToString(), Arg.Any<CancellationToken>())
            .Returns(new LinkEntry
            {
                JellyfinUserId = _user,
                DiscordId = DiscordUser.ToString(),
                DiscordUsername = "tester",
            });

        _config.Config.CommandScope = CommandScope.Global;
        _registry = new CommandRegistry(
            new CapturingLogger<CommandRegistry>(), _config);
        _commands = new GamificationCommands(
            _boards, _playback, _achievementService, _achievements,
            _items, _links, _config, _clock);
        _commands.Register(_registry);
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

    // ---------------------------------------------------------------- snapshots

    [Fact]
    public async Task Account_EMBED_SNAPSHOT()
    {
        // 1h 02m of watch time, 3 sessions, two recent titles (newest first)
        InsertStats(_user, _movie, totalTicks: 37_200_000_000, plays: 3, lastPlayed: 100);
        InsertStats(_user, _movie2, totalTicks: 10, plays: 1, lastPlayed: 200);

        var interaction = new FakeComponentInteraction
        {
            CommandName = "account",
            DiscordUserId = DiscordUser,
        };
        await _registry.DispatchAsync(interaction);

        var embed = interaction.LastEmbed!;
        Assert.Equal("📊 Your stats dashboard", embed.Title);
        Assert.Equal(
            "**Watch time:** 1h 02m\n" +
            "**Sessions:** 4\n" +
            "**Privacy:** public",
            embed.Description);
        Assert.Equal(
            "Continue watching",
            embed.Fields[0].Name);
        Assert.Equal(
            "1. Alien\n2. The Matrix",
            embed.Fields[0].Value);
        Assert.Equal(
            "Use the buttons below to change your privacy",
            embed.Footer?.Text);
        Assert.True(interaction.LastEphemeral); // personal data (#52)
        Assert.NotNull(interaction.LastRows);
        Assert.Contains(interaction.LastRows!, row => row.Components
            .OfType<ButtonBuilder>()
            .Any(button => button.CustomId == "discojelly:privacy:private"));
    }

    [Fact]
    public async Task Leaderboard_EMBED_SNAPSHOT()
    {
        // rival 300s, requester 100s — both public, same week
        InsertSession(_rival, _movie, _clock.GetUtcNow(), ticks: 3_000_000_000);
        InsertSession(_user, _movie2, _clock.GetUtcNow(), ticks: 1_000_000_000);

        var interaction = new FakeComponentInteraction
        {
            CommandName = "leaderboard",
            DiscordUserId = DiscordUser,
            Options = new Dictionary<string, object?>
            {
                ["metric"] = "watch",
                ["period"] = "week",
            },
        };
        await _registry.DispatchAsync(interaction);

        var embed = interaction.LastEmbed!;
        Assert.Equal("🏆 Leaderboard — watch time (this week)", embed.Title);
        Assert.Equal(
            "🥇 **user-bbbbbbbb** — 5m\n" +
            "🥈 **user-aaaaaaaa** — 1m 40s *(you)*",
            embed.Description);
        Assert.Equal("Your rank: #2", embed.Footer?.Text);
        Assert.False(interaction.LastEphemeral); // public by default (#52)
        Assert.Contains(interaction.LastRows!, row => row.Components
            .OfType<ButtonBuilder>()
            .Any(button => button.CustomId == "discojelly:lb:refresh:watch:week"));
    }

    [Fact]
    public async Task Achievements_EMBED_SNAPSHOT()
    {
        // one unlock at a fixed date; everything else locked at 0
        _achievements.EnsureSeeded(SeedAchievements.All);
        _achievements.TryInsertUnlock(
            _user, "film_fan", new DateTimeOffset(2026, 6, 1, 8, 0, 0, TimeSpan.Zero)
                .ToUnixTimeSeconds());

        var interaction = new FakeComponentInteraction
        {
            CommandName = "achievements",
            DiscordUserId = DiscordUser,
        };
        await _registry.DispatchAsync(interaction);

        var embed = interaction.LastEmbed!;
        Assert.Equal("🏅 Achievements", embed.Title);
        var lines = embed.Description!.Split('\n');
        Assert.Equal("### Unlocked", lines[0]);
        Assert.Equal("✅ **Film Fan** — 2026-06-01", lines[1]);
        Assert.Equal("### Locked", lines[2]);
        // seeds are ordered by id: binge_watcher, cineaste, night_owl, no_life, series_junkie
        Assert.Equal(
            "🔒 **Binge Watcher** — `0/3` ▱▱▱▱▱▱▱▱▱▱",
            lines[3]);
        Assert.Equal(
            "🔒 **Cineaste** — `0/250` ▱▱▱▱▱▱▱▱▱▱",
            lines[4]);
        Assert.Equal(
            "🔒 **Night Owl** — `0/1` ▱▱▱▱▱▱▱▱▱▱",
            lines[5]);
        Assert.Equal(
            "🔒 **No Life** — `0/36,000,000,000,000` ▱▱▱▱▱▱▱▱▱▱",
            lines[6]);
        Assert.Equal(
            "🔒 **Series Junkie** — `0/500` ▱▱▱▱▱▱▱▱▱▱",
            lines[7]);
        Assert.Equal("1 unlocked · 5 remaining", embed.Footer?.Text);
        Assert.True(interaction.LastEphemeral);
    }

    [Fact]
    public void ProgressBar_HalfAndFull()
    {
        Assert.Equal("▰▰▰▰▰▱▱▱▱▱", GamificationEmbeds.ProgressBar(5, 10));
        Assert.Equal("▰▰▰▰▰▰▰▰▰▰", GamificationEmbeds.ProgressBar(10, 10));
        Assert.Equal("▰▰▰▰▰▰▰▰▰▰", GamificationEmbeds.ProgressBar(999, 10));
        Assert.Equal("▱▱▱▱▱▱▱▱▱▱", GamificationEmbeds.ProgressBar(0, 10));
    }

    [Fact]
    public void FormatWatchTime_Boundaries()
    {
        Assert.Equal("0s", GamificationEmbeds.FormatWatchTime(0));
        Assert.Equal("45s", GamificationEmbeds.FormatWatchTime(450_000_000));
        Assert.Equal("45m", GamificationEmbeds.FormatWatchTime(27_000_000_000));
        Assert.Equal("4h 05m", GamificationEmbeds.FormatWatchTime(147_000_000_000));
        Assert.Equal("3d 4h", GamificationEmbeds.FormatWatchTime(2_736_000_000_000));
    }

    // ---------------------------------------------------------------- privacy toggle

    [Fact]
    public async Task PrivacyButton_Persists_AndRespondsEphemeral()
    {
        var interaction = new FakeComponentInteraction
        {
            CommandName = "discojelly:privacy:private",
            DiscordUserId = DiscordUser,
        };
        await _registry.DispatchAsync(interaction);

        Assert.Equal("private", _boards.GetVisibility(_user));
        Assert.Contains(interaction.Responses,
            r => r.Ephemeral && r.Content.Contains("Privacy updated"));
    }

    [Fact]
    public async Task PrivacyButton_AnonymousMasking_VisibleOnBoard()
    {
        InsertSession(_user, _movie, _clock.GetUtcNow(), ticks: 100_000_000);
        await _registry.DispatchAsync(new FakeComponentInteraction
        {
            CommandName = "discojelly:privacy:anonymous",
            DiscordUserId = DiscordUser,
        });

        var board = new FakeComponentInteraction
        {
            CommandName = "leaderboard",
            DiscordUserId = DiscordUser,
            Options = new Dictionary<string, object?> { ["metric"] = "watch" },
        };
        await _registry.DispatchAsync(board);

        // the requester sees their own row, masked as Anonymous
        Assert.Contains("Anonymous", board.LastEmbed!.Description);
        Assert.DoesNotContain("user-aaaaaaaa", board.LastEmbed!.Description);
    }

    // ---------------------------------------------------------------- routing / policy

    [Fact]
    public void ComponentRoutes_AreDispatchedButNeverPublished()
    {
        var published = _registry.Definitions.Select(d => d.Name).ToList();
        Assert.Equal(
            new[] { "account", "achievements", "leaderboard" },
            published);
        // ...while the registry still dispatches the component routes
        Assert.Equal(3 + 3 + (4 * 5), _registry.Count); // slash + privacy + refresh
    }

    [Fact]
    public async Task UnknownComponent_AcknowledgedEphemerallyNotThrown()
    {
        var interaction = new FakeComponentInteraction
        {
            CommandName = "discojelly:nothing-here",
            DiscordUserId = DiscordUser,
        };
        await _registry.DispatchAsync(interaction);

        // Never throws — and answers instead of staying silent, so Discord
        // does not show "The application did not respond" (issue #105).
        var response = Assert.Single(interaction.Responses);
        Assert.Contains("isn't registered", response.Content, StringComparison.Ordinal);
        Assert.True(response.Ephemeral);
    }

    [Fact]
    public async Task UnlinkedUser_GetsLinkRemediation()
    {
        var interaction = new FakeComponentInteraction
        {
            CommandName = "account",
            DiscordUserId = 999, // no link configured
        };
        await _registry.DispatchAsync(interaction);

        Assert.Contains(interaction.Responses,
            r => r.Ephemeral && r.Content.Contains("not linked"));
        Assert.Null(interaction.LastEmbed);
    }

    [Fact]
    public async Task Account_Cooldown_SlowsSecondInvocation()
    {
        InsertStats(_user, _movie, totalTicks: 10, plays: 1, lastPlayed: 1);

        var first = new FakeComponentInteraction
        {
            CommandName = "account",
            DiscordUserId = DiscordUser,
        };
        await _registry.DispatchAsync(first);
        Assert.NotNull(first.LastEmbed);

        var second = new FakeComponentInteraction
        {
            CommandName = "account",
            DiscordUserId = DiscordUser,
        };
        await _registry.DispatchAsync(second); // same fake clock — still inside window
        Assert.Null(second.LastEmbed);
        Assert.Contains(second.Responses, r => r.Content.Contains("Slow down"));

        _clock.Advance(TimeSpan.FromSeconds(6));
        var third = new FakeComponentInteraction
        {
            CommandName = "account",
            DiscordUserId = DiscordUser,
        };
        await _registry.DispatchAsync(third);
        Assert.NotNull(third.LastEmbed);
    }

    [Fact]
    public async Task Leaderboard_InvalidMetric_ShowsUsage()
    {
        var interaction = new FakeComponentInteraction
        {
            CommandName = "leaderboard",
            DiscordUserId = DiscordUser,
            Options = new Dictionary<string, object?> { ["metric"] = "bananas" },
        };
        await _registry.DispatchAsync(interaction);

        Assert.Contains(interaction.Responses,
            r => r.Ephemeral && r.Content.Contains("Usage:"));
        Assert.Null(interaction.LastEmbed);
    }

    [Fact]
    public async Task LeaderboardEphemeralConfig_MakesBoardPrivate()
    {
        _config.Config.LeaderboardEphemeral = true;
        var interaction = new FakeComponentInteraction
        {
            CommandName = "leaderboard",
            DiscordUserId = DiscordUser,
            Options = new Dictionary<string, object?> { ["metric"] = "watch" },
        };
        await _registry.DispatchAsync(interaction);

        Assert.NotNull(interaction.LastEmbed);
        Assert.True(interaction.LastEphemeral);
    }

    [Fact]
    public async Task RefreshButton_RebuildsBoardFromCustomId()
    {
        InsertSession(_user, _movie, _clock.GetUtcNow(), ticks: 900_000_000);
        var interaction = new FakeComponentInteraction
        {
            CommandName = "discojelly:lb:refresh:watch:week",
            DiscordUserId = DiscordUser,
        };
        await _registry.DispatchAsync(interaction);

        Assert.Equal(
            "🏆 Leaderboard — watch time (this week)",
            interaction.LastEmbed!.Title);
        Assert.Contains("1m 30s", interaction.LastEmbed!.Description); // 900M ticks = 90 s
    }

    // ---------------------------------------------------------------- harness

    private void InsertStats(Guid user, Guid item, long totalTicks, long plays, long lastPlayed)
    {
        using var connection = _db.Open();
        using var command = connection.CreateCommand();
        command.CommandText = """
            INSERT INTO playback_stats (user_id, item_id, play_count, total_ticks, last_played)
            VALUES ($u, $i, $p, $t, $l);
            """;
        command.Parameters.AddWithValue("$u", user.ToString());
        command.Parameters.AddWithValue("$i", item.ToString());
        command.Parameters.AddWithValue("$p", plays);
        command.Parameters.AddWithValue("$t", totalTicks);
        command.Parameters.AddWithValue("$l", lastPlayed);
        command.ExecuteNonQuery();
    }

    private void InsertSession(Guid user, Guid item, DateTimeOffset ended, long ticks)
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
        command.Parameters.AddWithValue("$st", ended.ToUnixTimeSeconds() - 60);
        command.Parameters.AddWithValue("$e", ended.ToUnixTimeSeconds());
        command.Parameters.AddWithValue("$t", ticks);
        command.ExecuteNonQuery();
    }

    /// <summary>Captures everything the handlers respond with.</summary>
    private sealed class FakeComponentInteraction : IDiscoInteraction
    {
        public string CommandName { get; init; } = string.Empty;

        public ulong? GuildId { get; init; }

        public SocketInteraction? Raw => null;

        public ulong? DiscordUserId { get; init; }

        public IReadOnlyDictionary<string, object?> Options { get; init; } =
            new Dictionary<string, object?>();

        public List<(string Content, bool Ephemeral)> Responses { get; } = new();

        public Embed? LastEmbed { get; private set; }

        public IReadOnlyList<ActionRowBuilder>? LastRows { get; private set; }

        public bool LastEphemeral { get; private set; }

        public Task RespondAsync(string content, bool ephemeral)
        {
            Responses.Add((content, ephemeral));
            LastEphemeral = ephemeral;
            return Task.CompletedTask;
        }

        public Task RespondAsync(string content, Embed embed, bool ephemeral)
        {
            Responses.Add((content, ephemeral));
            LastEmbed = embed;
            LastEphemeral = ephemeral;
            return Task.CompletedTask;
        }

        public Task RespondAsync(
            string content,
            Embed embed,
            IReadOnlyList<ActionRowBuilder>? rows,
            bool ephemeral)
        {
            Responses.Add((content, ephemeral));
            LastEmbed = embed;
            LastRows = rows;
            LastEphemeral = ephemeral;
            return Task.CompletedTask;
        }
    }

    private sealed class FixedItems : IGamificationItemInfo
    {
        private readonly Dictionary<Guid, (AchievementItemKind Kind, Guid? Series, string Title)>
            _map = new();

        public void Set(Guid id, AchievementItemKind kind, Guid? series = null, string? title = null)
            => _map[id] = (kind, series, title ?? "item");

        public AchievementItemKind KindOf(Guid itemId)
            => _map.TryGetValue(itemId, out var e) ? e.Kind : AchievementItemKind.Other;

        public Guid? SeriesIdOf(Guid itemId)
            => _map.TryGetValue(itemId, out var e) ? e.Series : null;

        public string TitleOf(Guid itemId)
            => _map.TryGetValue(itemId, out var e) ? e.Title : "Unknown item";
    }

    private sealed class FixedUsers : IGamificationUsers
    {
        public string DisplayNameOf(Guid userId) => "user-" + userId.ToString("N")[..8];
    }

    private sealed class TestClock : TimeProvider
    {
        private DateTimeOffset _now;

        public TestClock(DateTimeOffset start) => _now = start;

        public override DateTimeOffset GetUtcNow() => _now;

        public override TimeZoneInfo LocalTimeZone => TimeZoneInfo.Utc;

        public void Advance(TimeSpan by) => _now += by;
    }
}
