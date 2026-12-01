using System.ComponentModel.DataAnnotations;
using System.Text.Json.Nodes;
using Jellyfin.Plugin.DiscoJelly.Audit;
using Jellyfin.Plugin.DiscoJelly.Data;
using Microsoft.Extensions.Logging.Abstractions;

namespace DiscoJelly.Tests;

/// <summary>
/// M6.6 (#59): audit log — scrubbing gate, ordering, retention.
/// </summary>
public sealed class AuditLogTests : IDisposable
{
    private readonly string _path = Path.Combine(Path.GetTempPath(), $"dj-audit-{Guid.NewGuid():N}.db");
    private readonly DiscoJellyDatabase _db;
    private readonly FakeConfigProvider _config = new();
    private readonly TestClock _clock = new();

    public AuditLogTests()
    {
        _db = new DiscoJellyDatabase(_path);
        new DiscoJellyMigrator(_db).Migrate();
    }

    public void Dispose()
    {
        if (File.Exists(_path))
        {
            File.Delete(_path);
        }
    }

    private AuditLog NewLog() => new(
        _db, _config, _clock, new NullLogger<AuditLog>());

    // ------------------------------------------------------------- scrubbing

    [Fact]
    public void Scrubber_RedactsGitHubTokens()
    {
        var scrubbed = AuditScrubber.Scrub(new Dictionary<string, object>
        {
            ["note"] = "push with ghp_abcdefghijklmnopqrstuvwxyz123456 done"
        });

        var json = scrubbed!.ToJsonString();
        Assert.DoesNotContain("ghp_abcdefghijklmnopqrstuvwxyz123456", json);
        Assert.Contains("[redacted]", json);
    }

    [Fact]
    public void Scrubber_RedactsBearerHeaders()
    {
        var scrubbed = AuditScrubber.Scrub(new Dictionary<string, object>
        {
            ["header"] = "Authorization: Bearer eyJhbGciOiJIUzI1NiJ9.abc123def456.ghi789jkl012mno"
        });

        var json = scrubbed!.ToJsonString();
        Assert.DoesNotContain("eyJhbGciOiJIUzI1NiJ9", json);
        Assert.Contains("[redacted]", json);
    }

    [Fact]
    public void Scrubber_RedactsAssignmentShapes()
    {
        var scrubbed = AuditScrubber.Scrub(new Dictionary<string, object>
        {
            ["line"] = "api_key=sk_live_abcdef1234567890 and password=hunter2hunter2"
        });

        var json = scrubbed!.ToJsonString();
        Assert.DoesNotContain("sk_live_abcdef1234567890", json);
        Assert.DoesNotContain("hunter2hunter2", json);
    }

    [Fact]
    public void Scrubber_RedactsJwtShape()
    {
        var scrubbed = AuditScrubber.Scrub(new Dictionary<string, object>
        {
            ["jwt"] = "eyJhbGciOiJIUzI1NiIsInR5cCI6IkpXVCJ9.eyJzdWIiOiIxMjM0NTY3ODkwIn0.dozjgNryP4J3jVmNHl0w5N_XgL0n3I9PlFUP0THsR8U"
        });

        var json = scrubbed!.ToJsonString();
        Assert.DoesNotContain("eyJzdWIiOiIxMjM0NTY3ODkwIn0", json);
        Assert.Contains("[redacted]", json);
    }

    [Fact]
    public void Scrubber_RedactsDiscordTokenShape()
    {
        var scrubbed = AuditScrubber.Scrub(new Dictionary<string, object>
        {
            ["tok"] = "123456789012345678.GaBcDe.abcdefghijklmnopqrstuvwxyz123456"
        });

        var json = scrubbed!.ToJsonString();
        Assert.DoesNotContain("GaBcDe", json);
        Assert.Contains("[redacted]", json);
    }

    [Fact]
    public void Scrubber_RedactsSensitiveKeys_RegardlessOfValueShape()
    {
        // Value is a plain word — no pattern would catch it; the key must.
        var scrubbed = AuditScrubber.Scrub(new Dictionary<string, object>
        {
            ["password"] = "hunter2",
            ["client_secret"] = "shhh",
            ["nested"] = new Dictionary<string, object> { ["api_key"] = "plainvalue" }
        });

        var json = scrubbed!.ToJsonString();
        Assert.DoesNotContain("hunter2", json);
        Assert.DoesNotContain("shhh", json);
        Assert.DoesNotContain("plainvalue", json);
        Assert.Equal(3, json.Split("[redacted]").Length - 1);
    }

    [Fact]
    public void Scrubber_ScrubsNestedArraysAndObjects()
    {
        var scrubbed = AuditScrubber.Scrub(new
        {
            items = new object[]
            {
                new Dictionary<string, object> { ["note"] = "token=abcdef123456789" },
                "plain text stays"
            }
        });

        var json = scrubbed!.ToJsonString();
        Assert.DoesNotContain("abcdef123456789", json);
        Assert.Contains("plain text stays", json);
    }

    [Fact]
    public void Scrubber_LeavesInnocentDetailsAlone()
    {
        var scrubbed = AuditScrubber.Scrub(new Dictionary<string, object>
        {
            ["user"] = "user:0af72a71-3d5a-4d0d-9a33-e4b5a17ea83b",
            ["count"] = 3,
            ["metric"] = "watch"
        });

        var json = scrubbed!.ToJsonString();
        Assert.Contains("0af72a71-3d5a-4d0d-9a33-e4b5a17ea83b", json);
        Assert.Contains("\"count\":3", json);
        Assert.DoesNotContain("[redacted]", json);
    }

