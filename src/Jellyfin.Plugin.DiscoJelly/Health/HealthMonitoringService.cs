using Jellyfin.Plugin.DiscoJelly.Bot;
using Jellyfin.Plugin.DiscoJelly.Configuration;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Jellyfin.Plugin.DiscoJelly.Health;

/// <summary>Worst-first ordering is explicit; see <see cref="HealthSnapshot.Worst"/>.</summary>
public enum HealthStatus
{
    Healthy,
    Disabled,
    Degraded,
    Error
}

/// <summary>One probe result.</summary>
/// <param name="Name">Stable probe name (panel + command key).</param>
/// <param name="Status">Result status.</param>
/// <param name="Detail">Human-readable detail (never carries secrets).</param>
/// <param name="CheckedAt">Probe time (injected clock).</param>
public sealed record HealthProbe(
    string Name, HealthStatus Status, string? Detail, DateTimeOffset CheckedAt);

/// <summary>Aggregated, cacheable health snapshot.</summary>
/// <param name="Probes">Per-subsystem results.</param>
/// <param name="CheckedAt">When the snapshot was built.</param>
public sealed record HealthSnapshot(
    IReadOnlyList<HealthProbe> Probes, DateTimeOffset CheckedAt)
{
    /// <summary>Most severe status across probes (Healthy when empty).</summary>
    public HealthStatus Worst =>
        Probes.Count == 0
            ? HealthStatus.Healthy
            : Probes.Max(p => p.Status);
}

/// <summary>
/// A named probe with an isolated check function (M6.4, issue #57). The
/// aggregator catches everything a check throws so one broken subsystem
/// can never poison the snapshot.
/// </summary>
/// <param name="Name">Stable probe name.</param>
/// <param name="Check">Probe body.</param>
public sealed record HealthProbeSpec(
    string Name,
    Func<CancellationToken, Task<(HealthStatus Status, string? Detail)>> Check);

/// <summary>
/// Health aggregation (M6.4, issue #57): probes run isolated, the
/// snapshot is cached for 30 seconds (probe-cost bound, injected clock),
/// and a gateway outage over the configured threshold posts ONE alert per
/// incident to the configured channel (armed/disarmed dedupe).
/// </summary>
public sealed class HealthMonitoringService
{
    /// <summary>Snapshot cache window (issue #57).</summary>
    public static readonly TimeSpan CacheTtl = TimeSpan.FromSeconds(30);

    private readonly IReadOnlyList<HealthProbeSpec> _probes;
    private readonly IDiscordGateway _gateway;
    private readonly IPluginConfigProvider _config;
    private readonly TimeProvider _clock;
    private readonly ILogger<HealthMonitoringService> _logger;

    private readonly object _gate = new();
    private HealthSnapshot? _cache;
    private DateTimeOffset _cacheAt = DateTimeOffset.MinValue;
    private DateTimeOffset? _gatewayDownSince;
    private bool _alertArmed = true;

    /// <summary>Initializes a new instance of the <see cref="HealthMonitoringService"/> class.</summary>
    public HealthMonitoringService(
        IReadOnlyList<HealthProbeSpec> probes,
        IDiscordGateway gateway,
        IPluginConfigProvider config,
        TimeProvider? clock = null,
        ILogger<HealthMonitoringService>? logger = null)
    {
        ArgumentNullException.ThrowIfNull(probes);
        ArgumentNullException.ThrowIfNull(gateway);
        ArgumentNullException.ThrowIfNull(config);
        _probes = probes;
        _gateway = gateway;
        _config = config;
        _clock = clock ?? TimeProvider.System;
        _logger = logger ?? NullLogger<HealthMonitoringService>.Instance;
    }

    /// <summary>
    /// Returns the cached snapshot when younger than 30 s; otherwise runs
    /// every probe in isolation and rebuilds it. Also drives the
    /// gateway-outage alert watch (once per incident).
    /// </summary>
    public async Task<HealthSnapshot> SnapshotAsync(CancellationToken ct = default)
    {
        var now = _clock.GetUtcNow();
        lock (_gate)
        {
            if (_cache is not null && now - _cacheAt < CacheTtl)
            {
                return _cache;
            }
        }

        var results = new List<HealthProbe>(_probes.Count);
        foreach (var probe in _probes)
        {
            results.Add(await RunIsolatedAsync(probe, now, ct).ConfigureAwait(false));
        }

        var snapshot = new HealthSnapshot(results, now);

        // Never cache a pre-migration snapshot: hosted start order is not
        // guaranteed across hosts, and a cached "migrations pending" would
        // shadow the real schema for the whole 30 s window (seen live).
        var pendingMigrations = results.Any(p =>
            p.Name == "database" &&
            p.Status == HealthStatus.Degraded &&
            p.Detail is not null &&
            p.Detail.StartsWith("migrations pending", StringComparison.Ordinal));
        if (!pendingMigrations)
        {
            lock (_gate)
            {
                _cache = snapshot;
                _cacheAt = now;
            }
        }

        await WatchGatewayOutageAsync(snapshot, now, ct).ConfigureAwait(false);
        return snapshot;
    }

    /// <summary>Builds one probe result, converting any throw into an
    /// Error status (type name only — messages may carry paths).</summary>
    internal async Task<HealthProbe> RunIsolatedAsync(
        HealthProbeSpec probe, DateTimeOffset now, CancellationToken ct)
    {
        try
        {
            var (status, detail) = await probe.Check(ct).ConfigureAwait(false);
            return new HealthProbe(probe.Name, status, detail, now);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(
                ex, "Health probe {Name} threw; reporting Error.", probe.Name);
            return new HealthProbe(
                probe.Name, HealthStatus.Error,
                $"probe failed ({ex.GetType().Name})", now);
        }
    }

    private async Task WatchGatewayOutageAsync(
        HealthSnapshot snapshot, DateTimeOffset now, CancellationToken ct)
    {
        var gateway = snapshot.Probes.FirstOrDefault(p => p.Name == "gateway");
        var down = gateway is null || gateway.Status != HealthStatus.Healthy;

        if (!down)
        {
            lock (_gate)
            {
                _gatewayDownSince = null;
                _alertArmed = true;
            }

            return;
        }

        DateTimeOffset since;
        bool fire;
        lock (_gate)
        {
            _gatewayDownSince ??= now;
            since = _gatewayDownSince.Value;
            var threshold = TimeSpan.FromSeconds(_config.Current.HealthOutageSeconds);
            fire = _alertArmed && now - since >= threshold;
            if (fire)
            {
                _alertArmed = false;
            }
        }

        if (!fire)
        {
            return;
        }

        var channelId = _config.Current.HealthAlertChannelId;
        if (string.IsNullOrEmpty(channelId))
        {
            return; // alerting not configured: stay armed, no spam risk
        }

        try
        {
            await _gateway.SendChannelMessageAsync(
                channelId,
                "⚠️ **DiscoJelly**: the Discord gateway has been down for " +
                $"{(int)(now - since).TotalSeconds}s. Music, presence and " +
                "announcements are paused until it reconnects.",
                ct).ConfigureAwait(false);
            _logger.LogWarning(
                "Gateway outage alert posted to {ChannelId} (down since {Since}).",
                channelId, since);
        }
        catch (Exception ex)
        {
            // Re-arm so the next cycle retries instead of swallowing the
            // incident because one send failed.
            lock (_gate)
            {
                _alertArmed = true;
            }

            _logger.LogWarning(ex, "Gateway outage alert could not be delivered.");
        }
    }
}
