using Jellyfin.Plugin.DiscoJelly.Data;
using Microsoft.Data.Sqlite;

namespace Jellyfin.Plugin.DiscoJelly.Gamification;

/// <summary>Leaderboard metric (issue #51).</summary>
public enum LeaderboardMetric
{
    /// <summary>Watch time in ticks.</summary>
    WatchTime,

    /// <summary>Distinct movies.</summary>
    MovieCount,

    /// <summary>Distinct episodes.</summary>
    EpisodeCount,

    /// <summary>Distinct series with a watched episode.</summary>
    SeriesCount,
}

/// <summary>Leaderboard period (issue #51). Today/week/month/year are
/// local-time; week starts Monday.</summary>
public enum LeaderboardPeriod
{
    /// <summary>Local day, since midnight.</summary>
    Today,

    /// <summary>Local week, Monday-start.</summary>
    Week,

    /// <summary>Local calendar month.</summary>
    Month,

    /// <summary>Local calendar year.</summary>
    Year,

    /// <summary>Everything (reads cumulative stats).</summary>
    AllTime,
}

/// <summary>
/// One leaderboard line (issue #51). Anonymous rows carry no user id and
/// the fixed display name "Anonymous".
/// </summary>
/// <param name="Rank">1-based rank in the displayed list.</param>
/// <param name="DisplayUserId">User id string, or empty when masked.</param>
/// <param name="DisplayName">Username, or "Anonymous" when masked.</param>
/// <param name="Value">Metric value.</param>
/// <param name="IsRequester">This row is the requesting user.</param>
/// <param name="IsAnonymous">Row is privacy-masked.</param>
public sealed record LeaderboardRow(
    int Rank,
    string DisplayUserId,
    string DisplayName,
    long Value,
    bool IsRequester,
    bool IsAnonymous);

/// <summary>
/// Privacy-aware leaderboards (issue #51).
///
/// Period-accuracy tradeoff (documented as the issue requires): bounded
/// periods aggregate <c>playback_sessions</c> rows that CLOSED inside the
/// window (a session is bucketed whole by its end time), while all-time
/// reads the cumulative <c>playback_stats</c> rows. Stats alone cannot
/// produce period numbers — their totals are lifetime, so per-period
/// derivation must come from sessions.
///
/// Privacy: private users are excluded from the list entirely; anonymous
/// users appear with the name "Anonymous" and an empty id; the requester's
/// own row is always included (even when private) so /account works.
/// Ties break by earlier last activity, then user id for stability.
/// </summary>
public sealed class LeaderboardService
{
    private readonly DiscoJellyDatabase _db;
    private readonly IGamificationItemInfo _items;
    private readonly IGamificationUsers _users;
    private readonly TimeProvider _time;

    /// <summary>Initializes a new instance of the <see cref="LeaderboardService"/> class.</summary>
    /// <param name="db">Database (already migrated).</param>
    /// <param name="items">Item-kind resolver.</param>
    /// <param name="users">Display-name resolver.</param>
    /// <param name="time">Clock (period bounds; injectable for tests).</param>
    public LeaderboardService(
        DiscoJellyDatabase db,
        IGamificationItemInfo items,
        IGamificationUsers users,
        TimeProvider? time = null)
    {
        _db = db;
        _items = items;
        _users = users;
        _time = time ?? TimeProvider.System;
    }

    /// <summary>
    /// Top-N rows for a metric/period with privacy applied. The requester's
    /// row is merged in when it falls outside the top slice (its rank is
    /// its position in the full ranked list).
    /// </summary>
    /// <param name="requesterId">Asking user.</param>
    /// <param name="metric">Metric to rank by.</param>
    /// <param name="period">Period window.</param>
    /// <param name="topN">Slice size (default 10).</param>
    /// <returns>Displayed rows, best first.</returns>
    public IReadOnlyList<LeaderboardRow> Top(
        Guid requesterId,
        LeaderboardMetric metric,
        LeaderboardPeriod period,
        int topN = 10)
    {
        if (topN <= 0)
        {
            return Array.Empty<LeaderboardRow>();
        }

        var ranked = RankAll(requesterId, metric, period);
        if (ranked.Count == 0)
        {
            return Array.Empty<LeaderboardRow>();
        }

        var displayed = ranked.Take(topN).ToList();
        if (displayed.All(row => !row.IsRequester))
        {
            var self = ranked.First(row => row.IsRequester);
            displayed.Add(self); // requester always sees self (#51)
        }

        return displayed;
    }

    /// <summary>
    /// Requester's 1-based rank in the full privacy-filtered list, or null
    /// when the requester has no rows at all.
    /// </summary>
    /// <param name="requesterId">Asking user.</param>
    /// <param name="metric">Metric to rank by.</param>
    /// <param name="period">Period window.</param>
    /// <returns>Rank or null.</returns>
    public int? RankOf(
        Guid requesterId,
        LeaderboardMetric metric,
        LeaderboardPeriod period)
        => RankAll(requesterId, metric, period)
            .FirstOrDefault(row => row.IsRequester)?.Rank;