    [Fact]
    public void ScrubJson_HandlesProseWithoutJson()
    {
        var result = AuditScrubber.ScrubJson("issued with ghp_abcdefghijklmnopqrstuvwxyz123456 ok");
        Assert.NotNull(result);
        Assert.DoesNotContain("ghp_", result);
        Assert.Contains("[redacted]", result);
    }

    // ------------------------------------------------------------- storage

    [Fact]
    public async Task Record_StoresScrubbedRow_ReadBackHasNoSecret()
    {
        var log = NewLog();
        await log.RecordAsync(
            "password_issued",
            "discord:123",
            target: "user:0af72a71-3d5a-4d0d-9a33-e4b5a17ea83b",
            details: new Dictionary<string, object>
            {
                ["token"] = "ghp_abcdefghijklmnopqrstuvwxyz123456",
                ["expires"] = "2026-12-01T00:00:00Z"
            });

        var rows = await log.RecentAsync(10);
        var row = Assert.Single(rows);
        Assert.Equal("password_issued", row.Action);
        Assert.Equal("discord:123", row.Actor);
        Assert.Contains("[redacted]", row.Details);
        Assert.DoesNotContain("ghp_", row.Details);
        // Non-secret detail survives
        Assert.Contains("2026-12-01", row.Details);
    }

    [Fact]
    public async Task Recent_ReturnsNewestFirst_Capped()
    {
        var log = NewLog();
        await log.RecordAsync("linked", "user:u1", target: "d1");
        _clock.Advance(TimeSpan.FromSeconds(1));
        await log.RecordAsync("unlinked", "user:u1", target: "d1");
        _clock.Advance(TimeSpan.FromSeconds(1));
        await log.RecordAsync("link_code_issued", "user:u1", target: "d1");

        var rows = await log.RecentAsync(2);
        Assert.Equal(2, rows.Count);
        Assert.Equal("link_code_issued", rows[0].Action);
        Assert.Equal("unlinked", rows[1].Action);
    }

    [Fact]
    public async Task Recent_IgnoresNonPositiveCounts()
    {
        var log = NewLog();
        await log.RecordAsync("linked", "system");
        Assert.Empty(await log.RecentAsync(0));
        Assert.Empty(await log.RecentAsync(-5));
    }

    [Fact]
    public async Task Record_RequiresActionAndActor()
    {
        var log = NewLog();
        await Assert.ThrowsAsync<ArgumentException>(() => log.RecordAsync("", "system"));
        await Assert.ThrowsAsync<ArgumentException>(() => log.RecordAsync("linked", ""));
    }

    // ------------------------------------------------------------- retention

    [Fact]
    public async Task Retention_PurgesOnlyRowsOlderThanCutoff_FakeClock()
    {
        var log = NewLog();

        // Old row: 400 days before "now"
        _clock.Advance(TimeSpan.FromDays(-400) + TimeSpan.FromSeconds(0));
        // TestClock starts at T0; write old row by moving clock back first
        // then forward past it.
        _clock.Advance(TimeSpan.FromDays(400)); // back to T0
        // Row A written "400 days ago": rewind, record, then fast-forward.
        _clock.Advance(TimeSpan.FromDays(-400));
        await log.RecordAsync("linked", "user:old", target: "a");
        _clock.Advance(TimeSpan.FromDays(400)); // now T0 again
        await log.RecordAsync("linked", "user:new", target: "b");

        Assert.Equal(2, await log.CountAsync());

        _config.Config.AuditRetentionDays = 365;
        var purged = await log.PurgeExpiredAsync();

        Assert.Equal(1, purged);
        var remaining = await log.RecentAsync(10);
        Assert.Equal("b", Assert.Single(remaining).Target);
    }

    [Fact]
    public async Task Retention_KeepsEverythingWithinWindow()
    {
        var log = NewLog();
        await log.RecordAsync("linked", "user:u1");
        _clock.Advance(TimeSpan.FromDays(100));
        await log.RecordAsync("unlinked", "user:u1");

        _config.Config.AuditRetentionDays = 365;
        Assert.Equal(0, await log.PurgeExpiredAsync());
        Assert.Equal(2, await log.CountAsync());
    }

    [Fact]
    public void ConfigValidation_AuditRetentionBounds()
    {
        var cfg = new Jellyfin.Plugin.DiscoJelly.Configuration.PluginConfiguration
        {
            AuditRetentionDays = 0
        };
        Assert.Contains(
            cfg.Validate(new ValidationContext(cfg)),
            r => r.ErrorMessage == "AuditRetentionDays must be between 1 and 3650.");

        cfg.AuditRetentionDays = 3651;
        Assert.Contains(
            cfg.Validate(new ValidationContext(cfg)),
            r => r.ErrorMessage == "AuditRetentionDays must be between 1 and 3650.");

        cfg.AuditRetentionDays = 365;
        Assert.DoesNotContain(
            cfg.Validate(new ValidationContext(cfg)),
            r => r.ErrorMessage == "AuditRetentionDays must be between 1 and 3650.");
    }
    private sealed class TestClock : TimeProvider
    {
        private DateTimeOffset _now = DateTimeOffset.UnixEpoch.AddDays(20000);

        public override DateTimeOffset GetUtcNow() => _now;

        public override TimeZoneInfo LocalTimeZone => TimeZoneInfo.Utc;

        public void Advance(TimeSpan by) => _now += by;
    }
}
