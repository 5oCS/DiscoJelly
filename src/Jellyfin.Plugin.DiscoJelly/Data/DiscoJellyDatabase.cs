using System.Reflection;
using Microsoft.Data.Sqlite;

namespace Jellyfin.Plugin.DiscoJelly.Data;

/// <summary>
/// Owns the plugin database file and hands out opened connections.
/// The SQLite assemblies are NOT shipped with the plugin — Jellyfin's host
/// provides Microsoft.Data.Sqlite + SQLitePCLRaw (probe: /jellyfin/*.dll in
/// jellyfin/jellyfin:12, assembly versions 10.0.14.0 / 2.1.13.3146), so the
/// package references are compile-only (<c>ExcludeAssets="runtime"</c>) and
/// this class makes sure the host's provider is initialized before first use.
/// </summary>
public sealed class DiscoJellyDatabase
{
    private readonly Func<string>? _pathResolver;
    private readonly object _initGate = new();
    private string? _databasePath;
    private string? _connectionString;
    private bool _providerReady;

    public DiscoJellyDatabase(string databasePath)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(databasePath);
        _databasePath = databasePath;
        Directory.CreateDirectory(Path.GetDirectoryName(databasePath)!);
        _connectionString = BuildConnectionString(databasePath);
    }

    /// <summary>
    /// Early-startup-safe constructor: the path is resolved on FIRST USE.
    /// Jellyfin 12 constructs part of the plugin's DI graph during
    /// Program.StartServer — before plugin instances (and therefore
    /// <c>Plugin.Instance</c>) exist — so the production registration
    /// defers path resolution instead of reading it in the factory.
    /// </summary>
    /// <param name="pathResolver">Returns the absolute discojelly.db path.</param>
    public DiscoJellyDatabase(Func<string> pathResolver)
    {
        ArgumentNullException.ThrowIfNull(pathResolver);
        _pathResolver = pathResolver;
    }

    /// <summary>Gets the absolute path of discojelly.db.</summary>
    public string DatabasePath
    {
        get
        {
            var existing = Volatile.Read(ref _databasePath);
            if (existing is not null)
            {
                return existing;
            }

            EnsureInitialized();
            return Volatile.Read(ref _databasePath)!;
        }
    }

    private static string BuildConnectionString(string databasePath) =>
        new SqliteConnectionStringBuilder
        {
            DataSource = databasePath,
            Mode = SqliteOpenMode.ReadWriteCreate,
            DefaultTimeout = 10,
            // Pooling off: a pooled handle can retain a read snapshot from
            // BEFORE the startup migrations commit, so a later open would
            // observe schema_version with table=1 rows=0 (seen live in the
            // M6 container suite). Fresh handles cost microseconds here.
            Pooling = false,
        }.ToString();

    private void EnsureInitialized()
    {
        if (Volatile.Read(ref _connectionString) is not null)
        {
            return;
        }

        lock (_initGate)
        {
            if (_connectionString is not null)
            {
                return;
            }

            var path = _pathResolver!();
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            Volatile.Write(ref _databasePath, path);
            Volatile.Write(ref _connectionString, BuildConnectionString(path));
        }
    }

    /// <summary>
    /// Opens a connection with WAL journaling and a busy timeout and ensures
    /// the SQLitePCLRaw provider is initialized (Jellyfin normally does this
    /// via EF; if it has not run yet, init the host's batteries assembly by
    /// reflection — the plugin must not ship its own copy).
    /// </summary>
    public SqliteConnection Open()
    {
        EnsureInitialized();
        var connection = new SqliteConnection(Volatile.Read(ref _connectionString)!);
        try
        {
            connection.Open();
        }
        catch (Exception ex) when (!Volatile.Read(ref _providerReady) && IsProviderProblem(ex))
        {
            // First use before Jellyfin's EF stack initialized the provider:
            // init the host's batteries assembly by reflection (the plugin
            // ships no SQLite binaries at all) and retry once.
            connection.Dispose();
            EnsureProvider();
            connection = new SqliteConnection(Volatile.Read(ref _connectionString)!);
            connection.Open();
        }

        using (var pragma = connection.CreateCommand())
        {
            // busy_timeout FIRST: journal_mode=WAL can contend with a
            // concurrent writer and would otherwise fail with the default
            // zero-wait busy handler (observed as a live probe failure).
            // synchronous=NORMAL: the SQLite-recommended pairing with WAL.
            // Crash-consistent (WAL replay handles a torn commit) and it
            // drops the per-commit fsync WAL otherwise performs, so a burst
            // of progress events does not queue behind disk sync on
            // high-latency storage.
            pragma.CommandText =
                "PRAGMA busy_timeout=10000; PRAGMA journal_mode=WAL; PRAGMA synchronous=NORMAL;";
            pragma.ExecuteNonQuery();
        }

        Volatile.Write(ref _providerReady, true);
        return connection;
    }

    private static bool IsProviderProblem(Exception ex)
        => ex is DllNotFoundException
           || ex is InvalidOperationException
           || (ex is SqliteException se && (
               se.Message.Contains("provider", StringComparison.OrdinalIgnoreCase) ||
               se.Message.Contains("e_sqlite3", StringComparison.OrdinalIgnoreCase) ||
               se.Message.Contains("You need to call", StringComparison.OrdinalIgnoreCase)));

    private void EnsureProvider()
    {
        lock (_initGate)
        {
            if (Volatile.Read(ref _providerReady))
            {
                return;
            }

            var batteries = Type.GetType(
                "SQLitePCL.Batteries_V2, SQLitePCLRaw.batteries_v2",
                throwOnError: false);
            if (batteries is null)
            {
                throw new InvalidOperationException(
                    "SQLitePCLRaw.batteries_v2 is not loaded in the host process; " +
                    "the plugin intentionally does not ship SQLite natives.");
            }

            batteries.GetMethod("Init", BindingFlags.Public | BindingFlags.Static)
                ?.Invoke(null, null);
            Volatile.Write(ref _providerReady, true);
        }
    }
}
