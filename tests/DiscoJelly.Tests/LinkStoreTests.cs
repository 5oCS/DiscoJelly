using Jellyfin.Plugin.DiscoJelly.Sso;
using Microsoft.Extensions.Logging.Abstractions;

namespace DiscoJelly.Tests;

/// <summary>Persisted Jellyfin ↔ Discord link store (M2, issues #26/#27).</summary>
public sealed class LinkStoreTests : IDisposable
{
    private readonly string _dir = Path.Combine(
        Path.GetTempPath(), "discojelly-links-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_dir))
            {
                Directory.Delete(_dir, recursive: true);
            }
        }
        catch (IOException)
        {
            // best-effort cleanup
        }
    }

    private LinkStore Create() => new(NullLogger<LinkStore>.Instance, () => _dir);

    [Fact]
    public async Task Link_Find_RoundTrips_ByBothIdentities()
    {
        var store = Create();
        var jellyfinId = Guid.NewGuid();

        var entry = await store.LinkAsync(jellyfinId, "1234567890", "malachi", "Original.Provider");

        Assert.Equal(jellyfinId, entry.JellyfinUserId);
        Assert.Equal("1234567890", entry.DiscordId);

        var byJellyfin = await store.FindByJellyfinUserAsync(jellyfinId);
        var byDiscord = await store.FindByDiscordUserAsync("1234567890");

        Assert.NotNull(byJellyfin);
        Assert.NotNull(byDiscord);
        Assert.Equal(entry.DiscordUsername, byJellyfin.DiscordUsername);
        Assert.Equal(jellyfinId, byDiscord.JellyfinUserId);
    }

    [Fact]
    public async Task UnlinkedUsers_ReturnNull()
    {
        var store = Create();

        Assert.Null(await store.FindByJellyfinUserAsync(Guid.NewGuid()));
        Assert.Null(await store.FindByDiscordUserAsync("nope"));
    }

    [Fact]
    public async Task Relink_KeepsOriginalProviderId_FromFirstLink()
    {
        var store = Create();
        var jellyfinId = Guid.NewGuid();

        await store.LinkAsync(jellyfinId, "111", "alice", "Original.Provider");
        await store.LinkAsync(jellyfinId, "222", "alice-renamed", null);

        var entry = await store.FindByJellyfinUserAsync(jellyfinId);

        Assert.NotNull(entry);
        Assert.Equal("222", entry.DiscordId); // identity updated
        Assert.Equal("Original.Provider", entry.OriginalProviderId); // takeover baseline preserved
    }

    [Fact]
    public async Task Entries_Persist_AcrossInstances()
    {
        var jellyfinId = Guid.NewGuid();
        var first = Create();
        await first.LinkAsync(jellyfinId, "999", "bob", null);

        var second = Create(); // same directory, fresh instance

        var entry = await second.FindByDiscordUserAsync("999");
        Assert.NotNull(entry);
        Assert.Equal(jellyfinId, entry.JellyfinUserId);
    }

    [Fact]
    public async Task CorruptStoreFile_FailsSafe_ToEmpty()
    {
        Directory.CreateDirectory(_dir);
        await File.WriteAllTextAsync(
            Path.Combine(_dir, "sso-links.json"), "{ this is not json");

        var store = Create();

        Assert.Null(await store.FindByDiscordUserAsync("1"));
        Assert.Empty(await store.GetAllAsync());

        // And it remains writable afterwards.
        await store.LinkAsync(Guid.NewGuid(), "1", "x", null);
        Assert.Single(await store.GetAllAsync());
    }

    [Fact]
    public async Task Unlink_RemovesOnly_TheTarget()
    {
        var store = Create();
        var a = Guid.NewGuid();
        var b = Guid.NewGuid();
        await store.LinkAsync(a, "1", "a", null);
        await store.LinkAsync(b, "2", "b", null);

        await store.UnlinkAsync(a);

        Assert.Null(await store.FindByJellyfinUserAsync(a));
        Assert.NotNull(await store.FindByJellyfinUserAsync(b));
    }

    [Fact]
    public async Task GetAll_ReturnsASnapshot_OfAllLinks()
    {
        var store = Create();
        for (var i = 0; i < 5; i++)
        {
            await store.LinkAsync(Guid.NewGuid(), i.ToString(System.Globalization.CultureInfo.InvariantCulture), "u" + i, null);
        }

        var all = await store.GetAllAsync();

        Assert.Equal(5, all.Count);
    }
}
