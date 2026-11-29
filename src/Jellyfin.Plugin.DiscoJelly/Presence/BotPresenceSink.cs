using Jellyfin.Plugin.DiscoJelly.Bot;
using Jellyfin.Plugin.DiscoJelly.Configuration;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.DiscoJelly.Presence;

/// <summary>
/// Degraded fallback sink (M3.6/#36): moves the BOT's own status to
/// "Watching … / Listening …" instead of a per-user profile activity.
/// Available only while the gateway is connected; it is deliberately
/// global (one bot presence), documented as the bot-embed degradation in
/// the fallback chain from M3.1.
/// </summary>
public sealed class BotPresenceSink : IPresenceSink
{
    private readonly IDiscordGateway _gateway;
    private readonly IPluginConfigProvider _config;
    private readonly ILogger<BotPresenceSink> _logger;
    private readonly object _gate = new();
    private CancellationTokenSource? _clearCts;
    private int _generation;

    /// <summary>
    /// Initializes a new instance of the <see cref="BotPresenceSink"/> class.
    /// </summary>
    /// <param name="gateway">Discord gateway.</param>
    /// <param name="config">Config provider.</param>
    /// <param name="logger">Logger.</param>
    public BotPresenceSink(
        IDiscordGateway gateway,
        IPluginConfigProvider config,
        ILogger<BotPresenceSink> logger)
    {
        _gateway = gateway;
        _config = config;
        _logger = logger;
    }

    /// <inheritdoc />
    public string Name => "bot-embed";

    /// <inheritdoc />
    public bool IsAvailable => _gateway.IsConnected;

    /// <inheritdoc />
    public Task StartAsync(PresenceContext ctx, CancellationToken ct = default)
        => Task.CompletedTask;

    /// <inheritdoc />
    public async Task UpdateAsync(PresenceState state, CancellationToken ct = default)
    {
        var activity = PresenceMapper.ToActivity(state, poster: null, DateTimeOffset.UtcNow);
        var details = activity.TryGetValue("details", out var d) ? d as string : null;
        var line = activity.TryGetValue("state", out var s) ? s as string : null;
        var listening = state.Kind == MediaKind.Song;

        lock (_gate)
        {
            _generation++;
            _clearCts?.Cancel();
            _clearCts = null;
        }

        await _gateway.SetPresenceAsync(details, line, listening, ct).ConfigureAwait(false);
        _logger.LogDebug("Bot presence updated for user {User}.", state.JellyfinUserId);
    }

    /// <inheritdoc />
    public async Task StopAsync(PresenceContext ctx, bool immediate = false, CancellationToken ct = default)
    {
        var delay = TimeSpan.FromSeconds(
            Math.Clamp(_config.Current.PresenceClearDelaySeconds, 0, 3600));

        if (immediate || delay <= TimeSpan.Zero)
        {
            CancelPending();
            await _gateway.SetPresenceAsync(null, null, false, ct).ConfigureAwait(false);
            return;
        }

        CancellationTokenSource cts;
        int generation;
        lock (_gate)
        {
            CancelPendingLocked();
            cts = new CancellationTokenSource();
            _clearCts = cts;
            generation = _generation;
        }

        _ = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(delay, cts.Token).ConfigureAwait(false);
                lock (_gate)
                {
                    if (generation != _generation)
                    {
                        return; // an update arrived — presence stays
                    }
                }

                await _gateway.SetPresenceAsync(null, null, false, CancellationToken.None)
                    .ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                // An update arrived — presence stays.
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Scheduled bot presence clear failed.");
            }
        }, CancellationToken.None);
    }

    private void CancelPending()
    {
        lock (_gate)
        {
            CancelPendingLocked();
        }
    }

    private void CancelPendingLocked()
    {
        _generation++;
        _clearCts?.Cancel();
        _clearCts = null;
    }
}
