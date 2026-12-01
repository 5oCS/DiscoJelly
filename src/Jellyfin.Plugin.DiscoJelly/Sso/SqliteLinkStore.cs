using System.Text.Json;
using Jellyfin.Plugin.DiscoJelly.Data;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.DiscoJelly.Sso;

/// <summary>
/// SQLite-backed account links (M6.1, issue #54). Replaces the JSON file
/// store whose own docs called it a "temporary home until M6" (issue #26).
/// The <c>account_links</c> table (migration 0002) enforces uniqueness in
/// both directions: <c>jellyfin_user_id</c> is the primary key and
/// <c>discord_id</c> carries a UNIQUE constraint.
/// </summary>
public sealed class SqliteLinkStore : ILinkStore
{
    private readonly DiscoJellyDatabase _db;
    private readonly Func<string> _dataFolderPath;
    private readonly ILogger<SqliteLinkStore> _logger;
    private readonly SemaphoreSlim _importGate = new(1, 1);
    private bool _importChecked;

    /// <summary>Initializes a new instance of the <see cref="SqliteLinkStore"/> class.</summary>
    public SqliteLinkStore(
        DiscoJellyDatabase db,
        Func<string> dataFolderPath,
        ILogger<SqliteLinkStore> logger)
    {
        ArgumentNullException.ThrowIfNull(db);
        ArgumentNullException.ThrowIfNull(dataFolderPath);
        ArgumentNullException.ThrowIfNull(logger);
        _db = db;
        _dataFolderPath = dataFolderPath;
        _logger = logger;
    }

