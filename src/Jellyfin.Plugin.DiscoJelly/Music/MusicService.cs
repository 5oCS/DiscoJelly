using System.Collections.Concurrent;
using Jellyfin.Plugin.DiscoJelly.Configuration;
using Jellyfin.Plugin.DiscoJelly.Music.Voice;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Jellyfin.Plugin.DiscoJelly.Music;

/// <summary>What an enqueue did — the command layer turns this into copy.</summary>
public sealed record MusicEnqueueResult(
    int Enqueued,
    int QueuePosition,
    bool Started,
    string? StartedTitle,
    QueueTrack? Current);

/// <summary>
/// Playback orchestrator (M4.5/#43): ties QueueService + AudioPipeline +
/// VoiceConnectionManager together per guild.
///
/// Loop semantics: one background task per playing guild; it joins voice
/// (single-connection invariant enforced below by the manager), opens ONE
/// PCM stream reused across tracks, and runs the pipeline per track. Skip =
/// cancel the current track's linked CTS (loop continues with the next);
/// Stop = cancel the guild CTS (loop exits and the bot leaves the channel);
/// completion/failure record their end reason and advance. Queue survives
/// stop and disconnect (JMusic semantics, #42).
/// </summary>
public sealed class MusicService : IAsyncDisposable
{
    private readonly VoiceConnectionManager _voice;
    private readonly QueueService _queue;
    private readonly IMusicResolver _resolver;
    private readonly AudioPipeline _pipeline;
    private readonly IPluginConfigProvider _config;
    private readonly ILogger<MusicService> _log;

    private readonly ConcurrentDictionary<ulong, GuildPlayback> _playing = new();

    /// <summary>Initializes a new instance of the <see cref="MusicService"/> class.</summary>
    /// <param name="voice">Voice connection manager.</param>
    /// <param name="queue">Queue service.</param>
    /// <param name="resolver">Library resolver.</param>
    /// <param name="pipeline">ffmpeg pipeline.</param>
    /// <param name="config">Live config.</param>
    /// <param name="logger">Logger.</param>
    public MusicService(
        VoiceConnectionManager voice,
        QueueService queue,
        IMusicResolver resolver,
        AudioPipeline pipeline,
        IPluginConfigProvider config,
        ILogger<MusicService>? logger = null)
    {
        _voice = voice;
        _queue = queue;
        _resolver = resolver;
        _pipeline = pipeline;
        _config = config;
        _log = logger ?? NullLogger<MusicService>.Instance;
    }

    /// <summary>Queue service (commands display against it).</summary>
    public QueueService Queue => _queue;

    /// <summary>Whether a playback loop is alive for the guild.</summary>
    public bool IsPlaying(ulong guildId) => _playing.ContainsKey(guildId);

    /// <summary>Live pause switch (null when not playing).</summary>
    public PlaybackControls? Controls(ulong guildId)
        => _playing.TryGetValue(guildId, out var pb) ? pb.Controls : null;

    /// <summary>Search, enqueue, and auto-start when idle (gated by the
    /// MusicAutoPlay config flag and an existing connection-less state).</summary>
    /// <param name="guildId">Guild.</param>
    /// <param name="voiceChannelId">Invoker's voice channel.</param>
    /// <param name="query">Free-text library query.</param>
    /// <param name="ct">Cancellation.</param>
    /// <returns>Result copy (never null).</returns>
    public async Task<MusicEnqueueResult> EnqueueSearchAsync(
        ulong guildId,
        ulong voiceChannelId,
        string query,
        CancellationToken ct)
    {
        var matches = await _resolver.SearchAsync(query, 5, ct).ConfigureAwait(false);
        if (matches.Count == 0)
        {
            return new MusicEnqueueResult(0, 0, false, null, _queue.Current(guildId));
        }

        return await EnqueueAsync(guildId, voiceChannelId, matches, ct).ConfigureAwait(false);
    }

