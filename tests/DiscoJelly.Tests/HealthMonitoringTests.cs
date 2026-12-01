using Jellyfin.Plugin.DiscoJelly.Commands;
using Jellyfin.Plugin.DiscoJelly.Configuration;
using Jellyfin.Plugin.DiscoJelly.Health;
using NSubstitute;

namespace DiscoJelly.Tests;

/// <summary>
/// M6.4 health monitoring (issues #57): isolated probe aggregation, the
/// 30-second snapshot cache (fake clock), one-alert-per-incident outage
/// dedupe, and the /discojelly-health authorization ladder.
/// </summary>
public sealed class HealthMonitoringTests
{
    private readonly FakeClock _clock = new(
        new DateTimeOffset(2026, 12, 15, 0, 0, 0, TimeSpan.Zero));
    private readonly FakeConfigProvider _config = new();
    private readonly FakeGateway _gateway = new();

    private HealthMonitoringService NewService(IReadOnlyList<HealthProbeSpec> probes) =>
        new(probes, _gateway, _config, _clock);

    private sealed class CountingProbe
    {
        public int Runs { get; private set; }

        public HealthProbeSpec Spec(string name, HealthStatus status, string? detail) =>
            new(name, _ =>
            {
                Runs++;
                return Task.FromResult((status, detail));
            });
    }

    [Fact]
    public async Task Aggregation_EachProbeIsolated_OneThrowDoesNotPoisonOthers()
    {
        var healthy = new CountingProbe();
        var degraded = new CountingProbe();
        var service = NewService(new[]
        {
            healthy.Spec("gateway", HealthStatus.Healthy, "connected, 42 ms"),
            new HealthProbeSpec("boom", _ =>
                throw new InvalidOperationException("secret path /var/x")),
            degraded.Spec("queue", HealthStatus.Degraded, "3 queued")
        });

        var snapshot = await service.SnapshotAsync();

        Assert.Equal(3, snapshot.Probes.Count);
        Assert.Equal(HealthStatus.Healthy, snapshot.Probes[0].Status);
        var boom = snapshot.Probes[1];
        Assert.Equal(HealthStatus.Error, boom.Status);
        // Sanitized: exception type only, never the message (may hold paths).
        Assert.Equal("probe failed (InvalidOperationException)", boom.Detail);
        Assert.Equal(HealthStatus.Degraded, snapshot.Probes[2].Status);
        Assert.Equal(HealthStatus.Error, snapshot.Worst);
        Assert.Equal(1, healthy.Runs);
        Assert.Equal(1, degraded.Runs);
    }

    [Fact]
    public async Task Cache_ReuseWithinWindow_RerunAfterTtl()
    {
        var probe = new CountingProbe();
        var service = NewService(new[] { probe.Spec("gateway", HealthStatus.Healthy, "ok") });

        var first = await service.SnapshotAsync();
        var second = await service.SnapshotAsync();
        Assert.Equal(1, probe.Runs);
        Assert.Equal(first.CheckedAt, second.CheckedAt);

        _clock.Advance(HealthMonitoringService.CacheTtl + TimeSpan.FromSeconds(1));
        var third = await service.SnapshotAsync();
        Assert.Equal(2, probe.Runs);
        Assert.True(third.CheckedAt > first.CheckedAt);
    }

    [Fact]
    public async Task OutageAlert_FiresOncePerIncident_ReArmsAfterReconnect()
    {
        _config.Config.HealthAlertChannelId = "555";
        _config.Config.HealthOutageSeconds = 120;
        var service = NewService(new[]
        {
            new HealthProbeSpec("gateway", _ => Task.FromResult(
                _gateway.IsConnected
                    ? (HealthStatus.Healthy, (string?) "connected")
                    : (HealthStatus.Error, (string?) "disconnected")))
        });

        // Down at T0: threshold not reached, no alert.
        await service.SnapshotAsync();
        Assert.Empty(_gateway.ChannelMessages);

        // Still down past the threshold: exactly one alert.
        _clock.Advance(TimeSpan.FromSeconds(130));
        await service.SnapshotAsync();
        Assert.Single(_gateway.ChannelMessages);

        // Still down much later: dedupe keeps it at one.
        _clock.Advance(TimeSpan.FromMinutes(10));
        await service.SnapshotAsync();
        Assert.Single(_gateway.ChannelMessages);

        // Reconnect re-arms...
        await _gateway.StartAsync(CancellationToken.None);
        _clock.Advance(HealthMonitoringService.CacheTtl + TimeSpan.FromSeconds(1));
        await service.SnapshotAsync();

        // ...and a fresh outage alerts once more. The service timestamps
        // the outage at first OBSERVATION, so the watch needs one sample
        // while down before the threshold can elapse (poll loop cadence).
        await _gateway.StopAsync(CancellationToken.None);
        _clock.Advance(TimeSpan.FromSeconds(31));
        await service.SnapshotAsync(); // observes the new outage
        Assert.Single(_gateway.ChannelMessages);
        _clock.Advance(TimeSpan.FromSeconds(130));
        await service.SnapshotAsync();
        Assert.Equal(2, _gateway.ChannelMessages.Count);
        Assert.All(
            _gateway.ChannelMessages,
            m => Assert.Contains("555", m.ChannelId));
    }

    [Fact]
    public async Task OutageAlert_WithoutChannelConfigured_StaysSilent()
    {
        _config.Config.HealthAlertChannelId = string.Empty;
        var service = NewService(new[]
        {
            new HealthProbeSpec("gateway", _ => Task.FromResult(
                (HealthStatus.Error, (string?) "disconnected")))
        });

        await service.SnapshotAsync();
        _clock.Advance(TimeSpan.FromMinutes(10));
        await service.SnapshotAsync();

        Assert.Empty(_gateway.ChannelMessages);
    }

    // --- authorization ladder --------------------------------------------

    [Fact]
    public void HealthCommand_AcceptsAdminOwnerOrManageServer()
    {
        var config = new PluginConfiguration
        {
            RoleAdminIds = { "111" },
            OnboardingOwnerRoleIds = { "222" }
        };

        Assert.True(HealthCommands.IsAuthorized(
            new[] { "111" }, manageServer: false, config));
        Assert.True(HealthCommands.IsAuthorized(
            new[] { "222" }, manageServer: false, config));
        Assert.True(HealthCommands.IsAuthorized(
            Array.Empty<string>(), manageServer: true, config));
        Assert.False(HealthCommands.IsAuthorized(
            new[] { "999" }, manageServer: false, config));
        Assert.False(HealthCommands.IsAuthorized(
            Array.Empty<string>(), manageServer: false, new PluginConfiguration()));
    }
}
