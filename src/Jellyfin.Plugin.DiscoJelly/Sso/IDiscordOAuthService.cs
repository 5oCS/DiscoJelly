namespace Jellyfin.Plugin.DiscoJelly.Sso;

/// <summary>
/// Discord OAuth2 HTTP surface used by DiscoJelly SSO (M2, issue #25).
/// Abstracted so unit tests can fake the boundary without sockets.
/// </summary>
public interface IDiscordOAuthService
{
    /// <summary>
    /// Builds the authorization URL the browser is redirected to
    /// (<c>https://discord.com/oauth2/authorize</c> with PKCE parameters).
    /// </summary>
    /// <param name="state">The state value minted by the state store.</param>
    /// <param name="codeChallenge">S256 PKCE challenge.</param>
    /// <param name="redirectUri">Exact redirect URI registered on the Discord application.</param>
    /// <param name="scopes">OAuth scopes to request (e.g. identify email guilds).</param>
    string BuildAuthorizeUrl(
        string state,
        string codeChallenge,
        string redirectUri,
        IReadOnlyList<string> scopes);

    /// <summary>
    /// Exchanges an authorization code for tokens
    /// (<c>POST /oauth2/token</c>, form-urlencoded only).
    /// Throws <see cref="DiscordOAuthException"/> on a non-success response.
    /// </summary>
    Task<DiscordTokenResponse> ExchangeCodeAsync(
        string code,
        string codeVerifier,
        string redirectUri,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Fetches the authenticated Discord user (<c>GET /users/@me</c>).
    /// Throws <see cref="DiscordOAuthException"/> on failure.
    /// </summary>
    Task<DiscordUser> GetUserAsync(
        string accessToken,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Fetches the caller's guild role IDs using the <b>bot</b> token
    /// (<c>GET /guilds/{guildId}/members/{userId}</c>). Throws
    /// <see cref="DiscordOAuthException"/> when Discord rejects the call
    /// (missing scope, bot not in guild, bad token).
    /// </summary>
    Task<IReadOnlyList<string>> GetMemberRolesAsync(
        string botToken,
        string guildId,
        string userId,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Refreshes a presence grant (<c>POST /oauth2/token</c> with
    /// <c>grant_type=refresh_token</c>, M3.7/#37). Discord rotates the
    /// refresh token on every refresh. Throws
    /// <see cref="DiscordOAuthException"/> — callers treat
    /// <c>invalid_grant</c> (status 400) as a dead link.
    /// </summary>
    /// <param name="refreshToken">The stored refresh token.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>The new token pair.</returns>
    Task<DiscordTokenResponse> RefreshTokenAsync(
        string refreshToken,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Best-effort revocation of a token (<c>POST /oauth2/token/revoke</c>).
    /// Returns true when Discord accepted the revocation; false on any
    /// failure — callers never treat this as fatal.
    /// </summary>
    /// <param name="token">Token to revoke.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>Whether the revocation was accepted.</returns>
    Task<bool> RevokeAsync(
        string token,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Cheap liveness probe of the bot token (<c>GET /users/@me</c> with
    /// the Bot authorization scheme) for the admin health endpoint.
    /// Returns <c>null</c> on success or an error description.
    /// </summary>
    Task<string?> PingBotAsync(
        string botToken,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Checks whether the bot is a member of the guild
    /// (<c>GET /guilds/{guildId}</c> with the Bot scheme). Returns
    /// <c>false</c> on 404; throws <see cref="DiscordOAuthException"/> for
    /// other failures.
    /// </summary>
    Task<bool> IsBotInGuildAsync(
        string botToken,
        string guildId,
        CancellationToken cancellationToken = default);
}

/// <summary>
/// Raised for any Discord-side HTTP failure so callers can map it to a
/// clean user-facing error without leaking response bodies.
/// </summary>
public sealed class DiscordOAuthException : Exception
{
    /// <summary>Initializes a new instance of the <see cref="DiscordOAuthException"/> class.</summary>
    public DiscordOAuthException(string message)
        : base(message)
    {
    }

    /// <summary>Initializes a new instance of the <see cref="DiscordOAuthException"/> class.</summary>
    public DiscordOAuthException(string message, Exception innerException)
        : base(message, innerException)
    {
    }

    /// <summary>HTTP status Discord returned, when available.</summary>
    public int? StatusCode { get; init; }
}
