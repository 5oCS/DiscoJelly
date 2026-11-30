using System.Collections.Concurrent;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Jellyfin.Plugin.DiscoJelly.Music.Voice;

/// <summary>
/// Per-guild voice connection lifecycle (M4.2/#40).
///
/// Invariants:
/// <list type="bullet">
/// <item>Exactly one <see cref="IVoiceEndpoint"/> per guild — joins on a
/// guild that already has a connection either no-op (same channel) or move
/// it in place (different channel, stream survives).</item>
/// <item>Voice-server updates reconnect transparently behind the manager's
/// back, capped at <see cref="VoiceConnectionManagerOptions.MaxReconnectAttempts"/>.</item>
/// <item>Idle auto-leave: no active track AND (no listeners OR idle longer
/// than <see cref="VoiceConnectionManagerOptions.VoiceIdleSeconds"/>) → leave.</item>
/// <item><see cref="DisposeAsyncAsync"/> disconnects everything — plugin
/// shutdown leaves no ghost connections.</item>
/// </list>
/// Clock and delay are injected so tests drive time directly.
/// </summary>
public sealed class VoiceConnectionManager : IAsyncDisposable
{
    private readonly ConcurrentDictionary<ulong, GuildVoice> _voices = new();
    private readonly IVoiceGateway _gateway;
    private readonly Func<VoiceConnectionManagerOptions> _options;
    private readonly TimeProvider _time;
    private readonly Func<TimeSpan, CancellationToken, Task> _delay;
    private readonly ILogger<VoiceConnectionManager> _log;
    private bool _disposed;

    /// <summary>
    /// Initializes a new instance of the <see cref="VoiceConnectionManager"/> class.
    /// </summary>
    /// <param name="gateway">Discord voice operations.</param>
    /// <param name="options">Idle timeout + reconnect cap.</param>
    /// <param name="time">Clock (fake in tests).</param>
    /// <param name="delay">Async delay (instant in tests).</param>
    /// <param name="logger">Logger.</param>
    public VoiceConnectionManager(
        IVoiceGateway gateway,
        Func<VoiceConnectionManagerOptions> options,
        TimeProvider? time = null,
        Func<TimeSpan, CancellationToken, Task>? delay = null,
        ILogger<VoiceConnectionManager>? logger = null)
    {
        _gateway = gateway ?? throw new ArgumentNullException(nameof(gateway));
        _options = options ?? throw new ArgumentNullException(nameof(options));
        _time = time ?? TimeProvider.System;
        _delay = delay ?? ((ts, ct) => Task.Delay(ts, ct));
        _log = logger ?? NullLogger<VoiceConnectionManager>.Instance;
        _gateway.VoiceServerChanged += OnVoiceServerChanged;
    }

    /// <summary>Raised after the manager disconnected a guild (leave, idle, shutdown).</summary>
    public event Action<ulong>? Disconnected;

    /// <summary>Currently connected guild ids (snapshot).</summary>
    public IReadOnlyCollection<ulong> ConnectedGuilds => _voices.Keys.ToArray();

    /// <summary>True when the guild has a live connection.</summary>
    /// <param name="guildId">Guild.</param>
    /// <returns>Connected flag.</returns>
    public bool IsConnected(ulong guildId) => _voices.ContainsKey(guildId);

    /// <summary>Number of live connections (assert == 1 per guild in tests).</summary>
    public int ConnectionCount => _voices.Count;

    /// <summary>
    /// Joins the guild's voice channel; no-ops when already in that channel
    /// and moves in place when in a different one.
    /// </summary>
    /// <param name="guildId">Guild.</param>
    /// <param name="channelId">Target voice channel.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>The live endpoint.</returns>
    public async Task<IVoiceEndpoint> JoinAsync(ulong guildId, ulong channelId, CancellationToken ct = default)
    {
        ThrowIfDisposed();
        if (_voices.TryGetValue(guildId, out var existing))
        {
            if (!existing.Endpoint.IsConnected)
            {
                // Stale entry (connection dropped underneath us) — replace it.
                _voices.TryRemove(guildId, out _);
            }
            else if (existing.Endpoint.ChannelId == channelId)
            {
                existing.IdleSince = null;
                return existing.Endpoint;
            }
            else
            {
                // Move in place — the endpoint keeps its audio stream.
                await existing.Endpoint.MoveAsync(channelId, ct).ConfigureAwait(false);
                existing.Endpoint.ChannelId = channelId;
                existing.IdleSince = null;
                existing.ReconnectAttempts = 0;
                _log.LogInformation(
                    "Moved voice connection {GuildId} -> {ChannelId}", guildId, channelId);
                return existing.Endpoint;
            }
        }

        var endpoint = await _gateway.ConnectAsync(guildId, channelId, ct).ConfigureAwait(false);
        var voice = new GuildVoice(endpoint) { IdleSince = null };
        // Concurrent add: if another Join raced us, keep ours only when absent.
        if (!_voices.TryAdd(guildId, voice))
        {
            // Lost the race to a concurrent join of the same guild: keep the
            // single-connection invariant by dropping the duplicate we just made.
            await endpoint.DisconnectAsync(ct).ConfigureAwait(false);
            return _voices[guildId].Endpoint;
        }

        _log.LogInformation("Joined voice channel {ChannelId} in guild {GuildId}", channelId, guildId);
        return endpoint;
    }

