using Jellyfin.Plugin.DiscoJelly.Data;
using Microsoft.Data.Sqlite;

namespace Jellyfin.Plugin.DiscoJelly.Gamification;

/// <summary>
/// One open playback row (for orphan recovery — issue #49).
/// </summary>
/// <param name="SessionKey">Jellyfin session id (<c>jellyfin_session_id</c>).</param>
/// <param name="UserId">Owning Jellyfin user.</param>
/// <param name="StartedAtUnix">Row start (unix seconds).</param>
/// <param name="PositionTicks">Last credited counted ticks.</param>
public sealed record OpenPlaybackSession(
    string SessionKey,
    Guid UserId,
    long StartedAtUnix,
    long PositionTicks);

/// <summary>
/// Result of closing a session: null when the session was already closed
/// (stop is idempotent), otherwise the user's post-write lifetime totals —
/// aggregated across per-item <c>playback_stats</c> rows, which is what the
/// achievement hook (#50) and leaderboard (#51) consume.
/// </summary>
/// <param name="UserId">Owning user.</param>
/// <param name="TotalTicks">User's lifetime total ticks (all items).</param>
/// <param name="TotalSessions">User's finished session count (sum of play_count).</param>
public sealed record CloseResult(Guid UserId, long TotalTicks, long TotalSessions);

/// <summary>
/// Persistence for the event → session → stats pipeline (#49). Schema comes
/// from <c>0001_init.sql</c> (#47): per-session rows plus per-(user,item)
/// lifetime stats; user-level views are aggregates over those rows. All
/// methods are synchronous by design — the service's single-writer channel
/// serializes them (WAL has exactly one writer).
/// </summary>
public sealed class PlaybackSessionStore
{
    private readonly DiscoJellyDatabase _db;

    /// <summary>Initializes a new instance of the <see cref="PlaybackSessionStore"/> class.</summary>
    /// <param name="db">Database (already migrated).</param>
    public PlaybackSessionStore(DiscoJellyDatabase db) => _db = db;

    /// <summary>
    /// Opens a session row. If the same Jellyfin session already has an open
    /// row (track switch without a stop event), that row is closed first —
    /// its ticks were already credited incrementally, so only its play_count
    /// increments (delta 0).
    /// </summary>
    /// <returns>The pre-switch close, if one happened (hook fuel).</returns>
    public (CloseResult? Closed, bool Opened) Open(
        string sessionKey,
        Guid userId,
        Guid itemId,
        long startedAtUnix)
    {
        var currentPosition = ReadPosition(sessionKey);
        var closed = currentPosition is null
            ? null
            : Close(sessionKey, startedAtUnix, currentPosition.Value, deltaTicks: 0);

        using var connection = _db.Open();
        using var command = connection.CreateCommand();
        command.CommandText = """
            INSERT INTO playback_sessions
                (user_id, jellyfin_session_id, item_id, started_at, ended_at, counted_ticks)
            VALUES ($u, $s, $i, $t, NULL, 0);
            """;
        command.Parameters.AddWithValue("$u", userId.ToString());
        command.Parameters.AddWithValue("$s", sessionKey);
        command.Parameters.AddWithValue("$i", itemId.ToString());
        command.Parameters.AddWithValue("$t", startedAtUnix);
        command.ExecuteNonQuery();
        return (closed, true);
    }

