using Jellyfin.Plugin.DiscoJelly.Sso;
using Microsoft.Extensions.Logging.Abstractions;

namespace DiscoJelly.Tests;

/// <summary>Single-use TTL stores for the SSO browser flow (M2, issues #24/#26/#30).</summary>
public sealed class SsoStoresTests
{
    private static readonly SsoDeviceInfo Device =
        new("Jellyfin Web", "12.0.0.0", "device-1", "Browser");

    // --- OAuthStateStore -------------------------------------------------

    [Fact]
    public void StateStore_CreateThenConsume_RoundTrips()
    {
        var store = new OAuthStateStore(NullLogger<OAuthStateStore>.Instance);
        var entry = store.Create(Device);

        var consumed = store.Consume(entry.State);

        Assert.NotNull(consumed);
        Assert.Equal(entry.CodeVerifier, consumed.CodeVerifier);
        Assert.Equal("device-1", consumed.Device.DeviceId);
    }

    [Fact]
    public void StateStore_Consume_IsSingleUse()
    {
        var store = new OAuthStateStore(NullLogger<OAuthStateStore>.Instance);
        var entry = store.Create(Device);

        Assert.NotNull(store.Consume(entry.State));
        Assert.Null(store.Consume(entry.State)); // replay rejected
        Assert.Equal(0, store.Count);
    }

    [Fact]
    public void StateStore_UnknownOrEmptyState_Rejected()
    {
        var store = new OAuthStateStore(NullLogger<OAuthStateStore>.Instance);
        store.Create(Device);

        Assert.Null(store.Consume("not-a-state"));
        Assert.Null(store.Consume(null));
        Assert.Null(store.Consume(string.Empty));
    }

    [Fact]
    public void StateStore_ExpiredState_Rejected()
    {
        var clock = new FakeClock(new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero));
        var store = new OAuthStateStore(NullLogger<OAuthStateStore>.Instance, clock);
        var entry = store.Create(Device);

        clock.Advance(OAuthStateStore.Ttl + TimeSpan.FromSeconds(1));

        Assert.Null(store.Consume(entry.State));
    }

    [Fact]
    public void StateStore_BoundedCapacity_EvictsOldest()
    {
        var store = new OAuthStateStore(
            NullLogger<OAuthStateStore>.Instance, maxEntries: 4);
        var states = new List<string>();
        for (var i = 0; i < 8; i++)
        {
            states.Add(store.Create(Device).State);
        }

        Assert.True(store.Count <= 4, $"expected <= 4 entries, got {store.Count}");

        // The newest state is still valid.
        Assert.NotNull(store.Consume(states[^1]));
    }

    // --- SsoHandoffStore -------------------------------------------------

    [Fact]
    public void HandoffStore_PutThenTake_ReturnsResultOnce()
    {
        var store = new SsoHandoffStore();
        var userId = Guid.NewGuid();
        var nonce = store.Put(new PendingHandoff
        {
            Nonce = "fixed-nonce",
            AccessToken = "access-token-value",
            UserId = userId,
            Username = "alice",
            ServerId = "server-1",
            CreatedAt = DateTimeOffset.UtcNow
        });

        Assert.Equal("fixed-nonce", nonce);
        var taken = store.Take(nonce);

        Assert.NotNull(taken);
        Assert.Equal("access-token-value", taken.AccessToken);
        Assert.Equal(userId, taken.UserId);
        Assert.Null(store.Take(nonce)); // one-time
    }

    [Fact]
    public void HandoffStore_UnknownNonce_ReturnsNull()
    {
        var store = new SsoHandoffStore();
        Assert.Null(store.Take("nope"));
        Assert.Null(store.Take(null));
        Assert.Null(store.Take(string.Empty));
    }

    [Fact]
    public void HandoffStore_ExpiredNonce_Rejected()
    {
        var clock = new FakeClock(new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero));
        var store = new SsoHandoffStore(clock);
        var nonce = store.Put(new PendingHandoff
        {
            Nonce = "n1",
            AccessToken = "t",
            UserId = Guid.NewGuid(),
            Username = "alice",
            ServerId = "s",
            CreatedAt = clock.GetUtcNow()
        });

        clock.Advance(SsoHandoffStore.Ttl + TimeSpan.FromSeconds(1));

        Assert.Null(store.Take(nonce));
    }

}

/// <summary>
/// Namespace-level fake clock (TimeProvider) shared by test fixtures that
/// need deterministic time.
/// </summary>
public sealed class FakeClock : TimeProvider
{
    private DateTimeOffset _now;

    public FakeClock(DateTimeOffset start) => _now = start;

    public void Advance(TimeSpan by) => _now += by;

    public override DateTimeOffset GetUtcNow() => _now;
}
