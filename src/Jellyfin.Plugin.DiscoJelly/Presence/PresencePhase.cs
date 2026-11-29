namespace Jellyfin.Plugin.DiscoJelly.Presence;

/// <summary>Lifecycle phase of one presence session (M3.2/#32).</summary>
public enum PresencePhase
{
    /// <summary>Playback is running — timestamps tick.</summary>
    Playing,

    /// <summary>Playback is paused — timestamps suppressed (M3.5/#35).</summary>
    Paused,

    /// <summary>Playback ended — the activity clears after the configured delay (M3.6/#36).</summary>
    Stopped,
}