    /// <summary>
    /// Credits <paramref name="deltaTicks"/> (calculator output since the
    /// previous credit) into the item's lifetime stats and refreshes the
    /// session row's counted position. Runs on the writer loop only.
    /// </summary>
    public void RecordProgress(
        string sessionKey,
        long countedTicks,
        long deltaTicks,
        long nowUnix,
        Guid userId)
    {
        _ = userId; // the session row is the source of truth for user/item
        using var connection = _db.Open();
        using var transaction = connection.BeginTransaction();
        using (var update = connection.CreateCommand())
        {
            update.Transaction = transaction;
            update.CommandText = """
                UPDATE playback_sessions
                SET counted_ticks = $c
                WHERE jellyfin_session_id = $s AND ended_at IS NULL;
                """;
            update.Parameters.AddWithValue("$c", countedTicks);
            update.Parameters.AddWithValue("$s", sessionKey);
            if (update.ExecuteNonQuery() == 0)
            {
                transaction.Rollback();
                return; // late progress after close — ignore
            }
        }

        if (deltaTicks > 0)
        {
            using (var stats = connection.CreateCommand())
            {
                stats.Transaction = transaction;
                stats.CommandText = """
                    INSERT INTO playback_stats (user_id, item_id, play_count, total_ticks, last_played)
                    SELECT user_id, item_id, 0, $d, $now
                    FROM playback_sessions
                    WHERE jellyfin_session_id = $s AND ended_at IS NULL
                    ON CONFLICT(user_id, item_id) DO UPDATE SET
                        total_ticks = total_ticks + $d,
                        last_played = MAX(last_played, $now);
                    """;
                stats.Parameters.AddWithValue("$d", deltaTicks);
                stats.Parameters.AddWithValue("$now", nowUnix);
                stats.Parameters.AddWithValue("$s", sessionKey);
                stats.ExecuteNonQuery();
            }
        }

        transaction.Commit();
    }

    /// <summary>
    /// Closes an open session row (idempotent — returns null when it was
    /// already closed or never existed) and increments the item's play_count.
    /// <paramref name="deltaTicks"/> is 0 for progress-credited closes
    /// (track switch, stop, recovery): those ticks already reached stats.
    /// </summary>
    /// <returns>User-level aggregates after the write, for the hook.</returns>
    public CloseResult? Close(
        string sessionKey,
        long endedAtUnix,
        long finalCountedTicks,
        long deltaTicks)
    {
        using var connection = _db.Open();
        using var transaction = connection.BeginTransaction();

        Guid userId;
        string itemId;
        using (var read = connection.CreateCommand())
        {
            read.Transaction = transaction;
            read.CommandText = """
                SELECT user_id, item_id FROM playback_sessions
                WHERE jellyfin_session_id = $s AND ended_at IS NULL;
                """;
            read.Parameters.AddWithValue("$s", sessionKey);
            using var reader = read.ExecuteReader();
            if (!reader.Read())
            {
                transaction.Rollback();
                return null; // already closed / never opened
            }

            userId = Guid.Parse(reader.GetString(0));
            itemId = reader.GetString(1);
        }

        using (var update = connection.CreateCommand())
        {
            update.Transaction = transaction;
            update.CommandText = """
                UPDATE playback_sessions
                SET ended_at = $e, counted_ticks = $c
                WHERE jellyfin_session_id = $s AND ended_at IS NULL;
                """;
            update.Parameters.AddWithValue("$e", endedAtUnix);
            update.Parameters.AddWithValue("$c", finalCountedTicks);
            update.Parameters.AddWithValue("$s", sessionKey);
            update.ExecuteNonQuery();
        }

        // The session finished: one more play for this (user, item). Ticks
        // were credited by RecordProgress, so delta here is usually 0.
        using (var stats = connection.CreateCommand())
        {
            stats.Transaction = transaction;
            stats.CommandText = """
                INSERT INTO playback_stats (user_id, item_id, play_count, total_ticks, last_played)
                VALUES ($u, $i, 1, $d, $e)
                ON CONFLICT(user_id, item_id) DO UPDATE SET
                    play_count = play_count + 1,
                    total_ticks = total_ticks + $d,
                    last_played = MAX(last_played, $e);
                """;
            stats.Parameters.AddWithValue("$u", userId.ToString());
            stats.Parameters.AddWithValue("$i", itemId);
            stats.Parameters.AddWithValue("$d", Math.Max(0, deltaTicks));
            stats.Parameters.AddWithValue("$e", endedAtUnix);
            stats.ExecuteNonQuery();
        }

        var totals = ReadUserTotals(connection, transaction, userId);
        transaction.Commit();
        return new CloseResult(userId, totals.Ticks, totals.Sessions);
    }

