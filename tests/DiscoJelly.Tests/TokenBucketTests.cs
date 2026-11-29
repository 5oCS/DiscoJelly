using Jellyfin.Plugin.DiscoJelly.Presence;

namespace DiscoJelly.Tests;

/// <summary>5-per-20s token bucket with injected clock (#36).</summary>
public sealed class TokenBucketTests
{
    [Fact]
    public void GrantsCapacity_ThenRefuses()
    {
        var now = DateTimeOffset.FromUnixTimeSeconds(1_800_000_000);
        var bucket = new TokenBucket(5, TimeSpan.FromSeconds(20), () => now);

        for (var i = 0; i < 5; i++)
        {
            Assert.True(bucket.TryTake(), $"token {i} should be granted");
        }

        Assert.False(bucket.TryTake());
    }

    [Fact]
    public void Refills_AfterWindowSlides()
    {
        var now = DateTimeOffset.FromUnixTimeSeconds(1_800_000_000);
        var bucket = new TokenBucket(5, TimeSpan.FromSeconds(20), () => now);

        for (var i = 0; i < 5; i++)
        {
            Assert.True(bucket.TryTake());
        }

        Assert.False(bucket.TryTake());

        // Slide the window: 20s later the window restarts with full capacity.
        now = now.AddSeconds(21);

        for (var i = 0; i < 5; i++)
        {
            Assert.True(bucket.TryTake(), $"refilled token {i}");
        }

        Assert.False(bucket.TryTake());
    }

    [Fact]
    public void MidWindow_ConsumedTokensStayConsumed()
    {
        var now = DateTimeOffset.FromUnixTimeSeconds(1_800_000_000);
        var bucket = new TokenBucket(5, TimeSpan.FromSeconds(20), () => now);

        Assert.True(bucket.TryTake());
        Assert.True(bucket.TryTake());
        now = now.AddSeconds(10); // still the same window

        Assert.True(bucket.TryTake());
        Assert.True(bucket.TryTake());
        Assert.True(bucket.TryTake());
        Assert.False(bucket.TryTake());
    }
}
