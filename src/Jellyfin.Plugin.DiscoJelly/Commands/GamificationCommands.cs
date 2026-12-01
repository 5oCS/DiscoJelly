using System.Collections.Concurrent;
using System.Globalization;
using Discord;
using Jellyfin.Plugin.DiscoJelly.Configuration;
using Jellyfin.Plugin.DiscoJelly.Gamification;
using Jellyfin.Plugin.DiscoJelly.Sso;
using Microsoft.Extensions.Logging;
using Jellyfin.Plugin.DiscoJelly.RateLimiting;

namespace Jellyfin.Plugin.DiscoJelly.Commands;

/// <summary>
/// Player-facing gamification commands (M5.6/#52):
/// /account dashboard with privacy buttons, /leaderboard with a refresh
/// button, /achievements with progress bars. Personal data is ephemeral;
/// leaderboards are public unless <c>LeaderboardEphemeral</c> says
/// otherwise. Per-user command pacing goes through the shared
/// OperationRateLimiter (M6.5/#58).
/// </summary>
public sealed class GamificationCommands
{
    private readonly LeaderboardService _boards;
    private readonly PlaybackSessionStore _playback;
    private readonly AchievementService _achievements;
    private readonly AchievementStore _achievementStore;
    private readonly IGamificationItemInfo _items;
    private readonly ILinkStore _links;
    private readonly IPluginConfigProvider _config;
    private readonly OperationRateLimiter _limiter;
    private readonly ILogger<GamificationCommands> _log;

    /// <summary>Initializes a new instance of the <see cref="GamificationCommands"/> class.</summary>
    /// <param name="boards">Leaderboard service.</param>
    /// <param name="playback">Playback stats store.</param>
    /// <param name="achievements">Achievement evaluator.</param>
    /// <param name="achievementStore">Achievement ledger.</param>
    /// <param name="items">Item titles/kinds.</param>
    /// <param name="links">Discord ↔ Jellyfin links.</param>
    /// <param name="config">Plugin config.</param>
    /// <param name="time">Clock (cooldowns; injectable for tests).</param>
    /// <param name="log">Logger.</param>
    public GamificationCommands(
        LeaderboardService boards,
        PlaybackSessionStore playback,
        AchievementService achievements,
        AchievementStore achievementStore,
        IGamificationItemInfo items,
        ILinkStore links,
        IPluginConfigProvider config,
        TimeProvider? time = null,
        ILogger<GamificationCommands>? log = null,
        OperationRateLimiter? limiter = null)
    {
        _boards = boards;
        _playback = playback;
        _achievements = achievements;
        _achievementStore = achievementStore;
        _items = items;
        _links = links;
        _config = config;
        _limiter = limiter ?? new OperationRateLimiter(config, time);
        _log = log ?? Microsoft.Extensions.Logging.Abstractions.NullLogger<GamificationCommands>.Instance;
    }

    /// <summary>Registers the three slash commands and their buttons.</summary>
    /// <param name="registry">Target registry.</param>
    public void Register(CommandRegistry registry)
    {
        ArgumentNullException.ThrowIfNull(registry);

        registry.Register(new CommandDefinition(
            "discojelly-account", "Your stats dashboard", HandleAccountAsync));

        registry.Register(new CommandDefinition(
            "discojelly-leaderboard",
            "Ranked stats",
            HandleLeaderboardAsync,
            new[]
            {
                new CommandParameter(
                    "metric", "watch|movies|episodes|series (default from config)",
                    CommandParameterType.String, Required: false),
                new CommandParameter(
                    "period", "today|week|month|year|all (default all)",
                    CommandParameterType.String, Required: false),
            }));

        registry.Register(new CommandDefinition(
            "discojelly-achievements", "Your achievements", HandleAchievementsAsync));

        // Privacy buttons on /account (exact custom ids).
        registry.RegisterComponent(
            "discojelly:privacy:public", interaction => SetPrivacyAsync(interaction, "public"));
        registry.RegisterComponent(
            "discojelly:privacy:private", interaction => SetPrivacyAsync(interaction, "private"));
        registry.RegisterComponent(
            "discojelly:privacy:anonymous", interaction => SetPrivacyAsync(interaction, "anonymous"));

        // Refresh button on /leaderboard: metric+period ride in the custom id
        // so the click is stateless (4 metrics x 5 periods).
        foreach (LeaderboardMetric metric in Enum.GetValues<LeaderboardMetric>())
        {
            foreach (LeaderboardPeriod period in Enum.GetValues<LeaderboardPeriod>())
            {
                var capturedMetric = metric;
                var capturedPeriod = period;
                registry.RegisterComponent(
                    $"discojelly:lb:refresh:{Slug(metric)}:{Slug(period)}",
                    interaction => HandleRefreshAsync(
                        interaction, capturedMetric, capturedPeriod));
            }
        }
    }

    // ---------------------------------------------------------------- handlers

