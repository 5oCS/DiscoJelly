using Discord;
using Jellyfin.Plugin.DiscoJelly.Gamification;

namespace Jellyfin.Plugin.DiscoJelly.Commands;

/// <summary>
/// Pure embed builders for the gamification commands (M5.6/#52). Everything
/// is a function of its inputs — no DB, no clock — so the snapshot tests in
/// CI pin exact strings.
/// </summary>
public static class GamificationEmbeds
{
    private static readonly string[] Medals = { "🥇", "🥈", "🥉" };

    /// <summary>Human watch time: "12s", "45m", "4h 05m", "3d 4h".</summary>
    /// <param name="ticks">Media ticks (100 ns).</param>
    /// <returns>Formatted duration.</returns>
    public static string FormatWatchTime(long ticks)
    {
        var seconds = Math.Max(0, ticks / 10_000_000);
        if (seconds < 60)
        {
            return $"{seconds}s";
        }

        var minutes = seconds / 60;
        var hours = minutes / 60;
        var days = hours / 24;
        if (days > 0)
        {
            return $"{days}d {hours % 24}h";
        }

        if (hours > 0)
        {
            return $"{hours}h {minutes % 60:D2}m";
        }

        var remainder = seconds % 60;
        return remainder == 0 ? $"{minutes}m" : $"{minutes}m {remainder}s";
    }

    /// <summary>
    /// /account dashboard: totals, privacy state, continue-watching top 3.
    /// </summary>
    /// <param name="watchTicks">Lifetime watch ticks.</param>
    /// <param name="sessions">Finished session count.</param>
    /// <param name="privacy">public|private|anonymous.</param>
    /// <param name="recentTitles">Continue-watching titles, newest first.</param>
    /// <returns>Embed payload.</returns>
    public static Embed BuildDashboard(
        long watchTicks,
        long sessions,
        string privacy,
        IReadOnlyList<string> recentTitles)
    {
        var continueWatching = recentTitles.Count > 0
            ? string.Join("\n", recentTitles
                .Select((title, index) => $"{index + 1}. {title}"))
            : "Nothing yet — go watch something!";

        return new EmbedBuilder()
            .WithAuthor("DiscoJelly · /account")
            .WithTitle("📊 Your stats dashboard")
            .WithDescription(
                $"**Watch time:** {FormatWatchTime(watchTicks)}\n" +
                $"**Sessions:** {sessions:N0}\n" +
                $"**Privacy:** {privacy}")
            .AddField("Continue watching", continueWatching, inline: false)
            .WithFooter("Use the buttons below to change your privacy")
            .Build();
    }

    /// <summary>
    /// /leaderboard board: medal-ranked lines + requester rank footer.
    /// </summary>
    /// <param name="rows">Displayed rows (privacy already applied).</param>
    /// <param name="metric">Ranked metric.</param>
    /// <param name="period">Ranked period.</param>
    /// <param name="requesterRank">Requester's full-list rank, if any.</param>
    /// <returns>Embed payload.</returns>
    public static Embed BuildBoard(
        IReadOnlyList<LeaderboardRow> rows,
        LeaderboardMetric metric,
        LeaderboardPeriod period,
        int? requesterRank)
    {
        var lines = rows.Count > 0
            ? rows.Select(row => FormatRow(row, metric))
            : new[] { "No data yet for this period." };

        var footer = requesterRank is { } rank
            ? $"Your rank: #{rank}"
            : "You are unranked — watch something!";

        return new EmbedBuilder()
            .WithAuthor("DiscoJelly · /leaderboard")
            .WithTitle($"🏆 Leaderboard — {MetricLabel(metric)} ({PeriodLabel(period)})")
            .WithDescription(string.Join("\n", lines))
            .WithFooter(footer)
            .Build();
    }

    /// <summary>
    /// /achievements two-phase display: unlocked (with unlock date) then
    /// locked with progress bars like <c>42/50</c>.
    /// </summary>
    /// <param name="unlocked">Unlocked defs with unlock time (unix seconds).</param>
    /// <param name="locked">Locked defs with the current metric value.</param>
    /// <returns>Embed payload.</returns>
    public static Embed BuildAchievements(
        IReadOnlyList<(AchievementDefinition Def, long UnlockedAtUnix)> unlocked,
        IReadOnlyList<(AchievementDefinition Def, long Current)> locked)
    {
        var sections = new List<string>();
        sections.Add("### Unlocked");
        sections.Add(unlocked.Count > 0
            ? string.Join("\n", unlocked.Select(entry =>
                $"✅ **{entry.Def.Name}** — " +
                DateTimeOffset.FromUnixTimeSeconds(entry.UnlockedAtUnix)
                    .UtcDateTime.ToString("yyyy-MM-dd")))
            : "_none yet_");

        sections.Add("### Locked");
        sections.Add(locked.Count > 0
            ? string.Join("\n", locked.Select(entry =>
                $"🔒 **{entry.Def.Name}** — `{entry.Current:N0}/{entry.Def.Threshold:N0}` " +
                ProgressBar(entry.Current, entry.Def.Threshold)))
            : "_all unlocked — congratulations! 🎉_");

        return new EmbedBuilder()
            .WithAuthor("DiscoJelly · /achievements")
            .WithTitle("🏅 Achievements")
            .WithDescription(string.Join("\n", sections))
            .WithFooter($"{unlocked.Count} unlocked · {locked.Count} remaining")
            .Build();
    }

    /// <summary>10-cell progress bar (▰ filled, ▱ empty).</summary>
    /// <param name="current">Current metric value.</param>
    /// <param name="threshold">Unlock threshold.</param>
    /// <returns>Bar string.</returns>
    public static string ProgressBar(long current, long threshold)
    {
        if (threshold <= 0)
        {
            return new string('▰', 10);
        }

        var ratio = Math.Clamp((double)current / threshold, 0, 1);
        var filled = (int)Math.Round(ratio * 10);
        return new string('▰', filled) + new string('▱', 10 - filled);
    }

    private static string FormatRow(LeaderboardRow row, LeaderboardMetric metric)
    {
        var medal = row.Rank <= Medals.Length
            ? Medals[row.Rank - 1]
            : $"**{row.Rank}.**";
        var value = metric == LeaderboardMetric.WatchTime
            ? FormatWatchTime(row.Value)
            : row.Value.ToString("N0");
        var you = row.IsRequester ? " *(you)*" : string.Empty;
        return $"{medal} **{row.DisplayName}** — {value}{you}";
    }

    /// <summary>Display label for a metric.</summary>
    /// <param name="metric">Metric.</param>
    /// <returns>Label.</returns>
    public static string MetricLabel(LeaderboardMetric metric)
        => metric switch
        {
            LeaderboardMetric.WatchTime => "watch time",
            LeaderboardMetric.MovieCount => "movies",
            LeaderboardMetric.EpisodeCount => "episodes",
            _ => "series",
        };

    /// <summary>Display label for a period.</summary>
    /// <param name="period">Period.</param>
    /// <returns>Label.</returns>
    public static string PeriodLabel(LeaderboardPeriod period)
        => period switch
        {
            LeaderboardPeriod.Today => "today",
            LeaderboardPeriod.Week => "this week",
            LeaderboardPeriod.Month => "this month",
            LeaderboardPeriod.Year => "this year",
            _ => "all-time",
        };
}
