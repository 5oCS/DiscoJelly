using Jellyfin.Plugin.DiscoJelly.Presence;

namespace DiscoJelly.Tests;

/// <summary>Presence OAuth state store: single-use + five-minute TTL (#37).</summary>
public sealed class PresenceStateStoreTests
{
    [Fact]
    public void Consume_ReturnsEntryOnce()
    {
        var store = new PresenceOAuthStateStore();
        var jf = Guid.NewGuid();
        store.Create("abc", jf, "verifier");

        var first = store.Consume("abc");
        var second = store.Consume("abc");

        Assert.NotNull(first);
        Assert.Equal(jf, first!.Value.JellyfinUserId);
        Assert.Equal("verifier", first.Value.CodeVerifier);
        Assert.Null(second); // single-use
    }

    [Fact]
    public void Consume_UnknownOrNull_IsNull()
    {
        var store = new PresenceOAuthStateStore();

        Assert.Null(store.Consume("nope"));
        Assert.Null(store.Consume(null));
        Assert.Null(store.Consume(string.Empty));
    }

    [Fact]
    public void Consume_Expired_IsNull()
    {
        var now = DateTimeOffset.FromUnixTimeSeconds(1_800_000_000);
        var store = new PresenceOAuthStateStore(() => now);
        store.Create("abc", Guid.NewGuid(), "v");

        now = now.AddMinutes(6);

        Assert.Null(store.Consume("abc"));
    }

    [Fact]
    public void Consume_Fresh_IsNotNull()
    {
        var now = DateTimeOffset.FromUnixTimeSeconds(1_800_000_000);
        var store = new PresenceOAuthStateStore(() => now);
        store.Create("abc", Guid.NewGuid(), "v");

        now = now.AddMinutes(4);

        Assert.NotNull(store.Consume("abc"));
    }
}
