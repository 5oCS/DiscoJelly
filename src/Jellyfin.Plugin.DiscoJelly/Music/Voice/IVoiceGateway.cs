namespace Jellyfin.Plugin.DiscoJelly.Music.Voice;

/// <summary>
/// Discord-facing voice operations (M4.2/#40). Implemented by
/// <see cref="DiscordVoiceGateway"/> over Discord.NET; unit tests inject a
/// fake so the connection-manager invariant can be proven without a network.
/// </summary>
public interface IVoiceGateway
{
    /// <summary>
    /// Raised when Discord assigns/changes a voice server for a guild — the
    /// manager reconnects transparently (mid-stream voice-server updates).
    /// </summary>
    event Action<ulong>? VoiceServerChanged;

    /// <summary>
    /// Joins <paramref name="channelId"/> (or moves, when already connected
    /// to <paramref name="guildId"/>). Returns the live endpoint.
    /// </summary>
    /// <param name="guildId">Guild to connect in.</param>
    /// <param name="channelId">Voice channel to join.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>Live endpoint.</returns>
    Task<IVoiceEndpoint> ConnectAsync(ulong guildId, ulong channelId, CancellationToken ct);

    /// <summary>Number of human listeners in the guild's current voice channel.</summary>
    /// <param name="guildId">Guild.</param>
    /// <returns>Listener count (0 when not connected).</returns>
    int GetListenerCount(ulong guildId);
}