    /// <inheritdoc />
    public async Task<LinkEntry> LinkAsync(
        Guid jellyfinUserId,
        string discordId,
        string discordUsername,
        string? originalProviderId,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrEmpty(discordId);
        await EnsureImportedAsync(cancellationToken).ConfigureAwait(false);
        return await LinkCoreAsync(
            jellyfinUserId, discordId, discordUsername, originalProviderId,
            cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Insert path without the import gate: the legacy-import loop lives
    /// inside <see cref="EnsureImportedAsync"/> and would otherwise re-enter
    /// the non-reentrant gate and deadlock.
    /// </summary>
    private async Task<LinkEntry> LinkCoreAsync(
        Guid jellyfinUserId,
        string discordId,
        string discordUsername,
        string? originalProviderId,
        CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrEmpty(discordId);

        var now = DateTimeOffset.UtcNow;
        try
        {
            await using var connection = _db.Open();
            await using var command = connection.CreateCommand();
            command.CommandText =
                """
                INSERT INTO account_links
                    (jellyfin_user_id, discord_id, discord_username,
                     original_provider_id, linked_at)
                VALUES ($jid, $did, $dname, $prov, $at)
                ON CONFLICT(jellyfin_user_id) DO UPDATE SET
                    discord_id = excluded.discord_id,
                    discord_username = excluded.discord_username,
                    original_provider_id = excluded.original_provider_id,
                    linked_at = excluded.linked_at;
                """;
            command.Parameters.AddWithValue("$jid", jellyfinUserId.ToString());
            command.Parameters.AddWithValue("$did", discordId);
            command.Parameters.AddWithValue("$dname", discordUsername ?? string.Empty);
            command.Parameters.AddWithValue("$prov", (object?)originalProviderId ?? DBNull.Value);
            command.Parameters.AddWithValue("$at", now.ToString("O"));
            await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (SqliteException ex) when (ex.SqliteErrorCode == 19)
        {
            // SQLITE_CONSTRAINT: the discord_id UNIQUE constraint fired —
            // this Discord identity belongs to a different Jellyfin user.
            throw new InvalidOperationException(
                "That Discord account is already linked to a different Jellyfin user.",
                ex);
        }

        return new LinkEntry
        {
            JellyfinUserId = jellyfinUserId,
            DiscordId = discordId,
            DiscordUsername = discordUsername ?? string.Empty,
            OriginalProviderId = originalProviderId,
            LinkedAt = now,
        };
    }

    /// <inheritdoc />
    public async Task<LinkEntry?> FindByJellyfinUserAsync(
        Guid jellyfinUserId,
        CancellationToken cancellationToken = default)
    {
        await EnsureImportedAsync(cancellationToken).ConfigureAwait(false);
        await using var connection = _db.Open();
        await using var command = connection.CreateCommand();
        command.CommandText =
            """
            SELECT jellyfin_user_id, discord_id, discord_username,
                   original_provider_id, linked_at
            FROM account_links WHERE jellyfin_user_id = $jid;
            """;
        command.Parameters.AddWithValue("$jid", jellyfinUserId.ToString());
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        return await reader.ReadAsync(cancellationToken).ConfigureAwait(false)
            ? ReadEntry(reader)
            : null;
    }

    /// <inheritdoc />
    public async Task<LinkEntry?> FindByDiscordUserAsync(
        string discordId,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrEmpty(discordId);
        await EnsureImportedAsync(cancellationToken).ConfigureAwait(false);
        await using var connection = _db.Open();
        await using var command = connection.CreateCommand();
        command.CommandText =
            """
            SELECT jellyfin_user_id, discord_id, discord_username,
                   original_provider_id, linked_at
            FROM account_links WHERE discord_id = $did;
            """;
        command.Parameters.AddWithValue("$did", discordId);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        return await reader.ReadAsync(cancellationToken).ConfigureAwait(false)
            ? ReadEntry(reader)
            : null;
    }

    /// <inheritdoc />
    public async Task UnlinkAsync(Guid jellyfinUserId, CancellationToken cancellationToken = default)
    {
        await EnsureImportedAsync(cancellationToken).ConfigureAwait(false);
        await using var connection = _db.Open();
        await using var command = connection.CreateCommand();
        command.CommandText = "DELETE FROM account_links WHERE jellyfin_user_id = $jid;";
        command.Parameters.AddWithValue("$jid", jellyfinUserId.ToString());
        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<LinkEntry>> GetAllAsync(CancellationToken cancellationToken = default)
    {
        await EnsureImportedAsync(cancellationToken).ConfigureAwait(false);
        var entries = new List<LinkEntry>();
        await using var connection = _db.Open();
        await using var command = connection.CreateCommand();
        command.CommandText =
            """
            SELECT jellyfin_user_id, discord_id, discord_username,
                   original_provider_id, linked_at
            FROM account_links ORDER BY linked_at;
            """;
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            entries.Add(ReadEntry(reader));
        }

        return entries;
    }

    /// <summary>
    /// One-time import of the legacy <c>sso-links.json</c> file (M2, issue
    /// #26) into the <c>account_links</c> table. Runs only while the table
    /// is empty; on success the file is renamed to a backup so an emptied
    /// table (everyone unlinked) can never resurrect stale rows.
    /// </summary>
    private async Task EnsureImportedAsync(CancellationToken ct)
    {
        if (_importChecked)
        {
            return;
        }

        await _importGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (_importChecked)
            {
                return;
            }

            var count = await CountAsync(ct).ConfigureAwait(false);
            if (count > 0)
            {
                _importChecked = true;
                return;
            }

            var path = Path.Combine(_dataFolderPath(), "sso-links.json");
            if (!File.Exists(path))
            {
                _importChecked = true;
                return;
            }

            List<LinkEntry>? entries;
            try
            {
                var json = await File.ReadAllTextAsync(path, ct).ConfigureAwait(false);
                entries = JsonSerializer.Deserialize<List<LinkEntry>>(
                    json, new JsonSerializerOptions { PropertyNameCaseInsensitive = true });
            }
            catch (Exception ex) when (ex is JsonException or IOException)
            {
                _logger.LogWarning(
                    ex,
                    "Legacy sso-links.json exists but could not be read; leaving it untouched.");
                _importChecked = true;
                return;
            }

            if (entries is { Count: > 0 })
            {
                var imported = 0;
                foreach (var entry in entries)
                {
                    try
                    {
                        await LinkCoreAsync(
                            entry.JellyfinUserId,
                            entry.DiscordId,
                            entry.DiscordUsername,
                            entry.OriginalProviderId,
                            ct).ConfigureAwait(false);
                        imported++;
                    }
                    catch (InvalidOperationException ex)
                    {
                        // Duplicate discord_id inside the legacy file: keep the
                        // first row, report the skip — never fail the import.
                        _logger.LogWarning(
                            ex,
                            "Skipped legacy link for {JellyfinUserId}: {Reason}",
                            entry.JellyfinUserId,
                            ex.Message);
                    }
                }

                _logger.LogInformation(
                    "Imported {Count} account link(s) from legacy sso-links.json.",
                    imported);
            }

            try
            {
                File.Move(path, path + ".imported", overwrite: false);
            }
            catch (IOException ex)
            {
                // Loud: without the rename an emptied table would re-import.
                _logger.LogWarning(
                    ex,
                    "Imported legacy links but could not rename {Path}; " +
                    "rename it manually to prevent a future re-import.",
                    path);
            }

            _importChecked = true;
        }
        finally
        {
            _importGate.Release();
        }
    }

    private async Task<long> CountAsync(CancellationToken ct)
    {
        await using var connection = _db.Open();
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT COUNT(*) FROM account_links;";
        var result = await command.ExecuteScalarAsync(ct).ConfigureAwait(false);
        return Convert.ToInt64(result, System.Globalization.CultureInfo.InvariantCulture);
    }

    private static LinkEntry ReadEntry(SqliteDataReader reader) => new()
    {
        JellyfinUserId = Guid.Parse(reader.GetString(0)),
        DiscordId = reader.GetString(1),
        DiscordUsername = reader.GetString(2),
        OriginalProviderId = reader.IsDBNull(3) ? null : reader.GetString(3),
        LinkedAt = DateTimeOffset.Parse(reader.GetString(4), null, System.Globalization.DateTimeStyles.RoundtripKind),
    };
}
