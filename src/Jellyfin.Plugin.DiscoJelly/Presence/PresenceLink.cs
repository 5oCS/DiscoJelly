namespace Jellyfin.Plugin.DiscoJelly.Presence;

/// <summary>
/// One user's presence opt-in record (M3.7/#37). The grant fields back the
/// Social SDK headless session (M3.6/#36); <see cref="DiscordUserId"/> is the
/// one Discord account that user's playback may speak for — enforced
/// one-to-one by <see cref="PresenceLinkStore"/> in both directions.
/// Body-style record: settable properties for construction, value equality
/// for tests, and <c>with</c>-expressions for grant rotation.
/// </summary>
public sealed record PresenceLink
{
    /// <summary>Owning Jellyfin user.</summary>
    public Guid JellyfinUserId { get; set; }

    /// <summary>Discord user (snowflake as string, M1 convention).</summary>
    public string DiscordUserId { get; set; } = string.Empty;

    /// <summary>Discord tag, cosmetic (link page display).</summary>
    public string? DiscordTag { get; set; }

    /// <summary>Current access token — never logged, never returned by the API.</summary>
    public string? AccessToken { get; set; }

    /// <summary>Refresh token for the grant (80%-rule refresh in #36).</summary>
    public string? RefreshToken { get; set; }

    /// <summary>When the current access token was issued.</summary>
    public DateTimeOffset? GrantedAt { get; set; }

    /// <summary>Access token expiry.</summary>
    public DateTimeOffset? ExpiresAt { get; set; }

    /// <summary>When the link was created.</summary>
    public DateTimeOffset LinkedAt { get; set; }
}
