using System.Collections.Concurrent;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.Session;
using Jellyfin.Plugin.DiscoJelly.Configuration;
using Jellyfin.Plugin.DiscoJelly.Music;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.DiscoJelly.Music;

/// <summary>
/// Reverse bridge (M4.7/#45): Jellyfin web playback events from a user who
/// is *remote-controlling* (i.e. enqueued via the bridge) map onto the
/// Discord queue of the guild they enqueued into:
/// <list type="bullet">
/// <item>pause (progress with IsPaused) → music.Pause</item>
/// <item>resume (progress unpaused / playback start) → music.Resume</item>
/// <item>stop → skip the current track (deliberate: a full stop would kill
/// the party queue for everyone; the Discord-side /stop remains the real
/// stop — documented in the README music section)</item>
/// </list>
/// Users are only affected while marked (per bridge enqueue; in-memory,
/// documented). Non-controlling users' events are ignored entirely — normal
/// Jellyfin playback never touches Discord.
/// </summary>
public sealed class RemoteControlBridge : IHostedService
{
    private readonly ISessionManager _sessions;
    private readonly MusicService _music;
    private readonly IPluginConfigProvider _config;
    private readonly ILogger<RemoteControlBridge> _log;

    private readonly ConcurrentDictionary<Guid, ulong> _controlling = new();

    /// <summary>Initializes a new instance of the <see cref="RemoteControlBridge"/> class.</summary>
    /// <param name="sessions">Session manager (event source).</param>
    /// <param name="music">Playback orchestrator.</param>
    /// <param name="config">Live config (allowlist check).</param>
    /// <param name="logger">Logger.</param>
    public RemoteControlBridge(
        ISessionManager sessions,
        MusicService music,
        IPluginConfigProvider config,
        ILogger<RemoteControlBridge> logger)
    {
        _sessions = sessions;
        _music = music;
        _config = config;
        _log = logger;
    }

    /// <summary>Mark a user as remote-controlling a guild's queue (called
    /// by the bridge endpoint on every enqueue).</summary>
    /// <param name="userId">Jellyfin user.</param>
    /// <param name="guildId">Guild their queue lives in.</param>
    public void MarkControlling(Guid userId, ulong guildId)
        => _controlling[userId] = guildId;

    /// <summary>Test/diagnostics accessor: whether a user currently
    /// remote-controls some guild's queue.</summary>
    /// <param name="userId">Jellyfin user.</param>
    /// <returns>True when marked.</returns>
    public bool IsControlling(Guid userId) => _controlling.ContainsKey(userId);

    /// <inheritdoc />
    public Task StartAsync(CancellationToken cancellationToken)
    {
        _sessions.PlaybackProgress += OnProgress;
        _sessions.PlaybackStart += OnStart;
        _sessions.PlaybackStopped += OnStopped;
        return Task.CompletedTask;
    }

    /// <inheritdoc />
    public Task StopAsync(CancellationToken cancellationToken)
    {
        _sessions.PlaybackProgress -= OnProgress;
        _sessions.PlaybackStart -= OnStart;
        _sessions.PlaybackStopped -= OnStopped;
        return Task.CompletedTask;
    }

    private void OnStart(object? sender, PlaybackProgressEventArgs e)
        => Safe(e, "start", (_, guild) => _music.Resume(guild));

    private void OnProgress(object? sender, PlaybackProgressEventArgs e)
        => Safe(
            e,
            "progress",
            (data, guild) =>
            {
                if (data)
                {
                    _music.Pause(guild);
                }
                else
                {
                    _music.Resume(guild);
                }
            });

    private void OnStopped(object? sender, PlaybackStopEventArgs e)
    {
        if (e.Users is not { Count: > 0 } users)
        {
            return;
        }

        var userId = users[0].Id;
        if (!_controlling.TryGetValue(userId, out var guildId))
        {
            return;
        }

        // Remote stop = skip (documented); full stop stays Discord-side.
        var skipped = _music.Queue.Current(guildId) is not null;
        if (skipped)
        {
            _music.Skip(guildId);
            _log.LogInformation(
                "Remote stop from {UserId} → skipped current track in guild {GuildId}",
                userId, guildId);
        }
    }

    private void Safe(PlaybackProgressEventArgs e, string what, Action<bool, ulong> apply)
    {
        try
        {
            if (e.Users is not { Count: > 0 } users)
            {
                return;
            }

            var userId = users[0].Id;
            if (!_controlling.TryGetValue(userId, out var guildId))
            {
                return; // ordinary Jellyfin playback — never touches Discord
            }

            var paused = e.IsPaused;
            apply(paused, guildId);
            _log.LogDebug("Remote {What} (paused={Paused}) from {UserId} → guild {GuildId}",
                what, paused, userId, guildId);
        }
        catch (Exception ex)
        {
            // Events are raised by Jellyfin's bus — never propagate.
            _log.LogError(ex, "Remote control {What} handling failed", what);
        }
    }
}
