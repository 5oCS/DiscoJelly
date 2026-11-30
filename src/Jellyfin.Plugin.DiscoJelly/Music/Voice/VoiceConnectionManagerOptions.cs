namespace Jellyfin.Plugin.DiscoJelly.Music.Voice;

/// <summary>
/// Tunables for <see cref="VoiceConnectionManager"/> (M4.2/#40).
/// </summary>
public sealed class VoiceConnectionManagerOptions
{
    /// <summary>Seconds without a track before an idle guild is left.</summary>
    public int VoiceIdleSeconds { get; set; } = 300;

    /// <summary>Max consecutive voice-server reconnects before dropping.</summary>
    public int MaxReconnectAttempts { get; set; } = 3;

    /// <summary>Delay between reconnect attempts.</summary>
    public TimeSpan ReconnectDelay { get; set; } = TimeSpan.FromMilliseconds(500);
}
