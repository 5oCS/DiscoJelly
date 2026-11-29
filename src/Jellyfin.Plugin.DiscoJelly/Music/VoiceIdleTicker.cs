using Jellyfin.Plugin.DiscoJelly.Music;
using Jellyfin.Plugin.DiscoJelly.Music.Voice;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.DiscoJelly.Music;

/// <summary>
/// Drives the voice manager's idle auto-leave sweep (M4.6/#44): every
/// <c>VoiceIdleTick</c> seconds, guilds with no active track AND (empty
/// channel OR elapsed idle window) get disconnected — this is the caller the
/// manager's TickIdleAsync was built for (#40).
/// </summary>
public sealed class VoiceIdleTicker : IHostedService, IDisposable
{
    private static readonly TimeSpan Period = TimeSpan.FromSeconds(15);

    private readonly VoiceConnectionManager _voice;
    private readonly QueueService _queue;
    private readonly ILogger<VoiceIdleTicker> _log;
    private readonly CancellationTokenSource _cts = new();
    private Task? _loop;

    /// <summary>Initializes a new instance of the <see cref="VoiceIdleTicker"/> class.</summary>
    /// <param name="voice">Voice manager.</param>
    /// <param name="queue">Queue (active-track predicate).</param>
    /// <param name="logger">Logger.</param>
    public VoiceIdleTicker(
        VoiceConnectionManager voice,
        QueueService queue,
        ILogger<VoiceIdleTicker> logger)
    {
        _voice = voice;
        _queue = queue;
        _log = logger;
    }

    /// <inheritdoc />
    public Task StartAsync(CancellationToken cancellationToken)
    {
        _loop = Task.Run(TickLoopAsync, CancellationToken.None);
        return Task.CompletedTask;
    }

    /// <inheritdoc />
    public async Task StopAsync(CancellationToken cancellationToken)
    {
        await _cts.CancelAsync().ConfigureAwait(false);
        if (_loop is { } loop)
        {
            try
            {
                await loop.WaitAsync(cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                // shutdown timeout — the loop also observes _cts
            }
        }
    }

    /// <inheritdoc />
    public void Dispose() => _cts.Dispose();

    private async Task TickLoopAsync()
    {
        while (!_cts.IsCancellationRequested)
        {
            try
            {
                await Task.Delay(Period, _cts.Token).ConfigureAwait(false);
                await _voice
                    .TickIdleAsync(g => _queue.Current(g) is not null, _cts.Token)
                    .ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch (Exception ex)
            {
                _log.LogError(ex, "Voice idle tick failed");
            }
        }
    }
}