    /// <summary>Sets privacy visibility (public|private|anonymous).</summary>
    /// <param name="userId">Jellyfin user.</param>
    /// <param name="visibility">One of public, private, anonymous.</param>
    /// <exception cref="ArgumentException">Unknown visibility value.</exception>
    public void SetVisibility(Guid userId, string visibility)
    {
        var normalized = visibility.Trim().ToLowerInvariant();
        if (normalized is not ("public" or "private" or "anonymous"))
        {
            throw new ArgumentException(
                $"visibility must be public|private|anonymous, got '{visibility}'",
                nameof(visibility));
        }

        using var connection = _db.Open();
        using var command = connection.CreateCommand();
        command.CommandText = """
            INSERT INTO leaderboard_prefs (user_id, visibility)
            VALUES ($u, $v)
            ON CONFLICT(user_id) DO UPDATE SET visibility = $v;
            """;
        command.Parameters.AddWithValue("$u", userId.ToString());
        command.Parameters.AddWithValue("$v", normalized);
        command.ExecuteNonQuery();
    }

    /// <summary>Stored visibility; defaults to public.</summary>
    /// <param name="userId">Jellyfin user.</param>
    /// <returns>public|private|anonymous.</returns>
    public string GetVisibility(Guid userId)
    {
        using var connection = _db.Open();
        using var command = connection.CreateCommand();
        command.CommandText =
            "SELECT visibility FROM leaderboard_prefs WHERE user_id = $u;";
        command.Parameters.AddWithValue("$u", userId.ToString());
        var result = command.ExecuteScalar();
        return result is null or DBNull ? "public" : (string)result;
    }

    // ---------------------------------------------------------------- internals

    private sealed record RawRow(Guid UserId, long Value, long LastActivity);

    private List<LeaderboardRow> RankAll(
        Guid requesterId,
        LeaderboardMetric metric,
        LeaderboardPeriod period)
    {
        var prefs = LoadPrefs();
        var raw = Collect(metric, period);

        // Privacy filter: private users vanish — except the requester,
        // whose own row is always present (#51).
        var candidates = raw
            .Where(row =>
                row.UserId == requesterId
                || !prefs.TryGetValue(row.UserId, out var visibility)
                || visibility != "private")
            .OrderByDescending(row => row.Value)
            .ThenBy(row => row.LastActivity) // ties: earlier last_played first
            .ThenBy(row => row.UserId) // stable
            .ToList();

        // Guarantee a requester row even with zero activity, so /account
        // always has something to render.
        if (candidates.All(row => row.UserId != requesterId))
        {
            candidates.Add(new RawRow(requesterId, 0, 0));
            candidates = candidates
                .OrderByDescending(row => row.Value)
                .ThenBy(row => row.LastActivity)
                .ThenBy(row => row.UserId)
                .ToList();
        }

        var rows = new List<LeaderboardRow>(candidates.Count);
        for (var i = 0; i < candidates.Count; i++)
        {
            var raw2 = candidates[i];
            var anonymous = prefs.TryGetValue(raw2.UserId, out var vis)
                            && vis == "anonymous";
            rows.Add(new LeaderboardRow(
                Rank: i + 1,
                DisplayUserId: anonymous ? string.Empty : raw2.UserId.ToString(),
                DisplayName: anonymous ? "Anonymous" : _users.DisplayNameOf(raw2.UserId),
                Value: raw2.Value,
                IsRequester: raw2.UserId == requesterId,
                IsAnonymous: anonymous));
        }

        return rows;
    }

    private Dictionary<Guid, string> LoadPrefs()
    {
        var prefs = new Dictionary<Guid, string>();
        using var connection = _db.Open();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT user_id, visibility FROM leaderboard_prefs;";
        using var reader = command.ExecuteReader();
        while (reader.Read())
        {
            prefs[Guid.Parse(reader.GetString(0))] = reader.GetString(1);
        }

        return prefs;
    }

    private List<RawRow> Collect(LeaderboardMetric metric, LeaderboardPeriod period)
    {
        return period == LeaderboardPeriod.AllTime
            ? CollectAllTime(metric)
            : CollectBounded(metric, period);
    }

    private List<RawRow> CollectAllTime(LeaderboardMetric metric)
    {
        if (metric == LeaderboardMetric.WatchTime)
        {
            // Cumulative stats — the one place their totals are correct.
            var rows = new List<RawRow>();
            using var connection = _db.Open();
            using var command = connection.CreateCommand();
            command.CommandText = """
                SELECT user_id, SUM(total_ticks), MAX(last_played)
                FROM playback_stats
                GROUP BY user_id;
                """;
            using var reader = command.ExecuteReader();
            while (reader.Read())
            {
                rows.Add(new RawRow(
                    Guid.Parse(reader.GetString(0)),
                    reader.GetInt64(1),
                    reader.GetInt64(2)));
            }

            return rows;
        }

        return AggregateKinds(
            allTime: true,
            metric,
            fromUnix: 0,
            toUnix: long.MaxValue);
    }

