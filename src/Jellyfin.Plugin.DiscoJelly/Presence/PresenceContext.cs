namespace Jellyfin.Plugin.DiscoJelly.Presence;

/// <summary>
/// Per-user privacy + identity context for a presence decision (M3.2/#32).
/// The tracker builds one of these per Jellyfin user per event; the decision
/// layer is a pure function of (context, state, config).
/// </summary>
/// <param name="JellyfinUserId">Jellyfin user id.</param>
/// <param name="DiscordUserId">Linked Discord id, or null when not linked —
/// the tracker never publishes without it (presence is opt-in).</param>
/// <param name="UserOptOut">User appears in <c>PresenceOptOutUserIds</c>.</param>
/// <param name="ItemIsPrivate">Item is hidden from library listings.</param>
/// <param name="HasPrivateTag">Item carries a configured private tag.</param>
/// <param name="HideFromResume">Item is virtual/hidden from resume — never
/// advertised (maps to Jellyfin's virtual-item flag).</param>
public sealed record PresenceContext(
    Guid JellyfinUserId,
    string? DiscordUserId,
    bool UserOptOut,
    bool ItemIsPrivate,
    bool HasPrivateTag,
    bool HideFromResume);
