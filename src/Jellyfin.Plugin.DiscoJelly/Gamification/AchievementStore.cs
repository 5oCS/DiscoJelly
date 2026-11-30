using Jellyfin.Plugin.DiscoJelly.Data;
using Microsoft.Data.Sqlite;

namespace Jellyfin.Plugin.DiscoJelly.Gamification;

/// <summary>
/// Per-item stats row for metric computation (issue #50).
/// </summary>
/// <param name="ItemId">Watched item.</param>
/// <param name="TotalTicks">Lifetime ticks on this item.</param>
/// <param name="PlayCount">Finished sessions on this item.</param>
public sealed record ItemStatRow(Guid ItemId, long TotalTicks, long PlayCount);

/// <summary>
/// Session row for night/binge metrics (issue #50).
/// </summary>
/// <param name="StartedAtUnix">Session start (unix seconds).</param>
/// <param name="ItemId">Item watched in the session.</param>
public sealed record SessionRow(long StartedAtUnix, Guid ItemId);

/// <summary>
/// Persistence for achievements: the definition table (seeded idempotently),
/// the unlock ledger (PK (user_id, achievement_id) — the no-double-announce
/// guarantee), and the metric queries evaluation runs against.
/// </summary>
public sealed class AchievementStore
{
    private readonly DiscoJellyDatabase _db;
    private bool _seeded;

    /// <summary>Initializes a new instance of the <see cref="AchievementStore"/> class.</summary>
    /// <param name="db">Database (already migrated).</param>
    public AchievementStore(DiscoJellyDatabase db) => _db = db;

    /// <summary>Idempotently inserts the seed definitions (INSERT OR IGNORE).</summary>
    public void EnsureSeeded(IReadOnlyList<AchievementDefinition> seeds)
    {
        if (_seeded)
        {
            return;
        }

        using var connection = _db.Open();
        using var transaction = connection.BeginTransaction();
        foreach (var def in seeds)
        {
            using var command = connection.CreateCommand();
            command.Transaction = transaction;
            command.CommandText = """
                INSERT OR IGNORE INTO achievements (id, name, description, metric, threshold)
                VALUES ($id, $name, $desc, $metric, $threshold);
                """;
            command.Parameters.AddWithValue("$id", def.Id);
            command.Parameters.AddWithValue("$name", def.Name);
            command.Parameters.AddWithValue("$desc", def.Description);
            command.Parameters.AddWithValue("$metric", def.Metric.ToString());
            command.Parameters.AddWithValue("$threshold", def.Threshold);
            command.ExecuteNonQuery();
        }

        transaction.Commit();
        _seeded = true;
    }

    /// <summary>All definitions stored in the <c>achievements</c> table.</summary>
    public IReadOnlyList<AchievementDefinition> GetStoredDefinitions()
    {
        var defs = new List<AchievementDefinition>();
        using var connection = _db.Open();
        using var command = connection.CreateCommand();
        command.CommandText =
            "SELECT id, name, description, metric, threshold FROM achievements ORDER BY id;";
        using var reader = command.ExecuteReader();
        while (reader.Read())
        {
            if (Enum.TryParse<AchievementMetric>(reader.GetString(3), out var metric))
            {
                defs.Add(new AchievementDefinition(
                    reader.GetString(0),
                    reader.GetString(1),
                    reader.GetString(2),
                    metric,
                    reader.GetInt64(4)));
            }
        }

        return defs;
    }

    /// <summary>
    /// INSERT OR IGNORE into the unlock ledger.
    /// </summary>
    /// <returns>true when this call inserted the row (first unlock).</returns>
    public bool TryInsertUnlock(Guid userId, string achievementId, long nowUnix)
    {
        using var connection = _db.Open();
        using var command = connection.CreateCommand();
        command.CommandText = """
            INSERT OR IGNORE INTO achievement_unlocks (user_id, achievement_id, unlocked_at)
            VALUES ($u, $a, $t);
            """;
        command.Parameters.AddWithValue("$u", userId.ToString());
        command.Parameters.AddWithValue("$a", achievementId);
        command.Parameters.AddWithValue("$t", nowUnix);
        return command.ExecuteNonQuery() > 0;
    }

    /// <summary>Already-unlocked achievement ids for a user.</summary>
    public IReadOnlySet<string> GetUnlocks(Guid userId)
    {
        var ids = new HashSet<string>(StringComparer.Ordinal);
        using var connection = _db.Open();
        using var command = connection.CreateCommand();
        command.CommandText =
            "SELECT achievement_id FROM achievement_unlocks WHERE user_id = $u;";
        command.Parameters.AddWithValue("$u", userId.ToString());
        using var reader = command.ExecuteReader();
        while (reader.Read())
        {
            ids.Add(reader.GetString(0));
        }

        return ids;
    }

    /// <summary>Unlocked ids with their unlock time (unix seconds) —
    /// /achievements shows the date (M5.6/#52).</summary>
    public IReadOnlyList<(string AchievementId, long UnlockedAtUnix)> GetUnlocksWithDates(
        Guid userId)
    {
        var rows = new List<(string, long)>();
        using var connection = _db.Open();
        using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT achievement_id, unlocked_at
            FROM achievement_unlocks
            WHERE user_id = $u
            ORDER BY unlocked_at;
            """;
        command.Parameters.AddWithValue("$u", userId.ToString());
        using var reader = command.ExecuteReader();
        while (reader.Read())
        {
            rows.Add((reader.GetString(0), reader.GetInt64(1)));
        }

        return rows;
    }

    /// <summary>Lifetime watch ticks for a user (WatchTicks metric).</summary>
    public long GetWatchTicks(Guid userId)
    {
        using var connection = _db.Open();
        using var command = connection.CreateCommand();
        command.CommandText =
            "SELECT COALESCE(SUM(total_ticks), 0) FROM playback_stats WHERE user_id = $u;";
        command.Parameters.AddWithValue("$u", userId.ToString());
        return Convert.ToInt64(
            command.ExecuteScalar(),
            System.Globalization.CultureInfo.InvariantCulture);
    }

    /// <summary>Per-item stats rows (kind-dependent metrics resolve kinds).</summary>
    public IReadOnlyList<ItemStatRow> GetItemStats(Guid userId)
    {
        var rows = new List<ItemStatRow>();
        using var connection = _db.Open();
        using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT item_id, total_ticks, play_count
            FROM playback_stats
            WHERE user_id = $u;
            """;
        command.Parameters.AddWithValue("$u", userId.ToString());
        using var reader = command.ExecuteReader();
        while (reader.Read())
        {
            rows.Add(new ItemStatRow(
                Guid.Parse(reader.GetString(0)),
                reader.GetInt64(1),
                reader.GetInt64(2)));
        }

        return rows;
    }

    /// <summary>Session rows (night/binge metrics).</summary>
    public IReadOnlyList<SessionRow> GetSessions(Guid userId)
    {
        var rows = new List<SessionRow>();
        using var connection = _db.Open();
        using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT started_at, item_id
            FROM playback_sessions
            WHERE user_id = $u;
            """;
        command.Parameters.AddWithValue("$u", userId.ToString());
        using var reader = command.ExecuteReader();
        while (reader.Read())
        {
            rows.Add(new SessionRow(reader.GetInt64(0), Guid.Parse(reader.GetString(1))));
        }

        return rows;
    }
}
