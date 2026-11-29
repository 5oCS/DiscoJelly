using Jellyfin.Plugin.DiscoJelly.Presence;

namespace DiscoJelly.Tests;

/// <summary>
/// Presence link store: round-trip, one-to-one uniqueness in both
/// directions, index, and lifecycle events (issue #37).
/// </summary>
public sealed class PresenceLinkStoreTests
{
    private static PresenceLink Link(
        Guid? jf = null,
        string discord = "111",
        string? access = "at")
        => new()
        {
            JellyfinUserId = jf ?? Guid.NewGuid(),
            DiscordUserId = discord,
            DiscordTag = "user#0001",
            AccessToken = access,
            RefreshToken = "rt",
            GrantedAt = DateTimeOffset.UtcNow,
            ExpiresAt = DateTimeOffset.UtcNow.AddDays(7),
            LinkedAt = DateTimeOffset.UtcNow,
        };

    private static (PresenceLinkStore Store, FakeSecretStore Secrets) Create()
    {
        var secrets = new FakeSecretStore();
        return (new PresenceLinkStore(secrets), secrets);
    }

    [Fact]
    public async Task RoundTrip_PreservesGrantAndIndex()
    {
        var (store, _) = Create();
        var link = Link();

        await store.SetAsync(link);
        var loaded = await store.GetAsync(link.JellyfinUserId);
        var byDiscord = await store.GetByDiscordAsync(link.DiscordUserId);

        Assert.NotNull(loaded);
        Assert.Equal(link.DiscordUserId, loaded!.DiscordUserId);
        Assert.Equal("at", loaded.AccessToken);
        Assert.Equal(link.JellyfinUserId, byDiscord!.JellyfinUserId);
        Assert.Equal(link.DiscordUserId, byDiscord.DiscordUserId);
    }

    [Fact]
    public async Task TokenValues_NeverReturnedByListSnapshot()
    {
        var (store, _) = Create();
        await store.SetAsync(Link());

        var all = await store.ListAsync();

        Assert.Single(all);
        // ListAsync is an admin count surface — it carries identities only,
        // never grants.
        Assert.Null(all[0].AccessToken);
        Assert.Null(all[0].RefreshToken);
    }

    [Fact]
    public async Task OneDiscordAccount_TwoJellyfinUsers_ReplacesTheOlderLink()
    {
        var (store, _) = Create();
        var first = Link(discord: "42");
        var second = Link(discord: "42");

        var unlinked = new List<Guid>();
        store.Unlinked += unlinked.Add;

        await store.SetAsync(first);
        await store.SetAsync(second);

        Assert.Null(await store.GetAsync(first.JellyfinUserId));
        Assert.NotNull(await store.GetAsync(second.JellyfinUserId));
        Assert.Equal(second.JellyfinUserId, (await store.GetByDiscordAsync("42"))!.JellyfinUserId);
        Assert.Equal(new[] { first.JellyfinUserId }, unlinked);
    }

    [Fact]
    public async Task OneJellyfinUser_RelinkToDifferentDiscord_ReplacesAndUnlinks()
    {
        var (store, _) = Create();
        var jf = Guid.NewGuid();
        await store.SetAsync(Link(jf, discord: "111"));
        await store.SetAsync(Link(jf, discord: "222"));

        Assert.Null(await store.GetByDiscordAsync("111"));
        var loaded = await store.GetAsync(jf);
        Assert.Equal("222", loaded!.DiscordUserId);
        Assert.Single(await store.ListAsync());
    }

    [Fact]
    public async Task Delete_RemovesBothSides_AndFiresUnlinked()
    {
        var (store, _) = Create();
        var link = Link();
        await store.SetAsync(link);

        var unlinked = new List<Guid>();
        store.Unlinked += unlinked.Add;

        var removed = await store.DeleteAsync(link.JellyfinUserId);

        Assert.True(removed);
        Assert.Null(await store.GetAsync(link.JellyfinUserId));
        Assert.Null(await store.GetByDiscordAsync(link.DiscordUserId));
        Assert.Equal(new[] { link.JellyfinUserId }, unlinked);
        Assert.Empty(await store.ListAsync());
    }

    [Fact]
    public async Task Delete_Missing_ReturnsFalse_NoEvent()
    {
        var (store, _) = Create();
        var fired = false;
        store.Unlinked += _ => fired = true;

        var removed = await store.DeleteAsync(Guid.NewGuid());

        Assert.False(removed);
        Assert.False(fired);
    }

    [Fact]
    public async Task Set_FiresLinkedEvent()
    {
        var (store, _) = Create();
        var link = Link();
        var linked = new List<Guid>();
        store.Linked += linked.Add;

        await store.SetAsync(link);

        Assert.Equal(new[] { link.JellyfinUserId }, linked);
    }

    [Fact]
    public async Task Values_AreSecretStoreJson_NotPlaintextTokens()
    {
        var (store, secrets) = Create();
        var link = Link();

        await store.SetAsync(link);

        var raw = await secrets.GetAsync($"presence:{link.JellyfinUserId:N}");
        Assert.NotNull(raw);
        // Stored as JSON (encrypted at rest by the real store); the raw
        // string must at least be a serialized record, not the bare token.
        Assert.Contains("DiscordUserId", raw!, StringComparison.Ordinal);
    }
}