    /// <summary>Leaves the guild's voice channel. No-op when not connected.</summary>
    /// <param name="guildId">Guild.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>Task.</returns>
    public async Task LeaveAsync(ulong guildId, CancellationToken ct = default)
    {
        if (!_voices.TryRemove(guildId, out var voice))
        {
            return;
        }

        try
        {
            await voice.Endpoint.DisconnectAsync(ct).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _log.LogWarning(ex, "Error disconnecting voice from guild {GuildId}", guildId);
        }

        Disconnected?.Invoke(guildId);
    }

    /// <summary>Flips the speaking indicator for a guild's connection.</summary>
    /// <param name="guildId">Guild.</param>
    /// <param name="speaking">On/off.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>Task.</returns>
    public async Task SetSpeakingAsync(ulong guildId, bool speaking, CancellationToken ct = default)
    {
        if (_voices.TryGetValue(guildId, out var voice))
        {
            await voice.Endpoint.SetSpeakingAsync(speaking, ct).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Resets the idle clock (called when a track starts or audio flows).
    /// </summary>
    /// <param name="guildId">Guild.</param>
    public void Touch(ulong guildId)
    {
        if (_voices.TryGetValue(guildId, out var voice))
        {
            voice.IdleSince = null;
        }
    }

    /// <summary>
    /// Idle auto-leave sweep: leaves when the guild has no active track AND
    /// either nobody is listening or the idle window elapsed.
    /// </summary>
    /// <param name="hasActiveTrack">True while a track is playing in the guild.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>Task.</returns>
    public async Task TickIdleAsync(Func<ulong, bool> hasActiveTrack, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(hasActiveTrack);
        if (_disposed)
        {
            return;
        }

        var now = _time.GetUtcNow();
        var idle = new List<ulong>();
        foreach (var (guildId, voice) in _voices)
        {
            if (hasActiveTrack(guildId))
            {
                voice.IdleSince = null;
                continue;
            }

            voice.IdleSince ??= now;
            var idleFor = now - voice.IdleSince.Value;
            var empty = voice.Endpoint.ListenerCount <= 0;
            var timedOut = idleFor >= TimeSpan.FromSeconds(_options().VoiceIdleSeconds);
            if (empty || timedOut)
            {
                _log.LogInformation(
                    "Idle auto-leave guild {GuildId} (empty={Empty}, idle={Idle:F0}s)",
                    guildId, empty, idleFor.TotalSeconds);
                idle.Add(guildId);
            }
        }

        // Sequential keeps teardown order deterministic (no parallel disconnects).
        foreach (var guildId in idle)
        {
            await LeaveAsync(guildId, ct).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Transparent reconnect after a voice-server update (rate-limited by the
    /// attempt cap; drops the connection when exhausted).
    /// </summary>
    /// <param name="guildId">Guild whose voice server changed.</param>
    private void OnVoiceServerChanged(ulong guildId)
    {
        if (_disposed || !_voices.TryGetValue(guildId, out var voice))
        {
            return;
        }

        _ = ReconnectAsync(guildId, voice);
    }

    private async Task ReconnectAsync(ulong guildId, GuildVoice voice)
    {
        var ct = CancellationToken.None;
        if (++voice.ReconnectAttempts > _options().MaxReconnectAttempts)
        {
            _log.LogError(
                "Voice server changed {Attempts} times for guild {GuildId} — giving up",
                voice.ReconnectAttempts - 1, guildId);
            await LeaveAsync(guildId, ct).ConfigureAwait(false);
            return;
        }

        try
        {
            await _delay(_options().ReconnectDelay, ct).ConfigureAwait(false);
            var endpoint = await _gateway.ConnectAsync(guildId, voice.Endpoint.ChannelId, ct)
                .ConfigureAwait(false);
            // Swap to the fresh endpoint (old one was dropped by Discord).
            voice.Endpoint = endpoint;
            voice.ReconnectAttempts = 0;
            _log.LogInformation("Reconnected voice in guild {GuildId} after server change", guildId);
        }
        catch (Exception ex)
        {
            _log.LogWarning(ex, "Voice reconnect failed for guild {GuildId}", guildId);
        }
    }

    /// <inheritdoc />
    public async ValueTask DisposeAsync()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _gateway.VoiceServerChanged -= OnVoiceServerChanged;
        foreach (var guildId in _voices.Keys.ToArray())
        {
            await LeaveAsync(guildId, CancellationToken.None).ConfigureAwait(false);
        }
    }

    private void ThrowIfDisposed()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
    }

    /// <summary>Mutable per-guild connection state owned by the manager.</summary>
    private sealed class GuildVoice
    {
        public GuildVoice(IVoiceEndpoint endpoint) => Endpoint = endpoint;

        public IVoiceEndpoint Endpoint { get; set; }

        public DateTimeOffset? IdleSince { get; set; }

        public int ReconnectAttempts { get; set; }
    }
}
