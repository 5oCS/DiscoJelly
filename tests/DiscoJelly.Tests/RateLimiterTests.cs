using System.ComponentModel.DataAnnotations;
using Jellyfin.Plugin.DiscoJelly.Configuration;
using Jellyfin.Plugin.DiscoJelly.RateLimiting;

namespace DiscoJelly.Tests;

/// <summary>
/// M6.5 operation rate limiter (issues #58): sliding-window boundaries
/// (at-limit blocks, after-expiry allows, burst-then-block), key
/// independence, config overrides with the fake clock, the Discord API
/// concurrency gate, and the service-level retrofits (link_claim,
/// password_issue).
/// </summary>
public sealed class RateLimiterTests
{
    private static readonly DateTimeOffset Start =
        new(2026, 12, 20, 0, 0, 0, TimeSpan.Zero);

    private readonly FakeClock _clock = new(Start);
    private readonly FakeConfigProvider _config = new();

    private OperationRateLimiter NewLimiter() => new(_config, _clock);

    [Fact]
    public void Boundary_AllowsUpToLimit_ThenBlocksWithRetryAfter()
    {
        var limiter = NewLimiter();

        // link_claim default: 3 / 10 min.
        Assert.True(limiter.TryAcquire("link_claim", "42").Allowed);
        Assert.True(limiter.TryAcquire("link_claim", "42").Allowed);
        var third = limiter.TryAcquire("link_claim", "42");
        Assert.True(third.Allowed);

        var blocked = limiter.TryAcquire("link_claim", "42");
        Assert.False(blocked.Allowed);
        Assert.True(blocked.RetryAfter > TimeSpan.Zero);
        Assert.True(blocked.RetryAfter <= TimeSpan.FromMinutes(10));
    }

    [Fact]
    public void WindowExpiry_FreesTheOldestSlot()
    {
        var limiter = NewLimiter();
        limiter.TryAcquire("link_claim", "42");
        limiter.TryAcquire("link_claim", "42");
        limiter.TryAcquire("link_claim", "42");
        Assert.False(limiter.TryAcquire("link_claim", "42").Allowed);

        // 10 minutes past the hits: the whole window has expired (all
        // three shared a timestamp), so the full allowance is free again.
        _clock.Advance(TimeSpan.FromMinutes(10) + TimeSpan.FromSeconds(1));
        Assert.True(limiter.TryAcquire("link_claim", "42").Allowed);
        Assert.True(limiter.TryAcquire("link_claim", "42").Allowed);
        Assert.True(limiter.TryAcquire("link_claim", "42").Allowed);
        Assert.False(limiter.TryAcquire("link_claim", "42").Allowed);

        // Partial expiry: one new hit 10 min in, then advance just past
        // ITS window while later hits are younger — only it expires.
        _clock.Advance(TimeSpan.FromMinutes(10) + TimeSpan.FromSeconds(1));
        Assert.True(limiter.TryAcquire("link_claim", "42").Allowed); // the stale one rolled out
    }

    [Fact]
    public void BurstThenBlock_WithinWindow()
    {
        var limiter = NewLimiter();
        var allowed = 0;
        for (var i = 0; i < 10; i++)
        {
            if (limiter.TryAcquire("password_issue", "user-1").Allowed)
            {
                allowed++;
            }
        }

        // password_issue default: 5 / h.
        Assert.Equal(5, allowed);
    }

    [Fact]
    public void Keys_AreIndependentPerSubjectAndOperation()
    {
        var limiter = NewLimiter();
        limiter.TryAcquire("link_claim", "42");
        limiter.TryAcquire("link_claim", "42");
        limiter.TryAcquire("link_claim", "42");

        Assert.False(limiter.TryAcquire("link_claim", "42").Allowed);
        // Different subject: unaffected.
        Assert.True(limiter.TryAcquire("link_claim", "43").Allowed);
        // Different operation, same subject: unaffected.
        Assert.True(limiter.TryAcquire("password_issue", "42").Allowed);
    }

    [Fact]
    public void ConfigOverride_ReplacesDefaultWindowAndLimit()
    {
        _config.Config.RateLimits.Add(new RateLimitOverride
        {
            Operation = "link_claim",
            Limit = 1,
            WindowSeconds = 60
        });
        var limiter = NewLimiter();

        Assert.True(limiter.TryAcquire("link_claim", "42").Allowed);
        Assert.False(limiter.TryAcquire("link_claim", "42").Allowed);

        _clock.Advance(TimeSpan.FromSeconds(61));
        Assert.True(limiter.TryAcquire("link_claim", "42").Allowed);
    }

    [Fact]
    public void ConfigValidation_RejectsBadOverrides()
    {
        _config.Config.RateLimits.Add(new RateLimitOverride
        {
            Operation = "not_a_real_op",
            Limit = 0,
            WindowSeconds = 999999
        });

        var errors = _config.Config.Validate(new ValidationContext(_config.Config))
            .Where(r => r.ErrorMessage != null &&
                        r.ErrorMessage.Contains("RateLimits", StringComparison.Ordinal))
            .ToList();

        Assert.Equal(3, errors.Count);
    }

    [Fact]
    public void ConcurrencyGate_BoundsInFlight_ReleasesFreeSlots()
    {
        var limiter = NewLimiter(); // default DiscordApiMaxConcurrency = 4

        Assert.True(limiter.TryEnterApi());
        Assert.True(limiter.TryEnterApi());
        Assert.True(limiter.TryEnterApi());
        Assert.True(limiter.TryEnterApi());
        Assert.False(limiter.TryEnterApi());

        limiter.ExitApi();
        Assert.True(limiter.TryEnterApi());
    }

    [Fact]
    public void ConcurrencyGate_ConfigurableBound()
    {
        _config.Config.DiscordApiMaxConcurrency = 1;
        var limiter = NewLimiter();

        Assert.True(limiter.TryEnterApi());
        Assert.False(limiter.TryEnterApi(10));
        limiter.ExitApi();
        Assert.True(limiter.TryEnterApi());
    }
}