    private async Task HandleAccountAsync(IDiscoInteraction interaction)
    {
        if (!await TryPersonalRateAsync(interaction, "account").ConfigureAwait(false))
        {
            return;
        }

        var user = await ResolveUserAsync(interaction).ConfigureAwait(false);
        if (user is null)
        {
            return;
        }

        var userId = user.Value;
        var stats = _playback.GetStats(userId) ?? (0, 0);
        var privacy = _boards.GetVisibility(userId);
        var recentTitles = _playback.GetRecentItems(userId, 3)
            .Select(entry => _items.TitleOf(entry.ItemId))
            .ToList();

        var embed = GamificationEmbeds.BuildDashboard(
            stats.Ticks, stats.Sessions, privacy, recentTitles);

        await interaction.RespondAsync(
            string.Empty,
            embed,
            PrivacyButtons(privacy),
            ephemeral: true).ConfigureAwait(false); // personal data (#52)
    }

    private async Task HandleLeaderboardAsync(IDiscoInteraction interaction)
    {
        if (!await TryPersonalRateAsync(interaction, "leaderboard").ConfigureAwait(false))
        {
            return;
        }

        var user = await ResolveUserAsync(interaction).ConfigureAwait(false);
        if (user is null)
        {
            return;
        }

        // Metric omitted -> configured default (M5.7/#53); an explicit but
        // unknown value still gets the usage error.
        var metricRaw = _config.Current.DefaultLeaderboardMetric;
        TryGetOption(interaction, "metric", out var explicitMetric);
        if (explicitMetric is not null)
        {
            metricRaw = explicitMetric;
        }

        if (!TryParseMetric(metricRaw ?? "watch", out var metric))
        {
            await interaction.RespondAsync(
                "Usage: /leaderboard metric:watch|movies|episodes|series " +
                "period:today|week|month|year|all",
                ephemeral: true).ConfigureAwait(false);
            return;
        }

        var period = LeaderboardPeriod.AllTime;
        if (TryGetOption(interaction, "period", out var periodRaw)
            && periodRaw is not null
            && !TryParsePeriod(periodRaw, out period))
        {
            await interaction.RespondAsync(
                "Unknown period — use today|week|month|year|all.",
                ephemeral: true).ConfigureAwait(false);
            return;
        }

        var requester = user.Value;
        var rows = _boards.Top(requester, metric, period);
        var rank = _boards.RankOf(requester, metric, period);
        var embed = GamificationEmbeds.BuildBoard(rows, metric, period, rank);

        var refreshId = $"discojelly:lb:refresh:{Slug(metric)}:{Slug(period)}";
        var components = new List<ActionRowBuilder>
        {
            new ActionRowBuilder().AddComponent(new ButtonBuilder()
                .WithCustomId(refreshId)
                .WithLabel("🔄 Refresh")
                .WithStyle(ButtonStyle.Secondary)),
        };

        await interaction.RespondAsync(
            string.Empty,
            embed,
            components,
            ephemeral: _config.Current.LeaderboardEphemeral).ConfigureAwait(false); // public by default (#52)
    }

    private async Task HandleAchievementsAsync(IDiscoInteraction interaction)
    {
        if (!await TryPersonalRateAsync(interaction, "achievements").ConfigureAwait(false))
        {
            return;
        }

        var user = await ResolveUserAsync(interaction).ConfigureAwait(false);
        if (user is null)
        {
            return;
        }

        var userId = user.Value;
        var unlockedIds = _achievementStore.GetUnlocks(userId);
        var withDates = _achievementStore.GetUnlocksWithDates(userId)
            .ToDictionary(entry => entry.AchievementId, entry => entry.UnlockedAtUnix);
        var metrics = _achievements.ComputeMetrics(userId);

        var unlocked = new List<(AchievementDefinition, long)>();
        var locked = new List<(AchievementDefinition, long)>();
        foreach (var def in _achievements.LoadDefinitions())
        {
            if (unlockedIds.Contains(def.Id))
            {
                unlocked.Add((def, withDates.GetValueOrDefault(def.Id)));
            }
            else
            {
                var current = metrics.GetValueOrDefault(def.Metric);
                locked.Add((def, current));
            }
        }

        var embed = GamificationEmbeds.BuildAchievements(unlocked, locked);
        await interaction.RespondAsync(
            string.Empty,
            embed,
            ephemeral: true).ConfigureAwait(false); // personal data (#52)
    }

    private async Task HandleRefreshAsync(
        IDiscoInteraction interaction,
        LeaderboardMetric metric,
        LeaderboardPeriod period)
    {
        if (!await TryPersonalRateAsync(interaction, "leaderboard").ConfigureAwait(false))
        {
            return;
        }

        var user = await ResolveUserAsync(interaction).ConfigureAwait(false);
        if (user is null)
        {
            return;
        }

        var requester = user.Value;
        var rows = _boards.Top(requester, metric, period);
        var rank = _boards.RankOf(requester, metric, period);
        var embed = GamificationEmbeds.BuildBoard(rows, metric, period, rank);
        await interaction.RespondAsync(
            string.Empty,
            embed,
            ephemeral: _config.Current.LeaderboardEphemeral).ConfigureAwait(false);
    }

