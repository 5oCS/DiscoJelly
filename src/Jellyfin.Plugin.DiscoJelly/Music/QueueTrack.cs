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
    Disconnected
}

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
