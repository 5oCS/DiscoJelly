using System.Collections.Concurrent;
using Discord;
using Discord.Audio;
using Discord.WebSocket;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Jellyfin.Plugin.DiscoJelly.Music.Voice;

/// <summary>
/// Discord.NET implementation of <see cref="IVoiceGateway"/> (M4.2/#40).
/// Owns the endpoint wrappers and forwards voice-server changes so the
/// connection manager can reconnect transparently.
/// </summary>
public sealed class DiscordVoiceGateway : IVoiceGateway, IDisposable
{
    private readonly DiscordSocketClient _client;
    private readonly ConcurrentDictionary<ulong, DiscordVoiceEndpoint> _endpoints = new();
    private readonly ILogger<DiscordVoiceGateway> _log;

    /// <summary>
    /// Initializes a new instance of the <see cref="DiscordVoiceGateway"/> class.
    /// </summary>
    /// <param name="client">The bot's socket client (same instance as M1's gateway).</param>
    /// <param name="logger">Logger.</param>
    public DiscordVoiceGateway(DiscordSocketClient client, ILogger<DiscordVoiceGateway>? logger = null)
    {
        _client = client ?? throw new ArgumentNullException(nameof(client));
        _log = logger ?? NullLogger<DiscordVoiceGateway>.Instance;
        _client.VoiceServerUpdated += OnVoiceServerUpdatedAsync;
    }

    /// <inheritdoc />
    public event Action<ulong>? VoiceServerChanged;

    private Task OnVoiceServerUpdatedAsync(SocketVoiceServer server)
    {
        // SocketVoiceServer.Guild is the guild id — the manager reconnects
        // if it tracks that guild.
        VoiceServerChanged?.Invoke(server.Guild.Id);
        return Task.CompletedTask;
    }

    /// <inheritdoc />
    public async Task<IVoiceEndpoint> ConnectAsync(ulong guildId, ulong channelId, CancellationToken ct)
    {
        var guild = _client.GetGuild(guildId)
            ?? throw new InvalidOperationException($"Guild {guildId} is not cached (is the bot a member?)");
        var channel = guild.GetVoiceChannel(channelId)
            ?? throw new InvalidOperationException($"Voice channel {channelId} not found in guild {guildId}");

        // Discord.NET joins, or MOVES an existing same-guild connection,
        // keeping any active PCM stream alive.
        var audio = await channel.ConnectAsync().ConfigureAwait(false);
        var endpoint = new DiscordVoiceEndpoint(_client, guildId, channelId, audio, _log);
        _endpoints[guildId] = endpoint;
        return endpoint;
    }

    /// <inheritdoc />
    public int GetListenerCount(ulong guildId)
        => _endpoints.TryGetValue(guildId, out var ep) ? ep.ComputeListenerCount() : 0;

    /// <inheritdoc />
    public void Dispose()
    {
        _client.VoiceServerUpdated -= OnVoiceServerUpdatedAsync;
        foreach (var ep in _endpoints.Values)
        {
            _ = ep.DisconnectAsync(CancellationToken.None);
        }

        _endpoints.Clear();
    }
}

/// <summary>
/// One Discord.NET audio client wrapped as <see cref="IVoiceEndpoint"/>.
/// </summary>
internal sealed class DiscordVoiceEndpoint : IVoiceEndpoint
{
    private readonly DiscordSocketClient _client;
    private IAudioClient _audio;
    private readonly ILogger _log;
    private int _disconnected;

    public DiscordVoiceEndpoint(
        DiscordSocketClient client,
        ulong guildId,
        ulong channelId,
        IAudioClient audio,
        ILogger log)
    {
        _client = client;
        GuildId = guildId;
        ChannelId = channelId;
        _audio = audio;
        _log = log;
    }

    /// <inheritdoc />
    public ulong GuildId { get; }

    /// <inheritdoc />
    public ulong ChannelId { get; set; }

    /// <inheritdoc />
    public bool IsConnected
        => Interlocked.CompareExchange(ref _disconnected, 0, 0) == 0
           && _audio.ConnectionState == ConnectionState.Connected;

    /// <inheritdoc />
    public int ListenerCount => ComputeListenerCount();

    /// <inheritdoc />
    public bool IsSpeaking { get; private set; }

    /// <summary>Human listeners in <see cref="ChannelId"/> (bot excluded).</summary>
    /// <returns>Count.</returns>
    public int ComputeListenerCount()
    {
        var channel = _client.GetGuild(GuildId)?.GetVoiceChannel(ChannelId);
        if (channel is null)
        {
            return 0;
        }

        // Users includes the bot itself; an empty channel => 0 listeners.
        return Math.Max(0, channel.Users.Count - 1);
    }

    /// <inheritdoc />
    public Task<Stream> CreatePcmStreamAsync(CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        // 48 kHz stereo s16le in, Discord-Opus out — Discord.NET frames it.
        Stream stream = _audio.CreatePCMStream(AudioApplication.Music);
        return Task.FromResult(stream);
    }

    /// <inheritdoc />
    public async Task SetSpeakingAsync(bool speaking, CancellationToken ct)
    {
        if (IsSpeaking == speaking)
        {
            return;
        }

        await _audio.SetSpeakingAsync(speaking).ConfigureAwait(false);
        IsSpeaking = speaking;
    }

    /// <inheritdoc />
    public async Task MoveAsync(ulong channelId, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var channel = _client.GetGuild(GuildId)?.GetVoiceChannel(channelId)
            ?? throw new InvalidOperationException($"Voice channel {channelId} not found in guild {GuildId}");
        // Connect-while-connected = move; Discord.NET keeps the stream.
        var audio = await channel.ConnectAsync().ConfigureAwait(false);
        if (!ReferenceEquals(audio, _audio))
        {
            _audio = audio;
        }

        ChannelId = channelId;
    }

    /// <inheritdoc />
    public async Task DisconnectAsync(CancellationToken ct)
    {
        if (Interlocked.Exchange(ref _disconnected, 1) == 1)
        {
            return;
        }

        try
        {
            // StopAsync ends the UDP/WS voice session; IAudioClient has no
            // Dispose — Discord.NET releases it with the socket client.
            await _audio.StopAsync().ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _log.LogWarning(ex, "Error stopping voice for guild {GuildId}", GuildId);
        }
    }
}
