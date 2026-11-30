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
    private readonly string _connectionString;
    private readonly object _initGate = new();
    private bool _providerReady;

    public DiscoJellyDatabase(string databasePath)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(databasePath);
        DatabasePath = databasePath;
        Directory.CreateDirectory(Path.GetDirectoryName(databasePath)!);
        _connectionString = new SqliteConnectionStringBuilder
        {
            DataSource = databasePath,
            Mode = SqliteOpenMode.ReadWriteCreate,
            DefaultTimeout = 10,
        }.ToString();
    }

    /// <summary>Gets the absolute path of discojelly.db.</summary>
    public string DatabasePath { get; }

    /// <summary>
    /// Opens a connection with WAL journaling and a busy timeout and ensures
    /// the SQLitePCLRaw provider is initialized (Jellyfin normally does this
    /// via EF; if it has not run yet, init the host's batteries assembly by
    /// reflection — the plugin must not ship its own copy).
    /// </summary>
    public SqliteConnection Open()
    {
        var connection = new SqliteConnection(_connectionString);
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
            connection = new SqliteConnection(_connectionString);
            connection.Open();
        }

        using (var pragma = connection.CreateCommand())
        {
            pragma.CommandText = "PRAGMA journal_mode=WAL; PRAGMA busy_timeout=10000;";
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
