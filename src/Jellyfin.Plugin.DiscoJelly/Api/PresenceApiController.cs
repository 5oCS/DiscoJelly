using System.Security.Claims;
using Jellyfin.Plugin.DiscoJelly.Configuration;
using Jellyfin.Plugin.DiscoJelly.Presence;
using Jellyfin.Plugin.DiscoJelly.Security;
using Jellyfin.Plugin.DiscoJelly.Sso;
using MediaBrowser.Common.Api;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.DiscoJelly.Api;

/// <summary>
/// User-facing presence link API (M3.7/#37): status, link (authorize
/// start), Discord callback (grant store), unlink (revoke + immediate
/// clear). Every user action runs as the *authenticated* caller — an
/// admin cannot link or unlink an account on someone else's behalf.
/// </summary>
[ApiController]
[Authorize]
[Route("DiscoJelly/api/presence")]
public class PresenceApiController : ControllerBase
{
    /// <summary>OAuth scopes for a presence link (M3.1).</summary>
    public static readonly IReadOnlyList<string> PresenceScopes =
        new[] { "openid", "sdk.social_layer_presence" };

    private readonly IPresenceLinkStore _links;
    private readonly PresenceOAuthStateStore _states;
    private readonly IDiscordOAuthService _oauth;
    private readonly IPluginConfigProvider _config;
    private readonly ISecretStore _secrets;
    private readonly ILogger<PresenceApiController> _logger;

    /// <summary>Initializes a new instance of the <see cref="PresenceApiController"/> class.</summary>
    public PresenceApiController(
        IPresenceLinkStore links,
        PresenceOAuthStateStore states,
        IDiscordOAuthService oauth,
        IPluginConfigProvider config,
        ISecretStore secrets,
        ILogger<PresenceApiController> logger)
    {
        _links = links;
        _states = states;
        _oauth = oauth;
        _config = config;
        _secrets = secrets;
        _logger = logger;
    }

    /// <summary>Current-user status for the link page + config page.</summary>
    /// <returns>Status payload.</returns>
    [HttpGet("Status")]
    [ProducesResponseType(typeof(PresenceStatus), StatusCodes.Status200OK)]
    public async Task<ActionResult<PresenceStatus>> GetStatus(CancellationToken ct)
    {
        var userId = CurrentUserId();
        if (userId is null)
        {
            return Unauthorized();
        }

        var cfg = _config.Current;
        var link = await _links.GetAsync(userId.Value, ct).ConfigureAwait(false);
        string? tag = link?.DiscordTag;
        if (link is not null && !string.IsNullOrEmpty(link.AccessToken))
        {
            try
            {
                var user = await _oauth.GetUserAsync(link.AccessToken, ct).ConfigureAwait(false);
                tag = user.Username;
            }
            catch (DiscordOAuthException ex)
            {
                // The tag is cosmetic — a stale access token must not fail
                // the status call.
                _logger.LogDebug(ex, "Discord tag lookup failed for status.");
            }
        }

        return new PresenceStatus
        {
            Enabled = cfg.PresenceEnabled,
            SpikeGo = HeadlessSpike.Go,
            HeadlessAvailable = HeadlessSpike.Go && !string.IsNullOrEmpty(cfg.ApplicationId),
            Linked = link is not null,
            DiscordTag = tag,
            PublicUrlValid = ArtworkResolver.IsValidPublicUrl(cfg.PresencePublicUrl),
            RedirectConfigured = !string.IsNullOrWhiteSpace(cfg.PresenceRedirectUri),
            HasSecret = await _secrets.ExistsAsync(DiscordOAuthService.SecretName, ct).ConfigureAwait(false)
        };
    }

    /// <summary>Admin: number of linked users (config page status line).</summary>
    /// <returns>Count payload.</returns>
    [Authorize(Policy = Policies.RequiresElevation)]
    [HttpGet("Links")]
    [ProducesResponseType(typeof(LinkCount), StatusCodes.Status200OK)]
    public async Task<ActionResult<LinkCount>> GetLinkCount(CancellationToken ct)
    {
        var links = await _links.ListAsync(ct).ConfigureAwait(false);
        return new LinkCount { Count = links.Count };
    }

