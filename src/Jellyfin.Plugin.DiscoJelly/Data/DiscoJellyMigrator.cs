using System.Data.Common;
using System.Reflection;
using Microsoft.Data.Sqlite;

namespace Jellyfin.Plugin.DiscoJelly.Data;

/// <summary>
/// Versioned, idempotent migration runner over <c>discojelly.db</c>.
///
/// Contract (issue #47):
///   * ordered migration list (embedded SQL, one file per version);
///   * each pending migration applies inside its own transaction;
///   * re-running is a no-op (schema_version is the source of truth);
///   * a database whose schema_version is AHEAD of the known list fails
///     loud — that is a downgrade/corruption, never a silent skip.
/// v2 is reserved for M6 (accounts/SSO) and slots in without touching v1.
/// </summary>
public sealed class DiscoJellyMigrator
{
    /// <summary>Gets the production migration list: v1 only until M6 adds v2.</summary>
    public static IReadOnlyList<Migration> ProductionMigrations { get; } =
        LoadEmbeddedMigrations();

    private readonly DiscoJellyDatabase _database;
    private readonly IReadOnlyList<Migration> _migrations;

    public DiscoJellyMigrator(DiscoJellyDatabase database)
        : this(database, ProductionMigrations)
    {
    }

    /// <summary>Test seam: explicit migration list (lets tests prove v1→v2).</summary>
    public DiscoJellyMigrator(DiscoJellyDatabase database, IReadOnlyList<Migration> migrations)
    {
        _database = database;
        _migrations = migrations.OrderBy(m => m.Version).ToList();
        if (_migrations.Count == 0)
        {
            throw new ArgumentException("migration list must not be empty", nameof(migrations));
        }

        for (var i = 0; i < _migrations.Count; i++)
        {
            if (_migrations[i].Version != i + 1)
            {
                throw new ArgumentException(
                    $"migration versions must be contiguous from 1 (got {_migrations[i].Version} at index {i})",
                    nameof(migrations));
            }
        }
    }

    /// <summary>
    /// Applies every pending migration. Returns the versions applied in this
    /// run (empty when already up to date).
    /// </summary>
    public IReadOnlyList<int> Migrate()
    {
        using var connection = _database.Open();
        EnsureVersionTable(connection);
        var current = ReadCurrentVersion(connection);

        if (current > _migrations.Count)
        {
            throw new InvalidOperationException(
                $"discojelly.db is at schema version {current} but this build only knows " +
                $"{_migrations.Count} migration(s); refusing to touch a newer database " +
                "(downgrade or corrupted schema_version).");
        }

        var applied = new List<int>();
        foreach (var migration in _migrations.Where(m => m.Version > current))
        {
            using var transaction = connection.BeginTransaction();
            using (var command = connection.CreateCommand())
            {
                command.Transaction = transaction;
                command.CommandText = migration.Sql;
                command.ExecuteNonQuery();
            }

            using (var insert = connection.CreateCommand())
            {
                insert.Transaction = transaction;
                insert.CommandText =
                    "INSERT INTO schema_version (version, applied_at) VALUES ($v, $t);";
                insert.Parameters.AddWithValue("$v", migration.Version);
                insert.Parameters.AddWithValue("$t", DateTimeOffset.UtcNow.ToUnixTimeSeconds());
                insert.ExecuteNonQuery();
            }

            transaction.Commit();
            applied.Add(migration.Version);
        }

        return applied;
    }

    private static void EnsureVersionTable(SqliteConnection connection)
    {
        using var command = connection.CreateCommand();
        command.CommandText =
            """
            CREATE TABLE IF NOT EXISTS schema_version (
                version    INTEGER PRIMARY KEY,
                applied_at INTEGER NOT NULL
            );
            """;
        command.ExecuteNonQuery();
    }

    private static int ReadCurrentVersion(SqliteConnection connection)
    {
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT COALESCE(MAX(version), 0) FROM schema_version;";
        var result = command.ExecuteScalar();
        return Convert.ToInt32(result, System.Globalization.CultureInfo.InvariantCulture);
    }

    private static IReadOnlyList<Migration> LoadEmbeddedMigrations()
    {
        var assembly = typeof(DiscoJellyMigrator).Assembly;
        var scripts = assembly.GetManifestResourceNames()
            .Where(name => name.Contains(".Data.Migrations.", StringComparison.Ordinal))
            .OrderBy(name => name, StringComparer.Ordinal)
            .ToList();

        var migrations = new List<Migration>(scripts.Count);
        foreach (var resource in scripts)
        {
            // Resource names look like Jellyfin.Plugin.DiscoJelly.Data.Migrations.0001_init.sql
            var file = resource[(resource.LastIndexOf("Data.Migrations.", StringComparison.Ordinal) + 17)..];
            var underscore = file.IndexOf('_');
            if (underscore <= 0 ||
                !int.TryParse(file[..underscore], System.Globalization.NumberStyles.None,
                    System.Globalization.CultureInfo.InvariantCulture, out var version))
            {
                throw new InvalidOperationException(
                    $"migration resource '{resource}' must be named NNNN_description.sql");
            }

            using var stream = assembly.GetManifestResourceStream(resource)!;
            using var reader = new StreamReader(stream);
            migrations.Add(new Migration(version, reader.ReadToEnd()));
        }

        if (migrations.Count == 0)
        {
            throw new InvalidOperationException(
                "no embedded migrations found — check <EmbeddedResource> entries for Data/Migrations/*.sql");
        }

        return migrations;
    }
}

/// <summary>A single schema migration: contiguous version + SQL text.</summary>
public sealed record Migration(int Version, string Sql);