    /// <summary>Enqueue tracks and auto-start when idle (see
    /// <see cref="EnqueueSearchAsync"/> for result semantics).</summary>
    /// <param name="guildId">Guild.</param>
    /// <param name="voiceChannelId">Invoker's voice channel.</param>
    /// <param name="tracks">Tracks.</param>
    /// <param name="ct">Cancellation.</param>
    /// <returns>Result.</returns>
    public Task<MusicEnqueueResult> EnqueueAsync(
        ulong guildId,
        ulong voiceChannelId,
        IReadOnlyList<QueueTrack> tracks,
        CancellationToken ct)
    {
        if (tracks.Count == 0)
        {
            return Task.FromResult(
                new MusicEnqueueResult(0, 0, false, null, _queue.Current(guildId)));
        }

        var snapshot = _queue.Enqueue(guildId, tracks);
        var position = snapshot.Upcoming.Count - tracks.Count + 1; // first new item

        var start = _config.Current.MusicAutoPlay
                    && !_playing.ContainsKey(guildId)
                    && voiceChannelId != 0;
        if (start)
        {
            StartLoop(guildId, voiceChannelId);
        }

        return Task.FromResult(new MusicEnqueueResult(
            tracks.Count,
            position,
            start,
            start ? _queue.Current(guildId)?.Title : null,
            _queue.Current(guildId)));
    }

    /// <summary>Toggle pause. False when nothing plays.</summary>
    /// <param name="guildId">Guild.</param>
    /// <returns>True when the state changed to paused.</returns>
    public bool Pause(ulong guildId)
    {
        if (!_playing.TryGetValue(guildId, out var pb))
        {
            return false;
        }

        pb.Controls.IsPaused = true;
        return true;
    }

    /// <summary>Resume. False when nothing plays.</summary>
    /// <param name="guildId">Guild.</param>
    /// <returns>True when resumed.</returns>
    public bool Resume(ulong guildId)
    {
        if (!_playing.TryGetValue(guildId, out var pb))
        {
            return false;
        }

        pb.Controls.IsPaused = false;
        return true;
    }

    /// <summary>Skip the current track: cancels the per-track CTS so the
    /// loop records Skipped and advances. When not playing but the queue has
    /// a current item (edge), advances directly.</summary>
    /// <param name="guildId">Guild.</param>
    /// <returns>The track now current after the skip, or null when the queue
    /// is exhausted.</returns>
    public QueueTrack? Skip(ulong guildId)
    {
        if (_playing.TryGetValue(guildId, out var pb))
        {
            pb.SkipRequested = true;
            pb.TrackCts?.Cancel();
            return _queue.Current(guildId); // loop will advance; display uses next tick
        }

        return _queue.RecordEnd(guildId, TrackEndReason.Skipped);
    }

    /// <summary>Stop playback and leave the voice channel (queue kept).</summary>
    /// <param name="guildId">Guild.</param>
    /// <returns>True when a loop was running.</returns>
    public bool Stop(ulong guildId)
    {
        if (!_playing.TryGetValue(guildId, out var pb))
        {
            return false;
        }

        pb.StopRequested = true;
        try
        {
            pb.Cts.Cancel();
        }
        catch (ObjectDisposedException)
        {
            // loop already tore down — it already left voice
        }

        return true;
    }

    /// <summary>Resolve the playable file for a queued track (commands may
    /// pre-check; the loop calls it per track). Null = unplayable.</summary>
    /// <param name="track">Track.</param>
    /// <param name="ct">Cancellation.</param>
    /// <returns>Playable or null.</returns>
    public Task<PlayableItem?> ResolveAsync(QueueTrack track, CancellationToken ct)
        => _resolver.ResolveAsync(track.ItemId, ct);

    private void StartLoop(ulong guildId, ulong voiceChannelId)
    {
        var pb = new GuildPlayback { VoiceChannelId = voiceChannelId };
        if (!_playing.TryAdd(guildId, pb))
        {
            return;
        }

        pb.Loop = Task.Run(() => PlaybackLoopAsync(guildId, pb), CancellationToken.None);
    }