    private async Task SetPrivacyAsync(IDiscoInteraction interaction, string visibility)
    {
        var user = await ResolveUserAsync(interaction).ConfigureAwait(false);
        if (user is null)
        {
            return;
        }

        _boards.SetVisibility(user.Value, visibility);
        _log.LogInformation(
            "Leaderboard privacy for {User} set to {Visibility} via button",
            user.Value, visibility);

        var label = visibility switch
        {
            "public" => "🌍 Public — you appear on public leaderboards",
            "private" => "🔒 Private — you are hidden from leaderboards",
            _ => "🎭 Anonymous — you appear as “Anonymous”",
        };
        await interaction.RespondAsync(
            $"Privacy updated: {label}",
            ephemeral: true).ConfigureAwait(false);
    }

    // ---------------------------------------------------------------- helpers

    private async Task<Guid?> ResolveUserAsync(IDiscoInteraction interaction)
    {
        if (interaction.DiscordUserId is not { } discordId)
        {
            await interaction.RespondAsync(
                "⚠️ Could not identify your Discord account.",
                ephemeral: true).ConfigureAwait(false);
            return null;
        }

        var link = await _links.FindByDiscordUserAsync(
            discordId.ToString(CultureInfo.InvariantCulture)).ConfigureAwait(false);
        if (link is null)
        {
            await interaction.RespondAsync(
                "⛔ Your Discord account is not linked yet — link it first " +
                "with the SSO flow.",
                ephemeral: true).ConfigureAwait(false);
            return null;
        }

        return link.JellyfinUserId;
    }

    private async Task<bool> TryPersonalRateAsync(IDiscoInteraction interaction, string command)
    {
        if (interaction.DiscordUserId is not { } discordId)
        {
            return true; // ResolveUserAsync reports the real problem
        }

        // Shared M6.5 limiter: personal_command = 1 hit / 5 s per user+command.
        var (allowed, retryAfter) = _limiter.TryAcquire(
            "personal_command", discordId + ":" + command);
        if (!allowed)
        {
            var seconds = Math.Max(1, (int)Math.Ceiling(retryAfter.TotalSeconds));
            await interaction.RespondAsync(
                $"⏳ Slow down — try again in {seconds} second(s).",
                ephemeral: true).ConfigureAwait(false);
            return false;
        }

        return true;
    }

    private static bool TryGetOption(
        IDiscoInteraction interaction,
        string name,
        out string? value)
    {
        if (interaction.Options.TryGetValue(name, out var raw) && raw is not null)
        {
            value = raw.ToString();
            return true;
        }

        value = null;
        return false;
    }

    private static bool TryParseMetric(string raw, out LeaderboardMetric metric)
    {
        switch (raw.Trim().ToLowerInvariant())
        {
            case "watch":
            case "watch_time":
            case "watchtime":
                metric = LeaderboardMetric.WatchTime;
                return true;
            case "movies":
            case "movie":
                metric = LeaderboardMetric.MovieCount;
                return true;
            case "episodes":
            case "episode":
                metric = LeaderboardMetric.EpisodeCount;
                return true;
            case "series":
                metric = LeaderboardMetric.SeriesCount;
                return true;
            default:
                metric = default;
                return false;
        }
    }

    private static bool TryParsePeriod(string raw, out LeaderboardPeriod period)
    {
        switch (raw.Trim().ToLowerInvariant())
        {
            case "today":
                period = LeaderboardPeriod.Today;
                return true;
            case "week":
                period = LeaderboardPeriod.Week;
                return true;
            case "month":
                period = LeaderboardPeriod.Month;
                return true;
            case "year":
                period = LeaderboardPeriod.Year;
                return true;
            case "all":
            case "alltime":
            case "all_time":
                period = LeaderboardPeriod.AllTime;
                return true;
            default:
                period = default;
                return false;
        }
    }

    private static string Slug(LeaderboardMetric metric)
        => metric switch
        {
            LeaderboardMetric.WatchTime => "watch",
            LeaderboardMetric.MovieCount => "movies",
            LeaderboardMetric.EpisodeCount => "episodes",
            _ => "series",
        };

    private static string Slug(LeaderboardPeriod period)
        => period switch
        {
            LeaderboardPeriod.Today => "today",
            LeaderboardPeriod.Week => "week",
            LeaderboardPeriod.Month => "month",
            LeaderboardPeriod.Year => "year",
            _ => "all",
        };

    private static List<ActionRowBuilder> PrivacyButtons(string current)
    {
        var row = new ActionRowBuilder();
        foreach (var (id, label) in new[]
                 {
                     ("public", "🌍 Public"),
                     ("private", "🔒 Private"),
                     ("anonymous", "🎭 Anonymous"),
                 })
        {
            var labelWithState = current == id ? $"✓ {label}" : label;
            row = row.WithButton(new ButtonBuilder()
                .WithCustomId($"discojelly:privacy:{id}")
                .WithLabel(labelWithState)
                .WithStyle(ButtonStyle.Secondary));
        }

        return new List<ActionRowBuilder> { row };
    }
}
