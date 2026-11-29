namespace Jellyfin.Plugin.DiscoJelly.Presence;

/// <summary>
/// Per-user presence link store (M3.7/#37): SecretStore-backed, with a
/// Discord-side index enforcing one Jellyfin user per Discord account.
/// Key layout: <c>presence:{jellyfinUserId}</c> (grant JSON),
/// <c>presence:discord:{discordUserId}</c> (reverse lookup),
/// <c>presence:index</c> (JSON list of linked Jellyfin user ids).
/// </summary>
public interface IPresenceLinkStore
{
    /// <summary>Raised after a link is removed (tracker clears presence immediately).</summary>
    event Action<Guid>? Unlinked;

    /// <summary>Raised after a link is created (tracker invalidates its id cache).</summary>
    event Action<Guid>? Linked;

    /// <summary>Fetch a user's link, or null.</summary>
    /// <param name="jellyfinUserId">Jellyfin user id.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>The link or null.</returns>
    Task<PresenceLink?> GetAsync(Guid jellyfinUserId, CancellationToken ct = default);

    /// <summary>Fetch by Discord id (uniqueness checks), or null.</summary>
    /// <param name="discordUserId">Discord snowflake as string.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>The link or null.</returns>
    Task<PresenceLink?> GetByDiscordAsync(string discordUserId, CancellationToken ct = default);

    /// <summary>
    /// Create or replace a link. When the Discord account is already linked
    /// to a DIFFERENT Jellyfin user the existing link is replaced (the
    /// older account loses presence) — one Discord account, one user.
    /// </summary>
    /// <param name="link">Link to persist.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>Task.</returns>
    Task SetAsync(PresenceLink link, CancellationToken ct = default);

    /// <summary>Remove a user's link, its reverse key, and index entry.</summary>
    /// <param name="jellyfinUserId">Jellyfin user id.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>True when a link existed.</returns>
    Task<bool> DeleteAsync(Guid jellyfinUserId, CancellationToken ct = default);

    /// <summary>All linked users (index-backed; for status/admin views).</summary>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>Links, best effort.</returns>
    Task<IReadOnlyList<PresenceLink>> ListAsync(CancellationToken ct = default);
}