    private async Task PlaybackLoopAsync(ulong guildId, GuildPlayback pb)
    {
        IVoiceEndpoint? endpoint = null;
        try
        {
            endpoint = await _voice
                .JoinAsync(guildId, pb.VoiceChannelId, pb.Cts.Token)
                .ConfigureAwait(false);
            await using var pcm = await endpoint
                .CreatePcmStreamAsync(pb.Cts.Token)
                .ConfigureAwait(false);

            while (!pb.StopRequested && !pb.Cts.IsCancellationRequested)
            {
                var track = _queue.Current(guildId) ?? _queue.StartNext(guildId);
                if (track is null)
                {
                    break; // queue exhausted → idle (voice manager's idle
                           // auto-leave takes the connection from here)
                }

                pb.SkipRequested = false;
                pb.TrackCts = CancellationTokenSource.CreateLinkedTokenSource(pb.Cts.Token);
                var reason = await RunTrackAsync(guildId, pb, endpoint, pcm, track, pb.TrackCts.Token)
                    .ConfigureAwait(false);

                _queue.RecordEnd(guildId, reason);
                if (reason == TrackEndReason.Stopped)
                {
                    break;
                }
            }
        }
        catch (OperationCanceledException)
        {
            // normal stop path
        }
        catch (Exception ex)
        {
            _log.LogError(ex, "Music loop failed for guild {GuildId}", guildId);
            _queue.RecordEnd(guildId, TrackEndReason.Disconnected);
        }
        finally
        {
            var leave = pb.StopRequested;
            _playing.TryRemove(guildId, out _);
            pb.Cts.Dispose();
            if (leave)
            {
                try
                {
                    await _voice.LeaveAsync(guildId, CancellationToken.None).ConfigureAwait(false);
                }
                catch (Exception ex)
                {
                    _log.LogDebug(ex, "Leave after stop failed for guild {GuildId}", guildId);
                }
            }
        }
    }

    private async Task<TrackEndReason> RunTrackAsync(
        ulong guildId,
        GuildPlayback pb,
        IVoiceEndpoint endpoint,
        Stream pcm,
        QueueTrack track,
        CancellationToken ct)
    {
        PlayableItem? item;
        try
        {
            item = await _resolver.ResolveAsync(track.ItemId, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            return pb.StopRequested ? TrackEndReason.Stopped : TrackEndReason.Skipped;
        }

        if (item is null)
        {
            _log.LogWarning("Unplayable track {ItemId} ({Title})", track.ItemId, track.Title);
            return TrackEndReason.Failed;
        }

        // Refresh the endpoint handle in case a voice-server change moved us.
        try
        {
            _ = endpoint.ListenerCount;
        }
        catch (Exception)
        {
            // endpoint state is informational here; the manager reconnects
        }

        try
        {
            await _pipeline.RunAsync(
                new AudioPipelineRequest
                {
                    InputPath = item.Path,
                    VolumePercent = Math.Clamp(_config.Current.MusicDefaultVolume, 0, 100),
                    OnAudioBytes = _ => _voice.Touch(guildId)
                },
                pcm,
                pb.Controls,
                ct).ConfigureAwait(false);
            return pb.SkipRequested ? TrackEndReason.Skipped : TrackEndReason.Completed;
        }
        catch (OperationCanceledException)
        {
            if (pb.StopRequested)
            {
                return TrackEndReason.Stopped;
            }

            return pb.SkipRequested ? TrackEndReason.Skipped : TrackEndReason.Disconnected;
        }
        catch (TranscodeException ex)
        {
            _log.LogWarning(
                "Track {ItemId} failed ({Error}): {Detail}",
                track.ItemId,
                ex.Error,
                ex.Detail);
            return TrackEndReason.Failed;
        }
    }

    /// <inheritdoc />
    public async ValueTask DisposeAsync()
    {
        foreach (var (guildId, pb) in _playing.ToArray())
        {
            pb.StopRequested = true;
            try
            {
                pb.Cts.Cancel();
            }
            catch (ObjectDisposedException)
            {
                // loop already finished — nothing to stop
            }

            if (pb.Loop is { } loop)
            {
                try
                {
                    await loop.ConfigureAwait(false);
                }
                catch (Exception ex)
                {
                    _log.LogDebug(ex, "Music loop shutdown threw for guild {GuildId}", guildId);
                }
            }
        }
    }

    private sealed class GuildPlayback
    {
        public CancellationTokenSource Cts = new();
        public CancellationTokenSource? TrackCts;
        public PlaybackControls Controls = new();
        public Task? Loop;
        public ulong VoiceChannelId;
        public volatile bool StopRequested;
        public volatile bool SkipRequested;
    }
}