    /// <summary>Start the link flow: returns the Discord authorize URL.</summary>
    /// <returns>Authorize URL payload.</returns>
    [HttpPost("Link")]
    [ProducesResponseType(typeof(LinkStartResponse), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ErrorResponse), StatusCodes.Status400BadRequest)]
    public ActionResult<LinkStartResponse> PostLink()
    {
        var userId = CurrentUserId();
        if (userId is null)
        {
            return Unauthorized();
        }

        var cfg = _config.Current;
        if (string.IsNullOrWhiteSpace(cfg.PresenceRedirectUri) ||
            !Uri.TryCreate(cfg.PresenceRedirectUri, UriKind.Absolute, out _))
        {
            return BadRequest(new ErrorResponse
            {
                Error = "Presence redirect URI is not configured."
            });
        }

        if (string.IsNullOrWhiteSpace(cfg.ApplicationId))
        {
            return BadRequest(new ErrorResponse
            {
                Error = "Discord application ID is not configured."
            });
        }

        var state = PkceUtils.GenerateState();
        var verifier = PkceUtils.GenerateCodeVerifier();
        var challenge = PkceUtils.ComputeChallengeS256(verifier);
        _states.Create(state, userId.Value, verifier);

        var url = _oauth.BuildAuthorizeUrl(state, challenge, cfg.PresenceRedirectUri, PresenceScopes);
        return new LinkStartResponse { Url = url, State = state };
    }

    /// <summary>
    /// Discord OAuth callback — deliberately unauthenticated: the browser
    /// arrives from discord.com with only code+state. The state binds the
    /// grant to the Jellyfin user who started the flow.
    /// </summary>
    /// <param name="code">Authorization code.</param>
    /// <param name="state">Opaque state.</param>
    /// <param name="error">OAuth error, when Discord reported one.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>Redirect back to the link page.</returns>
    [AllowAnonymous]
    [HttpGet("Callback")]
    public async Task<IActionResult> GetCallback(
        [FromQuery] string? code,
        [FromQuery] string? state,
        [FromQuery] string? error,
        CancellationToken ct)
    {
        if (!string.IsNullOrEmpty(error))
        {
            return RedirectWithError(error);
        }

        var entry = _states.Consume(state);
        if (entry is null)
        {
            return RedirectWithError("invalid_state");
        }

        if (string.IsNullOrEmpty(code))
        {
            return RedirectWithError("missing_code");
        }

        var cfg = _config.Current;
        try
        {
            var token = await _oauth.ExchangeCodeAsync(
                code, entry.Value.CodeVerifier, cfg.PresenceRedirectUri, ct).ConfigureAwait(false);
            var user = await _oauth.GetUserAsync(token.AccessToken, ct).ConfigureAwait(false);

            var now = DateTimeOffset.UtcNow;
            var link = new PresenceLink
            {
                JellyfinUserId = entry.Value.JellyfinUserId,
                DiscordUserId = user.Id,
                DiscordTag = user.Username,
                AccessToken = token.AccessToken,
                RefreshToken = token.RefreshToken,
                GrantedAt = now,
                ExpiresAt = now + TimeSpan.FromSeconds(token.ExpiresIn),
                LinkedAt = now
            };
            await _links.SetAsync(link, ct).ConfigureAwait(false);
            _logger.LogInformation(
                "Presence linked for Jellyfin user {User}.", entry.Value.JellyfinUserId);
            return Redirect("/web/ConfigurationPage?name=DiscoJellyPresenceLink&linked=1");
        }
        catch (DiscordOAuthException ex)
        {
            _logger.LogWarning(ex, "Presence link exchange failed.");
            return RedirectWithError("exchange_failed");
        }
    }

    /// <summary>Unlink the caller's presence and clear it immediately.</summary>
    /// <returns>Whether a link existed.</returns>
    [HttpPost("Unlink")]
    [ProducesResponseType(typeof(UnlinkResponse), StatusCodes.Status200OK)]
    public async Task<ActionResult<UnlinkResponse>> PostUnlink(CancellationToken ct)
    {
        var userId = CurrentUserId();
        if (userId is null)
        {
            return Unauthorized();
        }

        var link = await _links.GetAsync(userId.Value, ct).ConfigureAwait(false);
        var removed = await _links.DeleteAsync(userId.Value, ct).ConfigureAwait(false);
        if (link is not null && removed && !string.IsNullOrEmpty(link.AccessToken))
        {
            // Best effort — the link is already gone locally, and the
            // Unlinked event has already cleared live presence.
            var stale = link.AccessToken;
            _ = Task.Run(async () =>
            {
                try
                {
                    await _oauth.RevokeAsync(stale, ct).ConfigureAwait(false);
                }
                catch (Exception ex)
                {
                    _logger.LogDebug(ex, "Token revoke after unlink failed.");
                }
            }, CancellationToken.None);
        }

        return new UnlinkResponse { Removed = removed };
    }

    private Guid? CurrentUserId()
    {
        var raw = User.FindFirst("Jellyfin-UserId")?.Value;
        return Guid.TryParse(raw, out var id) ? id : null;
    }

    private IActionResult RedirectWithError(string error)
    {
        var target = "/web/ConfigurationPage?name=DiscoJellyPresenceLink&error=" +
                     Uri.EscapeDataString(error);
        return Redirect(target);
    }

    /// <summary>Status payload (M3.7/#37).</summary>
    public sealed class PresenceStatus
    {
        /// <summary>Feature enabled.</summary>
        public bool Enabled { get; set; }

        /// <summary>M3.1 spike outcome.</summary>
        public bool SpikeGo { get; set; }

        /// <summary>Headless sink currently usable.</summary>
        public bool HeadlessAvailable { get; set; }

        /// <summary>Whether the caller is linked.</summary>
        public bool Linked { get; set; }

        /// <summary>Discord tag when linked (cosmetic).</summary>
        public string? DiscordTag { get; set; }

        /// <summary>Public URL passes validation.</summary>
        public bool PublicUrlValid { get; set; }

        /// <summary>Presence redirect URI configured.</summary>
        public bool RedirectConfigured { get; set; }

        /// <summary>Whether the Discord client secret is stored.</summary>
        public bool HasSecret { get; set; }
    }

    /// <summary>Link start response.</summary>
    public sealed class LinkStartResponse
    {
        /// <summary>Discord authorize URL.</summary>
        public string Url { get; set; } = string.Empty;

        /// <summary>Opaque state.</summary>
        public string State { get; set; } = string.Empty;
    }

    /// <summary>Unlink response.</summary>
    public sealed class UnlinkResponse
    {
        /// <summary>Whether a link existed.</summary>
        public bool Removed { get; set; }
    }

    /// <summary>Admin link count.</summary>
    public sealed class LinkCount
    {
        /// <summary>Linked user count.</summary>
        public int Count { get; set; }
    }

    /// <summary>Error payload.</summary>
    public sealed class ErrorResponse
    {
        /// <summary>Error message.</summary>
        public string Error { get; set; } = string.Empty;
    }
}
