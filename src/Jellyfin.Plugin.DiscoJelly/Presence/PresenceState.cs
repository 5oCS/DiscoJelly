namespace Jellyfin.Plugin.DiscoJelly.Presence;

/// <summary>
/// Immutable snapshot of one playback presence (M3.2/#32). Carries only
/// fields the activity payload is allowed to derive from — no tags, no
/// ratings, no library names, no server name (privacy by construction,
/// enforced again by <see cref="PrivacyFilter"/>).
/// </summary>
/// <param name="SessionId">Presence session id — stable across pause/resume.</param>
/// <param name="ItemId">Jellyfin item id — key for the artwork cache.</param>
/// <param name="DiscordUserId">Linked Discord snowflake (string: exceeds 2^53).</param>
/// <param name="Phase">Playing / Paused / Stopped.</param>
/// <param name="Kind">Media kind (Unknown never publishes).</param>
/// <param name="Title">Episode or movie title / song title.</param>
/// <param name="Series">Series name (episodes) — the payload "details" line.</param>
/// <param name="Season">Season number, when known.</param>
/// <param name="Episode">Episode number, when known.</param>
/// <param name="Artist">Artist (songs).</param>
/// <param name="Album">Album (songs).</param>
/// <param name="PositionTicks">Current playback position (100 ns ticks).</param>
/// <param name="DurationTicks">Runtime, when known.</param>
/// <param name="Year">Production year (movies), when known.</param>
/// <param name="StartedAt">When this presence session began (UTC).</param>
public sealed record PresenceState(
    string SessionId,
    Guid JellyfinUserId,
    Guid ItemId,
    string? DiscordUserId,
    PresencePhase Phase,
    MediaKind Kind,
    string Title,
    string? Series,
    int? Season,
    int? Episode,
    string? Artist,
    string? Album,
    long PositionTicks,
    long DurationTicks,
    int? Year,
    DateTimeOffset StartedAt);
