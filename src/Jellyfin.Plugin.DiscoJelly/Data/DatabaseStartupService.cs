using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.DiscoJelly.Data;

/// <summary>
/// Runs pending migrations once at plugin/host start and logs the outcome —
/// the exit-criteria "migration log line observed on plugin start" (issue #47).
/// Startup failures are loud: a broken schema must not silently degrade into
/// runtime write errors.
/// </summary>
public sealed class DatabaseStartupService : IHostedService
{
    private readonly DiscoJellyMigrator _migrator;
    private readonly Audit.AuditLog _audit;
    private readonly ILogger<DatabaseStartupService> _logger;

    public DatabaseStartupService(
        DiscoJellyMigrator migrator,
        Audit.AuditLog audit,
        ILogger<DatabaseStartupService> logger)
    {
        _migrator = migrator;
        _audit = audit;
        _logger = logger;
    }

    public Task StartAsync(CancellationToken cancellationToken)
    {
        try
        {
            var applied = _migrator.Migrate();
            if (applied.Count == 0)
            {
                _logger.LogInformation(
                    "DiscoJelly database schema up to date (v{Version}), no migrations applied",
                    DiscoJellyMigrator.ProductionMigrations.Count);
            }
            else
            {
                _logger.LogInformation(
                    "DiscoJelly database: applied {Count} migration(s): {Versions}",
                    applied.Count,
                    string.Join(", ", applied));
            }
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "DiscoJelly database migration failed — gamification storage is unavailable");
            throw;
        }

        // Audit retention sweep (M6.6/#59): purge at start, non-fatal —
        // AuditLog already swallows and logs storage failures itself.
        _ = _audit.PurgeExpiredAsync(cancellationToken);

        return Task.CompletedTask;
    }

    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
}
