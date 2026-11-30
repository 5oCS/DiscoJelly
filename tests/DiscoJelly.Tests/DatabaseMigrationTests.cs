using DiscoJelly.Tests;
using Jellyfin.Plugin.DiscoJelly.Data;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.DiscoJelly.Tests;

/// <summary>
/// M5.1 (#47) — SQLite schema + versioned migration runner.
/// Every test uses a fresh temp-file database (the same file layout the
/// plugin uses under Plugin.DataPath).
/// </summary>
public sealed class DatabaseMigrationTests : IDisposable
{
    private readonly string _dir;

    public DatabaseMigrationTests()
    {
        _dir = Path.Combine(Path.GetTempPath(), "discojelly-m5-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_dir);
    }

    public void Dispose()
    {
        try
        {
            Directory.Delete(_dir, recursive: true);
        }
        catch (IOException)
        {
            // best effort — temp dirs are pruned by the OS anyway
        }
    }

    private DiscoJellyDatabase NewDatabase(string name = "discojelly.db")
        => new(Path.Combine(_dir, name));

    private static List<string> QueryStrings(DiscoJellyDatabase db, string sql)
    {
        using var connection = db.Open();
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        var rows = new List<string>();
        using var reader = command.ExecuteReader();
        while (reader.Read())
        {
            rows.Add(reader.IsDBNull(0) ? string.Empty : reader.GetString(0));
        }

        return rows;
    }

    [Fact]
    public void FreshDatabase_CreatesFullV1Schema_AndWal()
    {
        var db = NewDatabase();
        var migrator = new DiscoJellyMigrator(db);

        var applied = migrator.Migrate();

        Assert.Equal(new[] { 1, 2 }, applied);

        var tables = QueryStrings(db,
            "SELECT name FROM sqlite_master WHERE type='table' ORDER BY name;");
        foreach (var expected in new[]
                 {
                     "playback_sessions", "playback_stats", "achievements",
                     "achievement_unlocks", "leaderboard_prefs", "saved_queues",
                     "schema_version",
                     // v2 (M6): account + audit tables slot in
                     "account_links", "link_codes", "password_tickets",
                     "onboarding_requests", "audit_log",
                 })
        {
            Assert.Contains(expected, tables);
        }

        var indexes = QueryStrings(db,
            "SELECT name FROM sqlite_master WHERE type='index' AND name LIKE 'idx_%';");
        Assert.Contains("idx_stats_last_played", indexes);
        Assert.Contains("idx_sessions_user_started", indexes);

        var journal = QueryStrings(db, "PRAGMA journal_mode;");
        Assert.Equal("wal", journal.Single(), StringComparer.OrdinalIgnoreCase);

        // contiguous versions with recorded timestamps
        var versions = QueryStrings(db, "SELECT CAST(version AS TEXT) FROM schema_version;");
        Assert.Equal(new[] { "1", "2" }, versions);
    }

    [Fact]
    public void Migrate_Twice_IsIdempotent()
    {
        var db = NewDatabase();
        var migrator = new DiscoJellyMigrator(db);

        var first = migrator.Migrate();
        var second = migrator.Migrate();

        Assert.Equal(new[] { 1, 2 }, first);
        Assert.Empty(second);

        var versions = QueryStrings(db, "SELECT CAST(version AS TEXT) FROM schema_version;");
        Assert.Equal(new[] { "1", "2" }, versions);
    }

    [Fact]
    public void UpgradePath_V1ThenV2_M6TablesSlotIn_ThenOldBuildFailsLoud()
    {
        var db = NewDatabase();

        // A future build (post-M6) ships v3 on top of the same v1+v2 file.
        var v3 = new Migration(3, "CREATE TABLE IF NOT EXISTS future_features (x TEXT PRIMARY KEY);");
        var futureList = new List<Migration>(DiscoJellyMigrator.ProductionMigrations) { v3 };
        var applied = new DiscoJellyMigrator(db, futureList).Migrate();

        Assert.Equal(new[] { 1, 2, 3 }, applied);
        var tables = QueryStrings(db,
            "SELECT name FROM sqlite_master WHERE type='table' ORDER BY name;");
        Assert.Contains("future_features", tables);
        Assert.Contains("playback_stats", tables); // v1 untouched by later migrations
        Assert.Contains("account_links", tables);  // real v2 landed too

        // Downgrade/corruption: an OLD build (knows only 1+2) refuses to run
        // against the newer database instead of silently skipping.
        var oldBuild = new DiscoJellyMigrator(db);
        var ex = Assert.Throws<InvalidOperationException>(() => oldBuild.Migrate());
        Assert.Contains("newer database", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void CorruptedSchemaVersion_FutureRow_FailsLoud()
    {
        var db = NewDatabase();
        var migrator = new DiscoJellyMigrator(db);
        migrator.Migrate();

        // Simulate a corrupted/foreign schema_version: a version this build
        // has never heard of.
        using (var connection = db.Open())
        using (var insert = connection.CreateCommand())
        {
            insert.CommandText = "INSERT INTO schema_version (version, applied_at) VALUES (99, 0);";
            insert.ExecuteNonQuery();
        }

        var ex = Assert.Throws<InvalidOperationException>(() => migrator.Migrate());
        Assert.Contains("99", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void CorruptedSchemaVersion_TableDropped_RecreatesAndReappliesSafely()
    {
        var db = NewDatabase();
        var migrator = new DiscoJellyMigrator(db);
        migrator.Migrate();

        using (var connection = db.Open())
        using (var drop = connection.CreateCommand())
        {
            drop.CommandText = "DROP TABLE schema_version;";
            drop.ExecuteNonQuery();
        }

        // schema_version gone = corruption; the runner recreates it and
        // re-applies v1 — which is safe because every statement is
        // CREATE ... IF NOT EXISTS.
        var applied = migrator.Migrate();
        Assert.Equal(new[] { 1, 2 }, applied);
        var versions = QueryStrings(db, "SELECT CAST(version AS TEXT) FROM schema_version;");
        Assert.Equal(new[] { "1", "2" }, versions);
    }

    [Fact]
    public void FailingMigration_RollsBackTransaction_AndDoesNotRecordVersion()
    {
        var db = NewDatabase();
        var goodV1 = new DiscoJellyMigrator(db);
        goodV1.Migrate();

        var brokenV3 = new Migration(
            3,
            "CREATE TABLE IF NOT EXISTS probe_rollback (x INTEGER);\nTHIS IS NOT VALID SQL;");
        var list = new List<Migration>(DiscoJellyMigrator.ProductionMigrations) { brokenV3 };

        Assert.Throws<SqliteException>(() => new DiscoJellyMigrator(db, list).Migrate());

        // The transaction rolled back: no partial table, version still 1+2.
        var tables = QueryStrings(db, "SELECT name FROM sqlite_master WHERE type='table';");
        Assert.DoesNotContain("probe_rollback", tables);
        var versions = QueryStrings(db, "SELECT CAST(version AS TEXT) FROM schema_version;");
        Assert.Equal(new[] { "1", "2" }, versions);
    }

    [Fact]
    public async Task StartupService_LogsAppliedMigration_ThenUpToDate()
    {
        var db = NewDatabase();

        var firstLog = new CapturingLogger<DatabaseStartupService>();
        await new DatabaseStartupService(new DiscoJellyMigrator(db), NewAudit(db), firstLog)
            .StartAsync(CancellationToken.None);
        Assert.True(firstLog.Contains("applied 2 migration"), firstLog.Entries.ToString());

        var secondLog = new CapturingLogger<DatabaseStartupService>();
        await new DatabaseStartupService(new DiscoJellyMigrator(db), NewAudit(db), secondLog)
            .StartAsync(CancellationToken.None);
        Assert.True(secondLog.Contains("up to date"), secondLog.Entries.ToString());
        Assert.DoesNotContain(secondLog.Entries, e => e.Level == LogLevel.Error);
    }

    [Fact]
    public void EmptyMigrationList_IsRejected()
    {
        var db = NewDatabase();
        Assert.Throws<ArgumentException>(() => new DiscoJellyMigrator(db, Array.Empty<Migration>()));
    }

    [Fact]
    public void NonContiguousVersions_AreRejected()
    {
        var db = NewDatabase();
        var list = new[] { new Migration(1, "SELECT 1;"), new Migration(3, "SELECT 1;") };
        var ex = Assert.Throws<ArgumentException>(() => new DiscoJellyMigrator(db, list));
        Assert.Contains("contiguous", ex.Message, StringComparison.Ordinal);
    }

    private static Jellyfin.Plugin.DiscoJelly.Audit.AuditLog NewAudit(
        Jellyfin.Plugin.DiscoJelly.Data.DiscoJellyDatabase db)
        => new(db, new FakeConfigProvider(), null,
            new CapturingLogger<Jellyfin.Plugin.DiscoJelly.Audit.AuditLog>());

}
