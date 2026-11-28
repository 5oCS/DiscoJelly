using Jellyfin.Database.Implementations.Entities;

namespace Jellyfin.Plugin.DiscoJelly.Sso;

/// <summary>
/// Applies Discord-role-derived grants (administrator, library access) to
/// Jellyfin users (M2, issue #28).
/// </summary>
public interface IRoleSyncService
{
    /// <summary>
    /// Recomputes and applies grants for one linked user.
    /// </summary>
    /// <param name="user">Jellyfin user to update.</param>
    /// <param name="discordId">Discord user snowflake.</param>
    /// <param name="knownRoles">
    /// Roles already fetched by the caller (saves a Discord round-trip on
    /// the login path); fetched from Discord when null.
    /// </param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>The roles the sync used, or null when gating is not configured.</returns>
    Task<IReadOnlyList<string>?> SyncAsync(
        User user,
        string discordId,
        IReadOnlyList<string>? knownRoles = null,
        CancellationToken ct = default);
}
