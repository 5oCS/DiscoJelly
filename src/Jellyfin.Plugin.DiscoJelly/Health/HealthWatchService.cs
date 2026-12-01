using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Jellyfin.Plugin.DiscoJelly.Health;

/// <summary>
/// Background poller that keeps <see cref="HealthMonitoringService"/>
/// honest (M6.4, issue #57): snapshots are demand-driven from the panel
/// and /discojelly-health, but the gateway-outage alert can only fire if
/// someone is watching — this loop samples every 30 s (the cache TTL, so
/// each poll is a fresh run) and lets the service's dedupe do the rest.
/// Probe failures are logged and swallowed; the watch never crashes the
/// host.
/// </summary>
public sealed class HealthWatchService : IHostedService
{
    private static readonly TimeSpan PollInterval = TimeSpan.FromSeconds(30);

    private readonly HealthMonitoringService _health;
    private readonly ILogger<HealthWatchService> _logger;
    private readonly CancellationTokenSource _cts = new();
    private Task? _loop;

    /// <summary>Initializes a new instance of the <see cref="HealthWatchService"/> class.</summary>
    public HealthWatchService(
        HealthMonitoringService health,
        ILogger<HealthWatchService>? logger = null)
    {
        ArgumentNullException.ThrowIfNull(health);
        _health = health;
        _logger = logger ?? NullLogger<HealthWatchService>.Instance;
    }

    /// <inheritdoc />
    public Task StartAsync(CancellationToken cancellationToken)
    {
        _loop = Task.Run(PollLoopAsync, CancellationToken.None);
        return Task.CompletedTask;
    }

    /// <inheritdoc />
    public async Task StopAsync(CancellationToken cancellationToken)
    {
        await _cts.CancelAsync().ConfigureAwait(false);
        if (_loop is not null)
        {
            try
            {
                await _loop.WaitAsync(cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                // expected on shutdown
            }
        }
    }

    private async Task PollLoopAsync()
    {
        while (!_cts.IsCancellationRequested)
        {
            try
            {
                await _health.SnapshotAsync(_cts.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Health poll failed; retrying next cycle.");
            }

            try
            {
                await Task.Delay(PollInterval, _cts.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                break;
            }
        }
    }
}
