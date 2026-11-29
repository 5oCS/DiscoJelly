using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Jellyfin.Plugin.DiscoJelly.Configuration;
using Jellyfin.Plugin.DiscoJelly.Security;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.DiscoJelly.Sso;

/// <summary>
/// Discord OAuth2 client (M2, issue #25). Talks to
/// <c>discord.com/api</c> only; the client ID comes from plugin
/// configuration and the client secret from the encrypted
/// <see cref="ISecretStore"/> — neither is ever logged.
/// </summary>
public sealed class DiscordOAuthService : IDiscordOAuthService
{
    /// <summary>SecretStore name for the OAuth client secret.</summary>
    public const string SecretName = "discord-oauth-client-secret";

    internal const string AuthorizeEndpoint = "https://discord.com/oauth2/authorize";
    internal const string ApiBase = "https://discord.com/api";

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        // Discord uses snake_case; JsonPropertyName attributes match exactly,
        // so Default is fine — PropertyNameCaseInsensitive guards against
        // minor upstream casing drift.
        PropertyNameCaseInsensitive = true
    };

    private readonly HttpClient _http;
    private readonly IPluginConfigProvider _config;
    private readonly ISecretStore _secrets;
    private readonly ILogger<DiscordOAuthService> _logger;

    /// <summary>Initializes a new instance of the <see cref="DiscordOAuthService"/> class.</summary>
    public DiscordOAuthService(
        HttpClient http,
        IPluginConfigProvider config,
        ISecretStore secrets,
        ILogger<DiscordOAuthService> logger)
    {
        ArgumentNullException.ThrowIfNull(http);
        ArgumentNullException.ThrowIfNull(config);
        ArgumentNullException.ThrowIfNull(secrets);
        ArgumentNullException.ThrowIfNull(logger);
        _http = http;
        _config = config;
        _secrets = secrets;
        _logger = logger;
    }

    /// <inheritdoc />
    public string BuildAuthorizeUrl(
        string state,
        string codeChallenge,
        string redirectUri,
        IReadOnlyList<string> scopes)
    {
        ArgumentException.ThrowIfNullOrEmpty(state);
        ArgumentException.ThrowIfNullOrEmpty(codeChallenge);
        ArgumentException.ThrowIfNullOrEmpty(redirectUri);
        ArgumentNullException.ThrowIfNull(scopes);
        if (scopes.Count == 0)
        {
            throw new ArgumentException("At least one scope is required.", nameof(scopes));
        }

        var clientId = _config.Current.ApplicationId;
        if (string.IsNullOrWhiteSpace(clientId))
        {
            throw new InvalidOperationException(
                "Discord application ID is not configured (DiscoJelly SSO settings).");
        }

        var query = new StringBuilder();
        query.Append("response_type=code");
        query.Append("&client_id=").Append(Uri.EscapeDataString(clientId));
        query.Append("&redirect_uri=").Append(Uri.EscapeDataString(redirectUri));
        query.Append("&scope=").Append(Uri.EscapeDataString(string.Join(' ', scopes)));
        query.Append("&state=").Append(Uri.EscapeDataString(state));
        query.Append("&code_challenge=").Append(Uri.EscapeDataString(codeChallenge));
        query.Append("&code_challenge_method=S256");
        return AuthorizeEndpoint + "?" + query;
    }

    /// <inheritdoc />
    public async Task<DiscordTokenResponse> ExchangeCodeAsync(
        string code,
        string codeVerifier,
        string redirectUri,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrEmpty(code);
        ArgumentException.ThrowIfNullOrEmpty(codeVerifier);
        ArgumentException.ThrowIfNullOrEmpty(redirectUri);

        var clientId = _config.Current.ApplicationId;
        var clientSecret = await _secrets.GetAsync(SecretName, cancellationToken).ConfigureAwait(false);
        if (string.IsNullOrWhiteSpace(clientId) || string.IsNullOrWhiteSpace(clientSecret))
        {
            throw new InvalidOperationException(
                "Discord OAuth client ID/secret is not configured.");
        }

        using var request = new HttpRequestMessage(HttpMethod.Post, ApiBase + "/oauth2/token");
        request.Headers.TryAddWithoutValidation("User-Agent", UserAgent);

        // Discord accepts form-urlencoded ONLY — a JSON body is rejected.
        var form = new List<KeyValuePair<string, string>>
        {
            new("grant_type", "authorization_code"),
            new("code", code),
            new("redirect_uri", redirectUri),
            new("client_id", clientId),
            new("client_secret", clientSecret),
            new("code_verifier", codeVerifier)
        };
        request.Content = new FormUrlEncodedContent(form);

        using var response = await _http.SendAsync(request, cancellationToken).ConfigureAwait(false);
        var body = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode)
        {
            _logger.LogWarning(
                "Discord token exchange failed with status {Status} (error body not logged).",
                (int)response.StatusCode);
            throw new DiscordOAuthException(
                $"Discord token exchange failed with status {(int)response.StatusCode}.")
            {
                StatusCode = (int)response.StatusCode
            };
        }

        DiscordTokenResponse? token;
        try
        {
            token = JsonSerializer.Deserialize<DiscordTokenResponse>(body, JsonOptions);
        }
        catch (JsonException ex)
        {
            // A malformed success body is a Discord-side fault, not a
            // programmer error — surface it as an SSO failure.
            throw new DiscordOAuthException("Discord token response was empty or malformed.", ex);
        }

        if (token is null || string.IsNullOrEmpty(token.AccessToken))
        {
            throw new DiscordOAuthException("Discord token response was empty or malformed.");
        }

        return token;
    }

    /// <inheritdoc />
    public async Task<DiscordTokenResponse> RefreshTokenAsync(
        string refreshToken,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrEmpty(refreshToken);

        var clientId = _config.Current.ApplicationId;
        var clientSecret = await _secrets.GetAsync(SecretName, cancellationToken).ConfigureAwait(false);
        if (string.IsNullOrWhiteSpace(clientId) || string.IsNullOrWhiteSpace(clientSecret))
        {
            throw new InvalidOperationException(
                "Discord OAuth client ID/secret is not configured.");
        }

        using var request = new HttpRequestMessage(HttpMethod.Post, ApiBase + "/oauth2/token");
        request.Headers.TryAddWithoutValidation("User-Agent", UserAgent);
        var form = new List<KeyValuePair<string, string>>
        {
            new("grant_type", "refresh_token"),
            new("refresh_token", refreshToken),
            new("client_id", clientId),
            new("client_secret", clientSecret)
        };
        request.Content = new FormUrlEncodedContent(form);

        using var response = await _http.SendAsync(request, cancellationToken).ConfigureAwait(false);
        var body = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode)
        {
            _logger.LogWarning(
                "Discord grant refresh failed with status {Status}.",
                (int)response.StatusCode);
            throw new DiscordOAuthException(
                $"Discord grant refresh failed with status {(int)response.StatusCode}.")
            {
                StatusCode = (int)response.StatusCode
            };
        }

        DiscordTokenResponse? token;
        try
        {
            token = JsonSerializer.Deserialize<DiscordTokenResponse>(body, JsonOptions);
        }
        catch (JsonException ex)
        {
            throw new DiscordOAuthException("Discord refresh response was empty or malformed.", ex);
        }

        if (token is null || string.IsNullOrEmpty(token.AccessToken))
        {
            throw new DiscordOAuthException("Discord refresh response was empty or malformed.");
        }

        return token;
    }

    /// <inheritdoc />
    public async Task<bool> RevokeAsync(
        string token,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(token))
        {
            return false;
        }

        try
        {
            var clientId = _config.Current.ApplicationId;
            var clientSecret = await _secrets.GetAsync(SecretName, cancellationToken).ConfigureAwait(false);
            if (string.IsNullOrWhiteSpace(clientId) || string.IsNullOrWhiteSpace(clientSecret))
            {
                return false;
            }

            using var request = new HttpRequestMessage(HttpMethod.Post, ApiBase + "/oauth2/token/revoke");
            request.Headers.TryAddWithoutValidation("User-Agent", UserAgent);
            var form = new List<KeyValuePair<string, string>>
            {
                new("token", token),
                new("client_id", clientId),
                new("client_secret", clientSecret)
            };
            request.Content = new FormUrlEncodedContent(form);
            using var response = await _http.SendAsync(request, cancellationToken).ConfigureAwait(false);
            return response.IsSuccessStatusCode;
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
        {
            _logger.LogDebug(ex, "Token revocation failed (best effort).");
            return false;
        }
    }

    /// <inheritdoc />
    public Task<DiscordUser> GetUserAsync(
        string accessToken,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrEmpty(accessToken);
        return GetJsonAsync<DiscordUser>(
            ApiBase + "/users/@me",
            "Bearer",
            accessToken,
            "fetch the Discord user",
            cancellationToken);
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<string>> GetMemberRolesAsync(
        string botToken,
        string guildId,
        string userId,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrEmpty(botToken);
        ArgumentException.ThrowIfNullOrEmpty(guildId);
        ArgumentException.ThrowIfNullOrEmpty(userId);

        var member = await GetJsonAsync<DiscordGuildMember>(
            string.Create(
                CultureInfo.InvariantCulture,
                $"{ApiBase}/guilds/{guildId}/members/{userId}"),
            "Bot",
            botToken,
            "fetch guild member roles",
            cancellationToken).ConfigureAwait(false);
        return member.Roles;
    }

    /// <inheritdoc />
    public async Task<string?> PingBotAsync(
        string botToken,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(botToken))
        {
            return "bot token is not configured";
        }

        try
        {
            _ = await GetJsonAsync<DiscordUser>(
                ApiBase + "/users/@me",
                "Bot",
                botToken,
                "ping the Discord bot",
                cancellationToken).ConfigureAwait(false);
            return null;
        }
        catch (DiscordOAuthException ex)
        {
            return $"Discord rejected the bot token (status {ex.StatusCode?.ToString(CultureInfo.InvariantCulture) ?? "unknown"})";
        }
        catch (InvalidOperationException ex)
        {
            return ex.Message;
        }
    }

    /// <inheritdoc />
    public async Task<bool> IsBotInGuildAsync(
        string botToken,
        string guildId,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrEmpty(botToken);
        ArgumentException.ThrowIfNullOrEmpty(guildId);

        try
        {
            using var request = new HttpRequestMessage(
                HttpMethod.Get,
                ApiBase + "/guilds/" + guildId);
            request.Headers.TryAddWithoutValidation("User-Agent", UserAgent);
            request.Headers.Authorization = new AuthenticationHeaderValue("Bot", botToken);
            using var response = await _http.SendAsync(request, cancellationToken).ConfigureAwait(false);
            if (response.StatusCode is HttpStatusCode.NotFound)
            {
                return false;
            }

            response.EnsureSuccessStatusCode();
            return true;
        }
        catch (HttpRequestException ex)
        {
            throw new DiscordOAuthException(
                "Discord rejected the guild presence check.",
                ex);
        }
    }

    private async Task<T> GetJsonAsync<T>(
        string url,
        string scheme,
        string parameter,
        string operation,
        CancellationToken cancellationToken)
        where T : class
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, url);
        request.Headers.TryAddWithoutValidation("User-Agent", UserAgent);
        request.Headers.Authorization = new AuthenticationHeaderValue(scheme, parameter);

        using var response = await _http.SendAsync(request, cancellationToken).ConfigureAwait(false);
        if (response.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
        {
            _logger.LogWarning("Discord rejected credentials while attempting to {Operation}.", operation);
            throw new DiscordOAuthException(
                $"Discord rejected credentials while attempting to {operation}.")
            {
                StatusCode = (int)response.StatusCode
            };
        }

        if (!response.IsSuccessStatusCode)
        {
            _logger.LogWarning(
                "Discord request to {Operation} failed with status {Status}.",
                operation,
                (int)response.StatusCode);
            throw new DiscordOAuthException(
                $"Discord request to {operation} failed with status {(int)response.StatusCode}.")
            {
                StatusCode = (int)response.StatusCode
            };
        }

        var body = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
        var result = JsonSerializer.Deserialize<T>(body, JsonOptions);
        if (result is null)
        {
            throw new DiscordOAuthException($"Discord returned an empty response while attempting to {operation}.");
        }

        return result;
    }

    private const string UserAgent = "DiscoJelly/1.0 (Jellyfin plugin; +https://github.com/5oCS/DiscoJelly)";
}
