using Jellyfin.Plugin.DiscoJelly.Presence;

namespace DiscoJelly.Tests;

/// <summary>Poster URL resolution, validation, and cache TTL (#35).</summary>
public sealed class ArtworkResolverTests
{
    private static readonly DateTimeOffset Now = DateTimeOffset.FromUnixTimeSeconds(1_800_000_000);

    private static (ArtworkResolver Resolver, FakeConfigProvider Config) Create()
    {
        var config = new FakeConfigProvider();
        return (new ArtworkResolver(config), config);
    }

    [Fact]
    public void PublicUrl_BuildsTokenlessItemImageUrl()
    {
        var (resolver, config) = Create();
        config.Config.PresencePublicUrl = "https://media.example.org/jellyfin";

        var uri = resolver.Resolve(Guid.NewGuid(), Now);

        Assert.NotNull(uri);
        Assert.StartsWith("https://media.example.org/jellyfin/Items/", uri!.ToString(), StringComparison.Ordinal);
        Assert.EndsWith("/Images/Primary?fillHeight=512&quality=90", uri.ToString(), StringComparison.Ordinal);
        Assert.DoesNotContain("api_key", uri.ToString(), StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("token", uri.ToString(), StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void LoopbackPublicUrl_Rejected_FallsBackToConfiguredImage()
    {
        var (resolver, config) = Create();
        config.Config.PresencePublicUrl = "http://localhost:8096";
        config.Config.PresenceFallbackImage = "https://cdn.example.org/fallback.png";

        var uri = resolver.Resolve(Guid.NewGuid(), Now);

        Assert.Equal("https://cdn.example.org/fallback.png", uri!.ToString());
    }

    [Fact]
    public void NoConfig_ReturnsNull()
    {
        var (resolver, _) = Create();

        Assert.Null(resolver.Resolve(Guid.NewGuid(), Now));
    }

    [Fact]
    public void EmptyItemId_ReturnsNull()
    {
        var (resolver, config) = Create();
        config.Config.PresencePublicUrl = "https://media.example.org";

        Assert.Null(resolver.Resolve(Guid.Empty, Now));
    }

    [Fact]
    public void Results_AreCachedForTenMinutes()
    {
        var (resolver, config) = Create();
        config.Config.PresencePublicUrl = "https://media.example.org";
        var itemId = Guid.NewGuid();

        var first = resolver.Resolve(itemId, Now);
        var second = resolver.Resolve(itemId, Now.AddMinutes(9));

        Assert.Equal(first, second);

        // Past the TTL the entry is recomputed (config may have changed).
        var third = resolver.Resolve(itemId, Now.AddMinutes(11));
        Assert.Equal(first, third); // same URL, but recomputed without error
    }

    [Fact]
    public void Invalidate_DropsCache()
    {
        var (resolver, config) = Create();
        config.Config.PresencePublicUrl = "https://media.example.org";
        var itemId = Guid.NewGuid();

        _ = resolver.Resolve(itemId, Now);
        config.Config.PresencePublicUrl = "https://other.example.org";
        resolver.Invalidate();

        var uri = resolver.Resolve(itemId, Now);

        Assert.StartsWith("https://other.example.org/", uri!.ToString(), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("https://media.example.org/jf", true)]
    [InlineData("http://media.example.org", true)]
    [InlineData("http://localhost:8096", false)]
    [InlineData("http://127.0.0.1:8096", false)]
    [InlineData("http://[::1]:8096", false)]
    [InlineData("ftp://media.example.org", false)]
    [InlineData("", false)]
    [InlineData(null, false)]
    [InlineData("not a url", false)]
    public void IsValidPublicUrl_Gate(string? url, bool expected)
    {
        Assert.Equal(expected, ArtworkResolver.IsValidPublicUrl(url));
    }
}
