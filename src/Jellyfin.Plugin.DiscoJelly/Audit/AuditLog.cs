using System.Text.Json;
using System.Text.Json.Nodes;
using Jellyfin.Plugin.DiscoJelly.Configuration;
using Jellyfin.Plugin.DiscoJelly.Data;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.DiscoJelly.Audit;

/// <summary>One append-only audit row (issue #59).</summary>
/// <param name="Id">Monotonic row id.</param>
/// <param name="At">When the action happened (UTC, ISO-8601).</param>
/// <param name="Actor">Who did it: <c>discord:&lt;id&gt;</c>, <c>user:&lt;guid&gt;</c> or <c>system</c>.</param>
/// <param name="Action">Action name (see the M6 action list in issue #59).</param>
/// <param name="Target">Who/what it hit (id or description); null when n/a.</param>
/// <param name="Details">Scrubbed details JSON — never contains secrets.</param>
public sealed record AuditRow(
    long Id,
    DateTimeOffset At,
    string Actor,
    string Action,
    string? Target,
    string Details);

/// <summary>
/// Append-only audit log (issue #59). Every sensitive M6 operation records
/// here; <see cref="AuditScrubber"/> runs BEFORE insert so secret-shaped
/// values provably cannot reach the table. Retention is enforced by
/// <see cref="PurgeExpiredAsync"/> using <c>AuditRetentionDays</c>
/// (default 365), invoked at plugin start.
/// </summary>
public sealed class AuditLog
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = false
    };

    private readonly DiscoJellyDatabase _database;
    private readonly IPluginConfigProvider _config;
    private readonly TimeProvider _clock;
    private readonly ILogger<AuditLog> _logger;

    /// <summary>
    /// Initializes a new instance of the <see cref="AuditLog"/> class.
    /// </summary>
    /// <param name="database">Shared plugin database.</param>
    /// <param name="config">Plugin config (retention).</param>
    /// <param name="clock">Clock (injectable for tests).</param>
    /// <param name="logger">Logger.</param>
    public AuditLog(
        DiscoJellyDatabase database,
        IPluginConfigProvider config,
        TimeProvider? clock,
        ILogger<AuditLog> logger)
    {
        ArgumentNullException.ThrowIfNull(database);
        ArgumentNullException.ThrowIfNull(config);
        ArgumentNullException.ThrowIfNull(logger);
        _database = database;
        _config = config;
        _clock = clock ?? TimeProvider.System;
        _logger = logger;
    }

    /// <summary>
    /// Records one action. <paramref name="details"/> is scrubbed by
    /// <see cref="AuditScrubber"/> before insert — never pass a secret
    /// expecting it to survive; it won't.
    /// </summary>
    public async Task RecordAsync(
        string action,
        string actor,
        string? target = null,
        object? details = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrEmpty(action);
        ArgumentException.ThrowIfNullOrEmpty(actor);
        cancellationToken.ThrowIfCancellationRequested();

        var scrubbed = AuditScrubber.Scrub(details);
        var detailsJson = scrubbed is null
            ? "{}"
            : scrubbed.ToJsonString(JsonOptions);

        using var connection = _database.Open();
        using var command = connection.CreateCommand();
        command.CommandText =
            """
            INSERT INTO audit_log (at, actor, action, target, details)
            VALUES ($at, $actor, $action, $target, $details);
            """;
        command.Parameters.AddWithValue("$at", _clock.GetUtcNow().ToString("O"));
        command.Parameters.AddWithValue("$actor", actor);
        command.Parameters.AddWithValue("$action", action);
        command.Parameters.AddWithValue("$target", (object?)target ?? DBNull.Value);
        command.Parameters.AddWithValue("$details", detailsJson);
        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);

        _logger.LogDebug(
            "Audit: {Action} by {Actor} -> {Target}", action, actor, target);
    }

    /// <summary>Returns the most recent <paramref name="count"/> rows, newest first.</summary>
    public async Task<IReadOnlyList<AuditRow>> RecentAsync(
        int count, CancellationToken cancellationToken = default)
    {
        if (count < 1)
        {
            return Array.Empty<AuditRow>();
        }

        using var connection = _database.Open();
        using var command = connection.CreateCommand();
        command.CommandText =
            """
            SELECT id, at, actor, action, target, details
            FROM audit_log
            ORDER BY id DESC
            LIMIT $limit;
            """;
        command.Parameters.AddWithValue("$limit", count);

        var rows = new List<AuditRow>(count);
        using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            rows.Add(ReadRow(reader));
        }

        return rows;
    }

    /// <summary>Counts rows (tests / health detail).</summary>
    public async Task<long> CountAsync(CancellationToken cancellationToken = default)
    {
        using var connection = _database.Open();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT COUNT(*) FROM audit_log;";
        var result = await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false);
        return Convert.ToInt64(result, System.Globalization.CultureInfo.InvariantCulture);
    }

    /// <summary>
    /// Deletes rows strictly older than <paramref name="cutoff"/>; returns
    /// how many went. Used by retention tests with a fake clock.
    /// </summary>
    public async Task<int> PurgeOlderThanAsync(
        DateTimeOffset cutoff, CancellationToken cancellationToken = default)
    {
        using var connection = _database.Open();
        using var command = connection.CreateCommand();
        command.CommandText = "DELETE FROM audit_log WHERE at < $cutoff;";
        command.Parameters.AddWithValue("$cutoff", cutoff.ToString("O"));
        return await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Retention sweep: drops rows older than <c>AuditRetentionDays</c>
    /// (bounded 1–3650). Called at plugin start; failures are logged, never
    /// fatal — a stale audit row is better than a boot failure.
    /// </summary>
    public async Task<int> PurgeExpiredAsync(CancellationToken cancellationToken = default)
    {
        var days = Math.Clamp(_config.Current.AuditRetentionDays, 1, 3650);
        var cutoff = _clock.GetUtcNow() - TimeSpan.FromDays(days);
        try
        {
            var purged = await PurgeOlderThanAsync(cutoff, cancellationToken).ConfigureAwait(false);
            if (purged > 0)
            {
                _logger.LogInformation(
                    "Audit retention: purged {Count} row(s) older than {Days}d", purged, days);
            }

            return purged;
        }
        catch (Exception ex) when (ex is SqliteException or IOException)
        {
            _logger.LogWarning(ex, "Audit retention purge failed (non-fatal)");
            return 0;
        }
    }

    /// <summary>Serializes details for tests/inspection with stable options.</summary>
    public static string SerializeDetails(object? details)
        => AuditScrubber.Scrub(details)?.ToJsonString(JsonOptions) ?? "{}";

    private static AuditRow ReadRow(SqliteDataReader reader) => new(
        reader.GetInt64(0),
        DateTimeOffset.Parse(reader.GetString(1), null, System.Globalization.DateTimeStyles.RoundtripKind),
        reader.GetString(2),
        reader.GetString(3),
        reader.IsDBNull(4) ? null : reader.GetString(4),
        reader.GetString(5));
}