    /// <summary>Rows still open (crash recovery input).</summary>
    public IReadOnlyList<OpenPlaybackSession> GetOpenSessions()
    {
        var rows = new List<OpenPlaybackSession>();
        using var connection = _db.Open();
        using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT user_id, jellyfin_session_id, started_at, counted_ticks
            FROM playback_sessions
            WHERE ended_at IS NULL
            ORDER BY started_at;
            """;
        using var reader = command.ExecuteReader();
        while (reader.Read())
        {
            rows.Add(new OpenPlaybackSession(
                reader.GetString(1),
                Guid.Parse(reader.GetString(0)),
                reader.GetInt64(2),
                reader.GetInt64(3)));
        }

        return rows;
    }

    /// <summary>Monthly retention: deletes session rows older than the
    /// cutoff. Stats rows are lifetime and are never pruned.</summary>
    /// <returns>Deleted row count.</returns>
    public int ApplyRetention(long cutoffUnix)
    {
        using var connection = _db.Open();
        using var command = connection.CreateCommand();
        command.CommandText =
            "DELETE FROM playback_sessions WHERE started_at < $cutoff;";
        command.Parameters.AddWithValue("$cutoff", cutoffUnix);
        return command.ExecuteNonQuery();
    }

    /// <summary>
    /// Most recently watched items for the continue-watching row of
    /// <c>/account</c> (M5.6/#52): (item, last_played) newest first.
    /// </summary>
    public IReadOnlyList<(Guid ItemId, long LastPlayed)> GetRecentItems(
        Guid userId,
        int limit)
    {
        var rows = new List<(Guid, long)>();
        using var connection = _db.Open();
        using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT item_id, last_played
            FROM playback_stats
            WHERE user_id = $u
            ORDER BY last_played DESC
            LIMIT $n;
            """;
        command.Parameters.AddWithValue("$u", userId.ToString());
        command.Parameters.AddWithValue("$n", limit);
        using var reader = command.ExecuteReader();
        while (reader.Read())
        {
            rows.Add((Guid.Parse(reader.GetString(0)), reader.GetInt64(1)));
        }

        return rows;
    }

    /// <summary>User-level lifetime totals (aggregated per-item stats).</summary>
    public (long Ticks, long Sessions)? GetStats(Guid userId)
    {
        using var connection = _db.Open();
        var totals = ReadUserTotals(connection, null, userId);
        // Distinguish "no stats rows" from real zeros: an all-zero aggregate
        // with no rows means the user has never been tracked.
        using var probe = connection.CreateCommand();
        probe.CommandText =
            "SELECT COUNT(*) FROM playback_stats WHERE user_id = $u;";
        probe.Parameters.AddWithValue("$u", userId.ToString());
        return Convert.ToInt64(probe.ExecuteScalar(),
            System.Globalization.CultureInfo.InvariantCulture) == 0
            ? null
            : totals;
    }

    private static (long Ticks, long Sessions) ReadUserTotals(
        SqliteConnection connection,
        SqliteTransaction? transaction,
        Guid userId)
    {
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            SELECT COALESCE(SUM(total_ticks), 0), COALESCE(SUM(play_count), 0)
            FROM playback_stats
            WHERE user_id = $u;
            """;
        command.Parameters.AddWithValue("$u", userId.ToString());
        using var reader = command.ExecuteReader();
        reader.Read();
        return (reader.GetInt64(0), reader.GetInt64(1));
    }

    private long? ReadPosition(string sessionKey)
    {
        using var connection = _db.Open();
        using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT counted_ticks FROM playback_sessions
            WHERE jellyfin_session_id = $s AND ended_at IS NULL;
            """;
        command.Parameters.AddWithValue("$s", sessionKey);
        var result = command.ExecuteScalar();
        return result is null or DBNull ? null : (long)result;
    }
}
