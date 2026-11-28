using Jellyfin.Database.Implementations.Entities;
using Jellyfin.Plugin.DiscoJelly.Authentication;
using Jellyfin.Plugin.DiscoJelly.Configuration;
using Jellyfin.Plugin.DiscoJelly.Sso;
using MediaBrowser.Controller.Authentication;
using MediaBrowser.Model.Cryptography;
using MediaBrowser.Model.Users;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;

namespace DiscoJelly.Tests;

/// <summary>SSO-aware authentication provider (M2, issue #27).</summary>
public sealed class AuthenticationProviderTests
{
    private static readonly Guid AliceId = Guid.Parse("aaaaaaaa-aaaa-aaaa-aaaa-aaaaaaaaaaaa");

    /// <summary>A parseable stored hash: $fake$ + hex payload.</summary>
    private const string StoredHash = "$fake$deadbeefcafe";

    private static User NewUser(string? password)
    {
        var user = new User(
            "alice",
            "Jellyfin.Server.Implementations.Users.DefaultAuthenticationProvider",
            "Jellyfin.Server.Implementations.Users.DefaultPasswordResetProvider")
        {
            Password = password
        };
        return user;
    }

    private static (DiscoJellyAuthenticationProvider Provider,
        FakeConfigProvider Config,
        FakeCrypto Crypto) Create(
        bool ssoOnlyForLinked,
        LinkEntry? link)
    {
        var config = new FakeConfigProvider();
        config.Config.SsoOnlyForLinked = ssoOnlyForLinked;

        var links = Substitute.For<ILinkStore>();
        links.FindByJellyfinUserAsync(Arg.Any<Guid>(), Arg.Any<CancellationToken>())
            .Returns(link);

        var crypto = new FakeCrypto();

        var provider = new DiscoJellyAuthenticationProvider(
            config, links, crypto,
            NullLogger<DiscoJellyAuthenticationProvider>.Instance);

        return (provider, config, crypto);
    }

    private static LinkEntry Link() => new()
    {
        JellyfinUserId = AliceId,
        DiscordId = "123456789012345678",
        DiscordUsername = "alice",
        OriginalProviderId = null,
        LinkedAt = DateTimeOffset.UtcNow
    };

    // --- posture ---------------------------------------------------------

    [Fact]
    public void Provider_Posture_NameEnabledAndDerivedId()
    {
        var (provider, _, _) = Create(ssoOnlyForLinked: false, link: null);

        Assert.Equal("DiscoJelly SSO", provider.Name);
        Assert.True(provider.IsEnabled);
        Assert.Equal(
            typeof(DiscoJellyAuthenticationProvider).FullName,
            DiscoJellyAuthenticationProvider.ProviderId);
    }

    // --- unlinked users -------------------------------------------------

    [Fact]
    public async Task UnlinkedUser_Throws_SoTheDefaultProviderRuns()
    {
        var (provider, _, _) = Create(ssoOnlyForLinked: false, link: null);

        await Assert.ThrowsAsync<AuthenticationException>(() =>
            provider.Authenticate("alice", "whatever", NewUser(null)));
    }

    [Fact]
    public async Task NullResolvedUser_Throws()
    {
        var (provider, _, _) = Create(ssoOnlyForLinked: false, link: Link());

        await Assert.ThrowsAsync<AuthenticationException>(() =>
            provider.Authenticate("alice", "pw", null));
    }

    [Fact]
    public async Task TwoArgAuthenticate_Throws_NeverResolvesByName()
    {
        var (provider, _, _) = Create(ssoOnlyForLinked: false, link: Link());

        await Assert.ThrowsAsync<AuthenticationException>(() =>
            provider.Authenticate("alice", "pw"));
    }

    // --- SSO-only policy ------------------------------------------------

    [Fact]
    public async Task SsoOnlyForLinked_DeniesPassword_EvenWhenPasswordValid()
    {
        var (provider, _, crypto) = Create(ssoOnlyForLinked: true, link: Link());
        crypto.Accepted.Add("correct-horse");

        await Assert.ThrowsAsync<AuthenticationException>(() =>
            provider.Authenticate("alice", "correct-horse", NewUser(StoredHash)));

        Assert.Equal(0, crypto.VerifyCalls); // denied before any password check
    }

    // --- password fallback ----------------------------------------------

    [Fact]
    public async Task Fallback_ValidPassword_Succeeds()
    {
        var (provider, _, crypto) = Create(ssoOnlyForLinked: false, link: Link());
        crypto.Accepted.Add("correct-horse");

        var result = await provider.Authenticate(
            "alice", "correct-horse", NewUser(StoredHash));

        Assert.Equal("alice", result.Username);
        Assert.Equal("alice", result.DisplayName);
    }

    [Fact]
    public async Task Fallback_WrongPassword_Throws()
    {
        var (provider, _, crypto) = Create(ssoOnlyForLinked: false, link: Link());

        await Assert.ThrowsAsync<AuthenticationException>(() =>
            provider.Authenticate("alice", "wrong", NewUser(StoredHash)));

        Assert.Equal(1, crypto.VerifyCalls); // exactly one verification attempted
    }

    [Fact]
    public async Task Fallback_PasswordlessUser_EmptyPassword_Succeeds_ParityWithStock()
    {
        var (provider, _, _) = Create(ssoOnlyForLinked: false, link: Link());

        var result = await provider.Authenticate("alice", string.Empty, NewUser(null));

        Assert.Equal("alice", result.Username);
    }

    [Fact]
    public async Task Fallback_StoredPasswordButEmptyInput_Throws()
    {
        var (provider, _, _) = Create(ssoOnlyForLinked: false, link: Link());

        await Assert.ThrowsAsync<AuthenticationException>(() =>
            provider.Authenticate("alice", string.Empty, NewUser(StoredHash)));
    }

    [Fact]
    public async Task Fallback_GarbageStoredHash_Throws_WithoutTouchingCrypto()
    {
        var (provider, _, crypto) = Create(ssoOnlyForLinked: false, link: Link());

        await Assert.ThrowsAsync<AuthenticationException>(() =>
            provider.Authenticate("alice", "pw", NewUser("not-a-hash")));

        Assert.Equal(0, crypto.VerifyCalls); // unparseable hash never reaches Verify
    }

    // --- ChangePassword --------------------------------------------------

    [Fact]
    public async Task ChangePassword_ReplacesHash_AndPersists()
    {
        var (provider, _, crypto) = Create(ssoOnlyForLinked: true, link: Link());
        crypto.Accepted.Add("new-secret");
        var user = NewUser(StoredHash);

        await provider.ChangePassword(user, "new-secret");

        Assert.NotNull(user.Password);
        Assert.StartsWith("$fake$", user.Password, StringComparison.Ordinal);
        Assert.True(crypto.Verify(PasswordHash.Parse(user.Password!), "new-secret"));
    }

    [Fact]
    public async Task ChangePassword_EmptyNewPassword_ClearsStoredHash()
    {
        var (provider, _, _) = Create(ssoOnlyForLinked: false, link: Link());
        var user = NewUser(StoredHash);

        await provider.ChangePassword(user, string.Empty);

        Assert.Null(user.Password);
    }
}
