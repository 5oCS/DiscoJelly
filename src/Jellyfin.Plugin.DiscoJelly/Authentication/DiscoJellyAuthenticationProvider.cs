using Jellyfin.Database.Implementations.Entities;
using Jellyfin.Plugin.DiscoJelly.Configuration;
using MediaBrowser.Controller.Authentication;
using Jellyfin.Plugin.DiscoJelly.Sso;
using MediaBrowser.Model.Cryptography;
using MediaBrowser.Model.Users;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.DiscoJelly.Authentication;

/// <summary>
/// Jellyfin authentication provider for SSO-linked users (M2, issue #27).
///
/// Behavior contract (docs/research/sso-behavior.md §6):
/// <list type="bullet">
/// <item>Never authenticates on its own initiative: an unlinked user makes
/// it throw, so the chain falls through to the default password
/// provider.</item>
/// <item>Linked users with <c>SsoOnlyForLinked</c> enabled are DENIED
/// password sign-in here — that is the whole point of the takeover flag
/// (the controller flips <c>User.AuthenticationProviderId</c> to this
/// provider when the policy applies).</item>
/// <item>With password fallback enabled, it validates the password exactly
/// the way Jellyfin's default provider does (PBKDF2 hash + ICryptoVerify,
/// passwordless users allowed only when no password is set) so behavior
/// is indistinguishable from stock Jellyfin.</item>
/// <item>Failure = throw <see cref="AuthenticationException"/> (the
/// UserManager treats that as "this provider says no" and moves on).</item>
/// </list>
/// </summary>
public class DiscoJellyAuthenticationProvider : IAuthenticationProvider, IRequiresResolvedUser
{
    /// <summary>
    /// The provider ID written to <c>User.AuthenticationProviderId</c>.
    /// Jellyfin compares it against <c>GetType().FullName</c>, so this is
    /// derived from the type itself and can never drift.
    /// </summary>
    public static readonly string ProviderId =
        typeof(DiscoJellyAuthenticationProvider).FullName
            ?? "Jellyfin.Plugin.DiscoJelly.Authentication.DiscoJellyAuthenticationProvider";

    private readonly IPluginConfigProvider _config;
    private readonly ILinkStore _links;
    private readonly ICryptoProvider _crypto;
    private readonly ILogger<DiscoJellyAuthenticationProvider> _logger;

    // NOTE: deliberately NO IUserManager dependency. Jellyfin resolves
    // IEnumerable<IAuthenticationProvider> while building UserManager, so a
    // constructor edge back to IUserManager is a hard DI cycle (server
    // refuses to start — caught by the M2 container test). Jellyfin's own
    // ChangePassword flow persists the entity itself after the provider
    // mutates it, so the provider never needs to save.
    /// <summary>Initializes a new instance of the <see cref="DiscoJellyAuthenticationProvider"/> class.</summary>
    public DiscoJellyAuthenticationProvider(
        IPluginConfigProvider config,
        ILinkStore links,
        ICryptoProvider crypto,
        ILogger<DiscoJellyAuthenticationProvider> logger)
    {
        ArgumentNullException.ThrowIfNull(config);
        ArgumentNullException.ThrowIfNull(links);
        ArgumentNullException.ThrowIfNull(crypto);
        ArgumentNullException.ThrowIfNull(logger);
        _config = config;
        _links = links;
        _crypto = crypto;
        _logger = logger;
    }

    /// <inheritdoc />
    public string Name => "DiscoJelly SSO";

    /// <inheritdoc />
    public bool IsEnabled => true;

    /// <inheritdoc />
    public Task<ProviderAuthenticationResult> Authenticate(string username, string password)
    {
        // The UserManager calls this variant only for providers that do not
        // implement IRequiresResolvedUser; we do, so this is unreachable
        // through normal login — fail closed anyway.
        throw new AuthenticationException("DiscoJelly requires a resolved user.");
    }

    /// <inheritdoc />
    public async Task<ProviderAuthenticationResult> Authenticate(
        string username,
        string password,
        User? resolvedUser)
    {
        ArgumentNullException.ThrowIfNull(username);

        if (resolvedUser is null)
        {
            // No resolved user means no link to check against.
            throw new AuthenticationException("DiscoJelly cannot resolve the user.");
        }

        var link = await _links.FindByJellyfinUserAsync(resolvedUser.Id).ConfigureAwait(false);
        if (link is null)
        {
            // Unlinked user: let the default provider handle the password.
            throw new AuthenticationException("User is not linked to Discord.");
        }

        if (_config.Current.SsoOnlyForLinked)
        {
            _logger.LogDebug(
                "Denied password sign-in for linked user {User}: SSO-only policy is active.",
                resolvedUser.Username);
            throw new AuthenticationException("This account signs in with Discord SSO only.");
        }

        // Password fallback: replicate stock Jellyfin semantics exactly.
        if (string.IsNullOrEmpty(password))
        {
            if (resolvedUser.Password is null || string.IsNullOrEmpty(resolvedUser.Password))
            {
                return Success(username, resolvedUser);
            }

            throw new AuthenticationException("Password required.");
        }

        if (resolvedUser.Password is null || string.IsNullOrEmpty(resolvedUser.Password))
        {
            throw new AuthenticationException("Password set but none stored.");
        }

        PasswordHash hash;
        try
        {
            hash = PasswordHash.Parse(resolvedUser.Password);
        }
        catch (Exception ex) when (ex is FormatException or ArgumentException)
        {
            throw new AuthenticationException("Stored password hash is invalid.");
        }

        if (!_crypto.Verify(hash, password))
        {
            throw new AuthenticationException("Password is incorrect.");
        }

        return Success(username, resolvedUser);
    }

    /// <inheritdoc />
    public Task ChangePassword(User user, string newPassword)
    {
        ArgumentNullException.ThrowIfNull(user);

        // Same as Jellyfin's default provider: replace the stored hash.
        // UserManager.ChangePassword saves the entity right after this call
        // (dbContext.SaveChangesAsync), so no persistence happens here.
        user.Password = string.IsNullOrEmpty(newPassword)
            ? null
            : _crypto.CreatePasswordHash(newPassword).ToString();
        return Task.CompletedTask;
    }

    private static ProviderAuthenticationResult Success(string username, User user) => new()
    {
        Username = username,
        DisplayName = user.Username
    };
}
