using Jellyfin.Plugin.DiscoJelly.Audit;
using Jellyfin.Plugin.DiscoJelly.Configuration;
using Jellyfin.Plugin.DiscoJelly.Data;
using Jellyfin.Plugin.DiscoJelly.Health;
using Microsoft.Extensions.Logging.Abstractions;

namespace DiscoJelly.Tests;

/// <summary>
/// M6.6 admin_config_change audit (issues #59): config saves record the
/// names of changed properties (never values), no-op saves record
/// nothing, and the subscription detaches on stop.
/// </summary>
public sealed class ConfigAuditTests : IDisposable
{
    private readonly string _dir = Path.Combine(
        Path.GetTempPath(), "dj-cfgaudit-" + Guid.NewGuid().ToString("N"));

    private readonly DiscoJellyDatabase _db;
    private readonly FakeConfigProvider _config = new();
    private readonly AuditLog _audit;
    private readonly ConfigAuditService _service;

    public ConfigAuditTests()
    {
        Directory.CreateDirectory(_dir);
        _db = new DiscoJellyDatabase(Path.Combine(_dir, "test.db"));
        new DiscoJellyMigrator(_db).Migrate();
        _audit = new AuditLog(
            _db, _config, null, NullLogger<AuditLog>.Instance);
        _service = new ConfigAuditService(_config, _audit);
    }

    public void Dispose() => Directory.Delete(_dir, true);

    [Fact]
    public async Task ConfigSave_WithChanges_RecordsChangedPropertyNames()
    {
        await _service.StartAsync(CancellationToken.None);

        _config.Config.HealthOutageSeconds = 300;
        _config.RaiseChanged();

        var row = Assert.Single(
            await _audit.RecentAsync(10, CancellationToken.None),
            r => r.Action == "admin_config_change");
        Assert.Contains("HealthOutageSeconds", row.Details);
        // Property NAMES only — never values.
        Assert.DoesNotContain("300", row.Details);
        Assert.Equal("system", row.Actor);
    }

    [Fact]
    public async Task ConfigSave_WithoutEffectiveChanges_RecordsNothing()
    {
        await _service.StartAsync(CancellationToken.None);

        _config.RaiseChanged(); // same values as the initial snapshot

        Assert.DoesNotContain(
            await _audit.RecentAsync(10, CancellationToken.None),
            r => r.Action == "admin_config_change");
    }

    [Fact]
    public async Task MultipleSaves_TrackEachNewChange()
    {
        await _service.StartAsync(CancellationToken.None);

        _config.Config.AuditRetentionDays = 30;
        _config.RaiseChanged();
        _config.Config.PublicBaseUrl = "https://jellyfin.example";
        _config.RaiseChanged();

        var rows = (await _audit.RecentAsync(10, CancellationToken.None))
            .Where(r => r.Action == "admin_config_change")
            .ToList();
        Assert.Equal(2, rows.Count);
        Assert.Contains(rows, r => r.Details.Contains("AuditRetentionDays"));
        Assert.Contains(rows, r => r.Details.Contains("PublicBaseUrl"));
    }

    [Fact]
    public async Task AfterStop_ChangesAreNoLongerRecorded()
    {
        await _service.StartAsync(CancellationToken.None);
        await _service.StopAsync(CancellationToken.None);

        _config.Config.AuditRetentionDays = 7;
        _config.RaiseChanged();

        Assert.DoesNotContain(
            await _audit.RecentAsync(10, CancellationToken.None),
            r => r.Action == "admin_config_change");
    }
}
