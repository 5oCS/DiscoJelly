namespace Jellyfin.Plugin.DiscoJelly.Bot;

/// <summary>
/// Lifecycle state of the Discord bot (M1.3, issue #19). Exposed through
/// the status API and watched by M6 health monitoring.
/// </summary>
public enum BotState
{
    /// <summary>Gateway not running: no token configured or shutdown.</summary>
    Stopped = 0,

    /// <summary>First connection attempt in progress.</summary>
    Connecting = 1,

    /// <summary>Gateway connected and idle.</summary>
    Connected = 2,

    /// <summary>Connection lost or failed; backing off before retry.</summary>
    Reconnecting = 3
}
