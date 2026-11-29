namespace Jellyfin.Plugin.DiscoJelly.Presence;

/// <summary>
/// Destination for presence updates (M3.2/#32). Implementations: the Social
/// SDK headless-session sink (primary, M3.1 GO), the degraded bot-embed
/// fallback, and the no-op NullSink.
/// </summary>
public interface IPresenceSink
{
    /// <summary>Short name for logs and the admin status line.</summary>
    string Name { get; }

    /// <summary>Whether this sink can currently carry presence.</summary>
    bool IsAvailable { get; }

    /// <summary>Begin a presence session for one user (idempotent).</summary>
    /// <param name="ctx">User context (link + privacy flags).</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>Task.</returns>
    Task StartAsync(PresenceContext ctx, CancellationToken ct = default);

    /// <summary>Publish (or update) the current state for the linked user.</summary>
    /// <param name="state">Playback snapshot.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>Task.</returns>
    Task UpdateAsync(PresenceState state, CancellationToken ct = default);

    /// <summary>
    /// End the user's presence session. When <paramref name="immediate"/> is
    /// false the sink applies the configured clear delay first (normal stop);
    /// true clears now (unlink / shutdown).
    /// </summary>
    /// <param name="ctx">User context.</param>
    /// <param name="immediate">Bypass the clear delay.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>Task.</returns>
    Task StopAsync(PresenceContext ctx, bool immediate = false, CancellationToken ct = default);
}
