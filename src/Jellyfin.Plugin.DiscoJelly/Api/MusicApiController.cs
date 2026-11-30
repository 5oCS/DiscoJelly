using System.Security.Claims;
using Jellyfin.Plugin.DiscoJelly.Configuration;
using Jellyfin.Plugin.DiscoJelly.Music;
using Jellyfin.Plugin.DiscoJelly.Sso;
using MediaBrowser.Common.Api;
using MediaBrowser.Controller;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.Audio;
using MediaBrowser.Controller.Library;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.DiscoJelly.Api;

/// <summary>Request body for the bridge enqueue (M4.7/#45).</summary>
/// <param name="ItemId">Jellyfin item id (GUID).</param>
public sealed record MusicEnqueueRequest(string ItemId);

/// <summary>Response for the bridge enqueue.</summary>
/// <param name="Enqueued">Tracks accepted (0 = rejected).</param>
/// <param name="Position">Queue position of the new track.</param>
/// <param name="Started">Whether playback started immediately.</param>
/// <param name="VoiceConnected">Whether the bot is currently in a voice channel.</param>
/// <param name="Message">Human-readable outcome.</param>
public sealed record MusicEnqueueResponse(
    int Enqueued,
    int Position,
    bool Started,
    bool VoiceConnected,
    string Message);

/// <summary>
/// Jellyfin-web → Discord bridge (M4.7/#45): <c>POST
/// /DiscoJelly/api/music/enqueue</c>. Authenticated as a normal Jellyfin
/// user (the dashboard/web caller), resolved to their M2 account link —
/// unlinked users get 403 with the remediation. The item lands in their
/// guild's queue (MusicBridgeGuildId, else the first allowlisted guild) and
/// the user is marked as remote-controlling so Jellyfin playback events
/// pause/resume/skip the Discord queue (reverse bridge).
/// </summary>
[Authorize]
[ApiController]
[Route("DiscoJelly/api/music")]
public sealed class MusicApiController : ControllerBase
{
    private readonly MusicService _music;
    private readonly ILinkStore _links;
    private readonly IUserManager _users;
    private readonly ILibraryManager _library;
    private readonly IPluginConfigProvider _config;
    private readonly RemoteControlBridge _remote;
    private readonly ILogger<MusicApiController> _log;

    /// <summary>Initializes a new instance of the <see cref="MusicApiController"/> class.</summary>
    public MusicApiController(
        MusicService music,
        ILinkStore links,
        IUserManager users,
        ILibraryManager library,
        IPluginConfigProvider config,
        RemoteControlBridge remote,
        ILogger<MusicApiController> logger)
    {
        _music = music;
        _links = links;
        _users = users;
        _library = library;
        _config = config;
        _remote = remote;
        _log = logger;
    }

    /// <summary>Enqueue an item into the caller's guild queue.</summary>
    /// <param name="request">Item to enqueue.</param>
    /// <param name="ct">Cancellation.</param>
    /// <returns>Outcome (incl. "summon required" when no voice connection).</returns>
    [HttpPost("enqueue")]
    [ProducesResponseType(typeof(MusicEnqueueResponse), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<ActionResult<MusicEnqueueResponse>> Enqueue(
        [FromBody] MusicEnqueueRequest request,
        CancellationToken ct)
    {
        var caller = ResolveCaller();
        if (caller is null)
        {
            return Problem("Could not resolve the calling user.", statusCode: 400);
        }

        var link = await _links
            .FindByJellyfinUserAsync(caller.Value, ct)
            .ConfigureAwait(false);
        if (link is null)
        {
            return StatusCode(StatusCodes.Status403Forbidden, new
            {
                error = "Discord account not linked — ask an admin for /discojelly-linkcode, then run /discojelly-linkclaim."
            });
        }

        var guildId = ResolveGuild();
        if (guildId is 0)
        {
            return NotFound(new
            {
                error = "No bridge guild configured (MusicBridgeGuildId) and the allowlist is empty."
            });
        }

        if (!Guid.TryParse(request?.ItemId, out var itemGuid))
        {
            return BadRequest(new { error = "ItemId must be a GUID." });
        }

        if (_library.GetItemById(itemGuid) is not Audio audio)
        {
            return NotFound(new { error = "Item not found or not audio." });
        }

        var attributed = _config.Current.MusicAttributeToUser ? caller : null;
        var track = new QueueTrack
        {
            ItemId = audio.Id.ToString("N"),
            Title = audio.Name ?? string.Empty,
            Artist = audio.Artists is { Count: > 0 } artists ? artists[0] : null,
            Album = audio.Album,
            Duration = audio.RunTimeTicks is > 0
                ? TimeSpan.FromTicks(audio.RunTimeTicks.Value)
                : null,
            Kind = Presence.MediaKind.Song,
            RequestedBy = caller.ToString() ?? "jellyfin",
            RequestedByUserId = attributed,
            EnqueuedAt = DateTimeOffset.UtcNow
        };

        var result = await _music
            .EnqueueAsync(guildId, voiceChannelId: 0, new[] { track }, ct)
            .ConfigureAwait(false);

        // Reverse bridge: this user's Jellyfin playback now controls the
        // guild queue (pause/resume/skip), until the bot restarts.
        _remote.MarkControlling(caller.Value, guildId);

        var voiceConnected = _music.Snapshot(guildId).VoiceConnected;
        var message = result.Enqueued == 0
            ? "Queue rejected the track."
            : voiceConnected
                ? $"Queued: {track.Title}"
                : $"Queued: {track.Title} — the bot is not in a voice channel yet; /discojelly-summon to start.";
        _log.LogInformation(
            "Bridge enqueue {Title} → guild {GuildId} by {User} (voice={Voice})",
            track.Title, guildId, link.DiscordUsername, voiceConnected);

        return new MusicEnqueueResponse(
            result.Enqueued,
            result.QueuePosition,
            result.Started,
            voiceConnected,
            message);
    }

    private Guid? ResolveCaller()
    {
        // Jellyfin's identity pipeline sets NameIdentifier to the user GUID;
        // fall back to the username claim for older pipelines.
        var idClaim = User.FindFirst(ClaimTypes.NameIdentifier)?.Value;
        if (Guid.TryParse(idClaim, out var id))
        {
            return id;
        }

        var name = User.Identity?.Name;
        return name is null ? null : _users.GetUserByName(name)?.Id;
    }

    private ulong ResolveGuild()
    {
        var config = _config.Current;
        if (config.MusicBridgeGuildId != 0)
        {
            return config.MusicBridgeGuildId;
        }

        return config.GuildAllowlist.FirstOrDefault();
    }
}