    private List<RawRow> CollectBounded(LeaderboardMetric metric, LeaderboardPeriod period)
    {
        var (from, to) = Bounds(period);
        if (metric == LeaderboardMetric.WatchTime)
        {
            // Sessions CLOSED inside the window (the issue's sketch): a
            // session is bucketed whole by its end time.
            var rows = new List<RawRow>();
            using var connection = _db.Open();
            using var command = connection.CreateCommand();
            command.CommandText = """
                SELECT user_id, SUM(counted_ticks), MAX(ended_at)
                FROM playback_sessions
                WHERE ended_at >= $from AND ended_at < $to
                GROUP BY user_id;
                """;
            command.Parameters.AddWithValue("$from", from);
            command.Parameters.AddWithValue("$to", to);
            using var reader = command.ExecuteReader();
            while (reader.Read())
            {
                rows.Add(new RawRow(
                    Guid.Parse(reader.GetString(0)),
                    reader.GetInt64(1),
                    reader.GetInt64(2)));
            }

            return rows;
        }

        return AggregateKinds(
            allTime: false,
            metric,
            fromUnix: from,
            toUnix: to);
    }

    private List<RawRow> AggregateKinds(
        bool allTime,
        LeaderboardMetric metric,
        long fromUnix,
        long toUnix)
    {
        var wanted = metric switch
        {
            LeaderboardMetric.MovieCount => AchievementItemKind.Movie,
            LeaderboardMetric.EpisodeCount => AchievementItemKind.Episode,
            _ => AchievementItemKind.Episode, // SeriesCount filters series below
        };

        // (user, item, last) — distinct items per user, kind-filtered.
        var rows = new List<RawRow>();
        var perUser = new Dictionary<Guid, (HashSet<Guid> Items, long Last)>();
        using (var connection = _db.Open())
        using (var command = connection.CreateCommand())
        {
            command.CommandText = allTime
                ? """
                  SELECT user_id, item_id, MAX(last_played)
                  FROM playback_stats
                  GROUP BY user_id, item_id;
                  """
                : """
                  SELECT user_id, item_id, MAX(ended_at)
                  FROM playback_sessions
                  WHERE ended_at >= $from AND ended_at < $to
                  GROUP BY user_id, item_id;
                  """;
            if (!allTime)
            {
                command.Parameters.AddWithValue("$from", fromUnix);
                command.Parameters.AddWithValue("$to", toUnix);
            }

            using var reader = command.ExecuteReader();
            while (reader.Read())
            {
                var user = Guid.Parse(reader.GetString(0));
                var item = Guid.Parse(reader.GetString(1));
                var last = reader.GetInt64(2);
                if (!perUser.TryGetValue(user, out var entry))
                {
                    entry = (new HashSet<Guid>(), last);
                }
                else
                {
                    entry = (entry.Items, Math.Max(entry.Last, last));
                }

                entry.Items.Add(item);
                perUser[user] = entry; // tuples are values — write back
            }
        }

        foreach (var (userId, entry) in perUser)
        {
            long value;
            if (metric == LeaderboardMetric.SeriesCount)
            {
                var seriesIds = new HashSet<Guid>();
                foreach (var item in entry.Items)
                {
                    if (_items.KindOf(item) == AchievementItemKind.Episode
                        && _items.SeriesIdOf(item) is { } series)
                    {
                        seriesIds.Add(series);
                    }
                }

                value = seriesIds.Count;
            }
            else
            {
                value = entry.Items.Count(item => _items.KindOf(item) == wanted);
            }

            if (value > 0)
            {
                rows.Add(new RawRow(userId, value, entry.Last));
            }
        }

        return rows;
    }

    private (long From, long To) Bounds(LeaderboardPeriod period)
    {
        var local = TimeZoneInfo.ConvertTime(_time.GetUtcNow(), _time.LocalTimeZone);
        DateTimeOffset start;
        DateTimeOffset end;
        switch (period)
        {
            case LeaderboardPeriod.Today:
                start = new DateTimeOffset(local.Date, local.Offset);
                end = start.AddDays(1);
                break;
            case LeaderboardPeriod.Week:
                // Monday-start (issue #51): ISO day 1 = Monday.
                var daysFromMonday = ((int)local.DayOfWeek + 6) % 7;
                start = new DateTimeOffset(local.Date.AddDays(-daysFromMonday), local.Offset);
                end = start.AddDays(7);
                break;
            case LeaderboardPeriod.Month:
                start = new DateTimeOffset(new DateTime(local.Year, local.Month, 1), local.Offset);
                end = start.AddMonths(1);
                break;
            case LeaderboardPeriod.Year:
                start = new DateTimeOffset(new DateTime(local.Year, 1, 1), local.Offset);
                end = start.AddYears(1);
                break;
            default:
                return (0, long.MaxValue);
        }

        return (start.ToUnixTimeSeconds(), end.ToUnixTimeSeconds());
    }
}
