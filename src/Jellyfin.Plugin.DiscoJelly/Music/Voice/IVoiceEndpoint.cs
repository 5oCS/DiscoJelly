namespace Jellyfin.Plugin.DiscoJelly.Music.Voice;

/// <summary>
/// One live voice connection for one guild (M4.2/#40). Abstraction over
/// Discord.NET's <c>IAudioClient</c> so the connection manager is unit
/// testable without a gateway: tests use a fake endpoint that records
/// joins, moves, speaking flips, and disconnects.
/// </summary>
public interface IVoiceEndpoint
{
    /// <summary>Guild this connection belongs to.</summary>
    ulong GuildId { get; }

    /// <summary>
    /// Voice channel currently joined. Set by the connection manager after a
    /// successful <see cref="MoveAsync"/>; the endpoint keeps the stream.
    /// </summary>
    ulong ChannelId { get; set; }

    /// <summary>True while the underlying client is connected.</summary>
    bool IsConnected { get; }

    /// <summary>Human listeners in the channel (bot excluded); drives idle-leave.</summary>
    int ListenerCount { get; }

    /// <summary>Whether speaking is currently flagged on the connection.</summary>
    bool IsSpeaking { get; }

    /// <summary>
    /// Opens the outgoing PCM stream (48 kHz, stereo, s16le). Only one
    /// active stream per endpoint is expected — one playback per guild.
    /// </summary>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>Write-only PCM stream (already framed by Discord.NET).</returns>
    Task<Stream> CreatePcmStreamAsync(CancellationToken ct);

    /// <summary>Flips the speaking indicator (tied to track start/stop).</summary>
    /// <param name="speaking">On/off.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>Task.</returns>
    Task SetSpeakingAsync(bool speaking, CancellationToken ct);

    /// <summary>
    /// Moves the connection to another voice channel of the same guild,
    /// keeping the audio stream alive (Discord.NET move semantics).
    /// </summary>
    /// <param name="channelId">Target channel.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>Task.</returns>
    Task MoveAsync(ulong channelId, CancellationToken ct);

    /// <summary>Disconnects and releases resources. Idempotent.</summary>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>Task.</returns>
    Task DisconnectAsync(CancellationToken ct);
}
