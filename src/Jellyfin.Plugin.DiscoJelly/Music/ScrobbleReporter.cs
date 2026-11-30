using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.Session;
using Jellyfin.Plugin.DiscoJelly.Configuration;
using Jellyfin.Plugin.DiscoJelly.Music;
using MediaBrowser.Model.Session;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Jellyfin.Plugin.DiscoJelly.Music;

/// <summary>What the reporter is announcing (M4.7/#45).</summary>
public enum PlayAction
{
    /// <summary>Track started.</summary>
    Start,

    /// <summary>Periodic progress (30 s cadence).</summary>
    Progress,

    /// <summary>Track ended/stopped.</summary>
    Stop
}

/// <summary>
/// Reports bot playback into Jellyfin's session play-state so resume points
/// and M5 stats accrue (M4.7/#45). The issue's HTTP stub maps 1:1 onto
/// <c>ISessionManager.OnPlayback*</c> — same payloads the REST endpoints
/// (<c>/Sessions/{id}/Playing[/Progress]</c) construct, but in-proc: no
/// token juggling, no extra HTTP hop.
///
/// Attribution: <see cref="QueueTrack.RequestedByUserId"/> (end-to-end
/// correlation id) resolves to the requester's ACTIVE Jellyfin session.
/// Unlinked requesters follow <c>MusicScrobbleUnlinked</c>: "skip" (default,
/// documented) or "service" (<c>MusicScrobbleServiceUser</c> — their
/// session, when active). No session at all ⇒ skip quietly (the bot has no
/// session of its own in M4). Errors are logged non-fatally — scrobbling
/// must never break playback.
/// </summary>
public sealed class ScrobbleReporter
{
    private static readonly TimeSpan ActiveWindow = TimeSpan.FromMinutes(5);

    private readonly ISessionManager _sessions;
    private readonly IPluginConfigProvider _config;
    private readonly IUserManager _users;
    private readonly ILogger<ScrobbleReporter> _log;

    /// <summary>Initializes a new instance of the <see cref="ScrobbleReporter"/> class.</summary>
    /// <param name="sessions">Session manager.</param>
    /// <param name="users">User manager (service-user resolution).</param>
    /// <param name="config">Live config.</param>
    /// <param name="logger">Logger.</param>
    public ScrobbleReporter(
        ISessionManager sessions,
        IUserManager users,
        IPluginConfigProvider config,
        ILogger<ScrobbleReporter>? logger = null)
    {
        _sessions = sessions;
        _users = users;
        _config = config;
        _log = logger ?? NullLogger<ScrobbleReporter>.Instance;
    }

    /// <summary>Report one play-state event. Never throws.</summary>
    /// <param name="track">Track (its correlation id picks the session).</param>
    /// <param name="action">Event.</param>
    /// <param name="positionTicks">Current position (100 ns ticks).</param>
    /// <param name="isPaused">Paused flag (progress only).</param>
    /// <param name="ct">Cancellation.</param>
    /// <returns>Task (errors are swallowed after logging).</returns>
    public async Task ReportAsync(
        QueueTrack track,
        PlayAction action,
        long positionTicks,
        bool isPaused = false,
        CancellationToken ct = default)
    {
        var config = _config.Current;
        if (!config.MusicScrobbleEnabled)
        {
            return;
        }

        try
        {
            var sessionId = ResolveSessionId(track, config);
            if (sessionId is null)
            {
                _log.LogDebug(
                    "Scrobble {Action} for {Title}: no session (requester {User}, mode {Mode})",
                    action, track.Title, track.RequestedByUserId, config.MusicScrobbleUnlinked);
                return;
            }

            switch (action)
            {
                case PlayAction.Start:
                    await _sessions.OnPlaybackStart(new PlaybackStartInfo
                    {
                        SessionId = sessionId,
                        ItemId = Guid.Parse(track.ItemId),
                        PositionTicks = positionTicks,
                        CanSeek = true,
                        IsPaused = false,
                        PlayMethod = PlayMethod.DirectPlay
                    }).ConfigureAwait(false);
                    break;

                case PlayAction.Progress:
                    await _sessions.OnPlaybackProgress(new PlaybackProgressInfo
                    {
                        SessionId = sessionId,
                        ItemId = Guid.Parse(track.ItemId),
                        PositionTicks = positionTicks,
                        CanSeek = true,
                        IsPaused = isPaused,
                        PlayMethod = PlayMethod.DirectPlay
                    }).ConfigureAwait(false);
                    break;

                case PlayAction.Stop:
                    await _sessions.OnPlaybackStopped(new PlaybackStopInfo
                    {
                        SessionId = sessionId,
                        ItemId = Guid.Parse(track.ItemId),
                        PositionTicks = positionTicks,
                        Failed = false
                    }).ConfigureAwait(false);
                    break;
            }
        }
        catch (Exception ex)
        {
            _log.LogWarning(ex, "Scrobble {Action} failed for {Title}", action, track.Title);
        }
    }

    private string? ResolveSessionId(QueueTrack track, PluginConfiguration config)
    {
        var userId = track.RequestedByUserId;
        if (userId is null)
        {
            if (!string.Equals(config.MusicScrobbleUnlinked, "service", StringComparison.OrdinalIgnoreCase)
                || string.IsNullOrWhiteSpace(config.MusicScrobbleServiceUser))
            {
                return null; // default: documented skip
            }

            userId = _users.GetUserByName(config.MusicScrobbleServiceUser)?.Id;
            if (userId is null)
            {
                _log.LogWarning(
                    "Scrobble service user {User} not found", config.MusicScrobbleServiceUser);
                return null;
            }
        }

        var sessions = _sessions.GetSessions(
            userId.Value,
            deviceId: null,
            (int)ActiveWindow.TotalSeconds,
            controllableUserToCheck: null,
            isApiKey: false);

        return sessions
            .OrderByDescending(s => s.LastActivityDate)
            .Select(s => s.Id)
            .FirstOrDefault();
    }
}
