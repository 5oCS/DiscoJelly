using Jellyfin.Plugin.DiscoJelly.Presence;

namespace Jellyfin.Plugin.DiscoJelly.Music;

/// <summary>Why a track left the "current" slot (M4.4/#42).</summary>
public enum TrackEndReason
{
    /// <summary>Playback ran to the end.</summary>
    Completed,

    /// <summary>A user skipped/advanced past it.</summary>
    Skipped,

    /// <summary>Playback was stopped (queue kept, per JMusic semantics).</summary>
    Stopped,

    /// <summary>Transcode/stream failure — the queue continues with the next
    /// track, but the failure is recorded for status display.</summary>
    Failed,

    /// <summary>The connection was lost under us (voice drop).</summary>
    Disconnected,

    /// <summary>Internal: volume change replayed the current track — never
    /// recorded as an end, never persisted.</summary>
    Restart
}

/// <summary>Now-playing view for status/embeds (M4.6/#44).</summary>
/// <param name="Track">Current track.</param>
/// <param name="Elapsed">Time since this track started (null when unknown).</param>
/// <param name="Paused">Whether playback is paused.</param>
/// <param name="VolumePercent">Effective volume (0-100).</param>
public sealed record NowPlayingInfo(
    QueueTrack Track,
    TimeSpan? Elapsed,
    bool Paused,
    int VolumePercent);

/// <summary>Aggregate music state for /bot-status.</summary>
/// <param name="Playing">Playback loop alive.</param>
/// <param name="VoiceConnected">Voice connection present.</param>
/// <param name="Paused">Paused.</param>
/// <param name="QueueDepth">Upcoming tracks.</param>
/// <param name="VolumePercent">Effective volume.</param>
/// <param name="Listeners">Users in the bot's voice channel.</param>
/// <param name="CurrentTitle">Playing title (null when idle).</param>
public sealed record MusicStatus(
    bool Playing,
    bool VoiceConnected,
    bool Paused,
    int QueueDepth,
    int VolumePercent,
    int Listeners,
    string? CurrentTitle);

/// <summary>One queued (or playing) track — metadata only; resolution back
/// to a playable Jellyfin item happens at play time by <c>ItemId</c>.</summary>
public sealed class QueueTrack
{
    /// <summary>Jellyfin item id (library GUID).</summary>
    public required string ItemId { get; init; }

    /// <summary>Display title.</summary>
    public required string Title { get; init; }

    /// <summary>Jellyfin username who requested it (bot/queue if empty).</summary>
    public required string RequestedBy { get; init; }

    /// <summary>Artist (first) if known.</summary>
    public string? Artist { get; init; }

    /// <summary>Album if known.</summary>
    public string? Album { get; init; }

    /// <summary>Duration when known (null = unknown, ffprobe may fill later).</summary>
    public TimeSpan? Duration { get; init; }

    /// <summary>Media kind (reuses the M3 presence taxonomy).</summary>
    public MediaKind Kind { get; init; } = MediaKind.Song;

    /// <summary>When it was enqueued (ordering/display).</summary>
    public DateTimeOffset EnqueuedAt { get; init; }

    /// <summary>
    /// Correlation id (M4.7/#45): Jellyfin user GUID of the requester,
    /// carried end-to-end for scrobbling/attribution. Null = unattributed
    /// (unlinked requester or MusicAttributeToUser off).
    /// </summary>
    public Guid? RequestedByUserId { get; init; }

    /// <summary>Copy with a (different) attributed requester.</summary>
    /// <param name="userId">Attributed Jellyfin user (null = none).</param>
    /// <returns>Clone.</returns>
    public QueueTrack WithRequester(Guid? userId)
        => new()
        {
            ItemId = ItemId,
            Title = Title,
            RequestedBy = RequestedBy,
            Artist = Artist,
            Album = Album,
            Duration = Duration,
            Kind = Kind,
            EnqueuedAt = EnqueuedAt,
            RequestedByUserId = userId
        };
}

/// <summary>Immutable view of a guild's queue at one instant.</summary>
public sealed class QueueSnapshot
{
    /// <summary>Currently playing track, or null when idle.</summary>
    public QueueTrack? Current { get; init; }

    /// <summary>Upcoming tracks in play order (excluding Current).</summary>
    public IReadOnlyList<QueueTrack> Upcoming { get; init; } = Array.Empty<QueueTrack>();

    /// <summary>Why the last track ended (null = none yet).</summary>
    public TrackEndReason? LastEndReason { get; init; }
}
