using System.Text.Json.Serialization;

namespace Jellyfin.Plugin.DiscoJelly.Sso;

/// <summary>
/// Token response from <c>POST https://discord.com/api/oauth2/token</c>
/// (M2, issue #25). Only the fields DiscoJelly uses are modeled; Discord
/// returns additional fields we deliberately ignore.
/// </summary>
public sealed class DiscordTokenResponse
{
    /// <summary>Bearer token for <c>/users/@me</c>.</summary>
    [JsonPropertyName("access_token")]
    public string AccessToken { get; set; } = string.Empty;

    /// <summary>Always <c>Bearer</c> for this flow.</summary>
    [JsonPropertyName("token_type")]
    public string TokenType { get; set; } = string.Empty;

    /// <summary>Lifetime in seconds (3600 for the code exchange).</summary>
    [JsonPropertyName("expires_in")]
    public int ExpiresIn { get; set; }

    /// <summary>Refresh token; unused by DiscoJelly (login is re-authorized each session).</summary>
    [JsonPropertyName("refresh_token")]
    public string RefreshToken { get; set; } = string.Empty;

    /// <summary>Space-separated scopes actually granted.</summary>
    [JsonPropertyName("scope")]
    public string Scope { get; set; } = string.Empty;
}

/// <summary>
/// Discord user object from <c>GET /users/@me</c> (M2, issue #25).
/// </summary>
public sealed class DiscordUser
{
    /// <summary>Snowflake user ID (string: exceeds 2^53).</summary>
    [JsonPropertyName("id")]
    public string Id { get; set; } = string.Empty;

    /// <summary>Unique username (may contain non-ASCII after Discord's rename policy).</summary>
    [JsonPropertyName("username")]
    public string Username { get; set; } = string.Empty;

    /// <summary>Display name; may be null.</summary>
    [JsonPropertyName("global_name")]
    public string? GlobalName { get; set; }

    /// <summary>Email address; null without the email scope.</summary>
    [JsonPropertyName("email")]
    public string? Email { get; set; }

    /// <summary>Whether Discord has verified the email.</summary>
    [JsonPropertyName("verified")]
    public bool Verified { get; set; }

    /// <summary>Avatar hash; null when the user has none.</summary>
    [JsonPropertyName("avatar")]
    public string? Avatar { get; set; }
}

/// <summary>
/// Guild member object (M2, issue #25) — only <c>roles</c> is consumed;
/// Discord returns the full member shape and we ignore the rest.
/// </summary>
public sealed class DiscordGuildMember
{
    /// <summary>Role snowflakes the member currently holds.</summary>
    [JsonPropertyName("roles")]
    public List<string> Roles { get; set; } = new();
}
