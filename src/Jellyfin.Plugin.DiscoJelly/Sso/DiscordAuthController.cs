using System.Security.Claims;
using System.Text;
using Jellyfin.Plugin.DiscoJelly.Authentication;
using Jellyfin.Plugin.DiscoJelly.Bot;
using Jellyfin.Plugin.DiscoJelly.Configuration;
using Jellyfin.Plugin.DiscoJelly.Security;
using MediaBrowser.Controller.Authentication;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.Session;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.DiscoJelly.Sso;

/// <summary>
/// Discord SSO browser flow (M2, issue #26): start → Discord consent →
/// callback → one-time handoff → Jellyfin session. The four flow
/// endpoints are anonymous by necessity (they run before any Jellyfin
/// session exists); everything privileged is admin- or login-gated.
///
/// Security posture: state is single-use with a 10-minute TTL and
/// constant-time compare; the access token is created server-side, kept in
/// a one-time handoff box, and NEVER placed in a URL; error pages never
/// echo attacker-controlled input.
/// </summary>
[ApiController]
[Route("DiscordAuth")]
public class DiscordAuthController : ControllerBase
{
    /// <summary>Scopes requested (identify + email + guilds for role sync).</summary>
    public static readonly IReadOnlyList<string> Scopes = new[] { "identify", "email", "guilds" };

    private const string HtmlContentType = "text/html; charset=utf-8";
    private static readonly string ProviderId = DiscoJellyAuthenticationProvider.ProviderId;

    private readonly OAuthStateStore _states;
    private readonly IDiscordOAuthService _discord;
    private readonly SsoHandoffStore _handoffs;
    private readonly ILinkStore _links;
    private readonly ISecretStore _secrets;
    private readonly IPluginConfigProvider _config;
    private readonly ISessionManager _sessions;
    private readonly IUserManager _users;
    private readonly IRoleSyncService _roleSync;
    private readonly PasswordTicketService _tickets;
    private readonly ILogger<DiscordAuthController> _logger;

    private const int MinPasswordLength = 8;

    /// <summary>Initializes a new instance of the <see cref="DiscordAuthController"/> class.</summary>
    public DiscordAuthController(
        OAuthStateStore states,
        IDiscordOAuthService discord,
        SsoHandoffStore handoffs,
        ILinkStore links,
        ISecretStore secrets,
        IPluginConfigProvider config,
        ISessionManager sessions,
        IUserManager users,
        IRoleSyncService roleSync,
        PasswordTicketService tickets,
        ILogger<DiscordAuthController> logger)
    {
        _states = states;
        _discord = discord;
        _handoffs = handoffs;
        _links = links;
        _secrets = secrets;
        _config = config;
        _sessions = sessions;
        _users = users;
        _roleSync = roleSync;
        _tickets = tickets;
        _logger = logger;
    }

    /// <summary>Request body for starting a flow from the login page.</summary>
    /// <param name="App">Client app name.</param>
    /// <param name="AppVersion">Client version.</param>
    /// <param name="DeviceId">Client device id.</param>
    /// <param name="DeviceName">Client device name.</param>
    public record StartRequest(string App, string AppVersion, string DeviceId, string DeviceName);

    /// <summary>Response carrying the Discord authorization URL.</summary>
    /// <param name="AuthorizeUrl">Where the browser must navigate next.</param>
    public record StartResponse(string AuthorizeUrl);

    /// <summary>Request body for the one-time session handoff.</summary>
    /// <param name="Nonce">Handoff nonce from the callback page.</param>
    /// <param name="AppName">Client app name (recorded on the session).</param>
    /// <param name="AppVersion">Client version (recorded on the session).</param>
    /// <param name="DeviceId">Client device id.</param>
    /// <param name="DeviceName">Client device name.</param>
    public record HandoffRequest(string Nonce, string AppName, string AppVersion, string DeviceId, string DeviceName);

    /// <summary>Session material for the browser to store.</summary>
    /// <param name="AccessToken">Jellyfin access token.</param>
    /// <param name="UserId">Authenticated user ID.</param>
    /// <param name="Username">Authenticated username.</param>
    public record HandoffResponse(string AccessToken, Guid UserId, string Username);

        /// <summary>
    /// Mints a state + PKCE pair and returns the Discord authorization URL
    /// for the browser to navigate to.
    /// </summary>
    /// <param name="request">Device context from the login page.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>Authorization URL.</returns>
    [HttpPost("Start")]
    [AllowAnonymous]
    [ProducesResponseType(typeof(StartResponse), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status503ServiceUnavailable)]
    public ActionResult<StartResponse> Start([FromBody] StartRequest request, CancellationToken ct)
    {
        _ = ct;
        var configuration = _config.Current;
        if (!configuration.SsoEnabled)
        {
            return StatusCode(StatusCodes.Status403Forbidden, new { error = "Discord SSO is disabled." });
        }

        if (string.IsNullOrWhiteSpace(configuration.ApplicationId))
        {
            return StatusCode(
                StatusCodes.Status503ServiceUnavailable,
                new { error = "Discord SSO is not configured (missing application ID)." });
        }

        var device = new SsoDeviceInfo(
            string.IsNullOrWhiteSpace(request.App) ? "Jellyfin Web" : Truncate(request.App, 64),
            string.IsNullOrWhiteSpace(request.AppVersion) ? "unknown" : Truncate(request.AppVersion, 32),
            string.IsNullOrWhiteSpace(request.DeviceId) ? "unknown" : Truncate(request.DeviceId, 128),
            string.IsNullOrWhiteSpace(request.DeviceName) ? "Web Browser" : Truncate(request.DeviceName, 64));

        var entry = _states.Create(device);
        var redirectUri = BuildRedirectUri();
        var url = _discord.BuildAuthorizeUrl(
            entry.State,
            PkceUtils.ComputeChallengeS256(entry.CodeVerifier),
            redirectUri,
            Scopes);
        return new StartResponse(url);
    }

    /// <summary>
    /// OAuth callback: validates state, exchanges the code, resolves or
    /// creates the Jellyfin user, establishes the session, and serves the
    /// one-time handoff page.
    /// </summary>
    /// <param name="code">Authorization code from Discord.</param>
    /// <param name="state">State echoed back by Discord.</param>
    /// <param name="iss">Issuer identifier (RFC 9207), optional.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>HTML handoff page or an HTML error.</returns>
    [HttpGet("Callback")]
    [AllowAnonymous]
    [ProducesResponseType(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    public async Task<IActionResult> Callback(
        [FromQuery] string? code,
        [FromQuery] string? state,
        [FromQuery] string? iss,
        CancellationToken ct)
    {
        var configuration = _config.Current;
        if (!configuration.SsoEnabled)
        {
            return Html(SsoCallbackPage.RenderError("Discord sign-in is disabled on this server."));
        }

        // RFC 9207: when Discord echoes the issuer, it must be Discord's.
        if (!string.IsNullOrEmpty(iss) && !string.Equals(iss, "https://discord.com", StringComparison.Ordinal))
        {
            _logger.LogWarning("SSO callback rejected: unexpected issuer.");
            return Html(SsoCallbackPage.RenderError("Sign-in failed validation."));
        }

        var entry = _states.Consume(state);
        if (entry is null || string.IsNullOrEmpty(code))
        {
            _logger.LogWarning("SSO callback rejected: missing, unknown, expired, or replayed state.");
            return BadRequestHtml("This sign-in attempt is invalid or has expired. Close this tab and try again.");
        }

        var redirectUri = BuildRedirectUri();
        DiscordTokenResponse token;
        DiscordUser discordUser;
        try
        {
            token = await _discord.ExchangeCodeAsync(code, entry.CodeVerifier, redirectUri, ct).ConfigureAwait(false);
            discordUser = await _discord.GetUserAsync(token.AccessToken, ct).ConfigureAwait(false);
        }
        catch (DiscordOAuthException ex)
        {
            _logger.LogWarning(ex, "Discord rejected the SSO callback exchange.");
            return Html(SsoCallbackPage.RenderError("Discord rejected the sign-in attempt. Try again in a moment."));
        }
        catch (InvalidOperationException ex)
        {
            _logger.LogWarning(ex, "SSO is not fully configured.");
            return Html(SsoCallbackPage.RenderError("Discord sign-in is not fully configured on this server."));
        }

        // Email must be verified when Discord provides one (behavior spec §5).
        if (!string.IsNullOrEmpty(discordUser.Email) && !discordUser.Verified)
        {
            _logger.LogWarning("SSO denied: Discord email is unverified for {DiscordId}.", discordUser.Id);
            return Html(SsoCallbackPage.RenderError(
                "Your Discord email address is not verified. Verify it in Discord, then try again."));
        }

        // --- Guild + role gates (M2, issues #26/#28) -----------------------
        var roles = new List<string>();
        var guildId = configuration.SsoGuildId;
        var gatingConfigured = configuration.RoleAdminIds.Count > 0 || configuration.RoleLibraryMap.Count > 0;
        if (!string.IsNullOrWhiteSpace(guildId))
        {
            var botToken = await _secrets.GetAsync(DiscordBotService.BotTokenSecretName, ct).ConfigureAwait(false);
            if (string.IsNullOrWhiteSpace(botToken))
            {
                _logger.LogError("SSO gated on guild {Guild} but no bot token is configured.", guildId);
                return Html(SsoCallbackPage.RenderError(
                    "Server misconfiguration: SSO requires the Discord bot token for guild checks."));
            }

            try
            {
                roles = (await _discord.GetMemberRolesAsync(botToken, guildId, discordUser.Id, ct)
                    .ConfigureAwait(false)).ToList();
            }
            catch (DiscordOAuthException ex) when (ex.StatusCode is 404)
            {
                _logger.LogInformation("SSO denied: {DiscordId} is not a member of the gated guild.", discordUser.Id);
                return Html(SsoCallbackPage.RenderError(
                    "Your Discord account is not a member of this server's Discord guild."));
            }
            catch (DiscordOAuthException ex)
            {
                _logger.LogWarning(ex, "SSO could not read guild membership.");
                return Html(SsoCallbackPage.RenderError("Could not verify Discord membership. Try again shortly."));
            }
        }
        else if (gatingConfigured)
        {
            _logger.LogError("Role gating is configured but SsoGuildId is empty.");
            return Html(SsoCallbackPage.RenderError(
                "Server misconfiguration: role gating requires a guild ID."));
        }

        if (gatingConfigured)
        {
            var matched = roles.Any(r => configuration.RoleAdminIds.Contains(r)) ||
                          configuration.RoleLibraryMap.Any(m => roles.Contains(m.RoleId));
            if (!matched && !configuration.GrantAllLibraries &&
                configuration.DefaultLibraryIds.Count == 0)
            {
                _logger.LogInformation(
                    "SSO denied: {DiscordId} holds no access-granting role (roles: {Roles}).",
                    discordUser.Id,
                    string.Join(',', roles));
                return Html(SsoCallbackPage.RenderError(
                    "Your Discord roles do not grant access to this server."));
            }
        }

        // --- Resolve or create the Jellyfin user ---------------------------
        var link = await _links.FindByDiscordUserAsync(discordUser.Id, ct).ConfigureAwait(false);
        Jellyfin.Database.Implementations.Entities.User? user = null;
        if (link is not null)
        {
            user = _users.GetUserById(link.JellyfinUserId);
            if (user is null)
            {
                _logger.LogWarning(
                    "SSO denied: linked Jellyfin user {UserId} no longer exists.",
                    link.JellyfinUserId);
                return Html(SsoCallbackPage.RenderError(
                    "The linked Jellyfin account no longer exists. Ask an administrator to re-link your account."));
            }
        }
        else if (configuration.SsoUserPolicy == SsoUserPolicy.AutoCreate)
        {
            var name = SanitizeUsername(discordUser.Username);
            if (string.IsNullOrEmpty(name))
            {
                return Html(SsoCallbackPage.RenderError(
                    "Your Discord username cannot be used as a Jellyfin username. Ask an administrator to link your account."));
            }

            if (_users.GetUserByName(name) is not null)
            {
                _logger.LogWarning(
                    "SSO denied: username collision for {Name} (Discord {DiscordId}).",
                    name,
                    discordUser.Id);
                return Html(SsoCallbackPage.RenderError(
                    "A Jellyfin account with your Discord username already exists. Ask an administrator to link it to your Discord account."));
            }

            user = await _users.CreateUserAsync(name).ConfigureAwait(false);
            link = await _links.LinkAsync(
                user.Id,
                discordUser.Id,
                discordUser.Username,
                user.AuthenticationProviderId,
                ct).ConfigureAwait(false);
            _logger.LogInformation("SSO auto-created Jellyfin user {User} for Discord {DiscordId}.", name, discordUser.Id);
        }
        else
        {
            _logger.LogInformation("SSO denied: {DiscordId} is not linked and policy is LinkOnly.", discordUser.Id);
            return Html(SsoCallbackPage.RenderError(
                "Your Discord account is not linked to a Jellyfin account yet. Ask an administrator to link it."));
        }

        // --- SSO-only password policy (M2, issue #27) ----------------------
        if (configuration.SsoOnlyForLinked)
        {
            if (!string.Equals(user.AuthenticationProviderId, ProviderId, StringComparison.Ordinal))
            {
                if (link is not null && link.OriginalProviderId is null)
                {
                    link.OriginalProviderId = user.AuthenticationProviderId;
                    await _links.LinkAsync(
                        user.Id, link.DiscordId, link.DiscordUsername, link.OriginalProviderId, ct)
                        .ConfigureAwait(false);
                }

                user.AuthenticationProviderId = ProviderId;
                await _users.UpdateUserAsync(user).ConfigureAwait(false);
            }
        }
        else if (link is not null &&
                 !string.IsNullOrEmpty(link.OriginalProviderId) &&
                 string.Equals(user.AuthenticationProviderId, ProviderId, StringComparison.Ordinal))
        {
            // Policy was turned back off: restore the pre-SSO provider so
            // password sign-in works again.
            user.AuthenticationProviderId = link.OriginalProviderId;
            await _users.UpdateUserAsync(user).ConfigureAwait(false);
        }

        // --- Role grants (M2, issue #28) -----------------------------------
        try
        {
            await _roleSync.SyncAsync(user, discordUser.Id, roles, ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // A role-sync hiccup must not block an otherwise valid login;
            // the background reconciler will retry.
            _logger.LogWarning(ex, "Role sync failed during SSO login for {User}.", user.Username);
        }

        // --- Establish the session (M2, issue #26) --------------------------
        var result = await _sessions.AuthenticateDirect(new AuthenticationRequest
        {
            UserId = user.Id,
            Username = user.Username,
            App = entry.Device.App,
            AppVersion = entry.Device.AppVersion,
            DeviceId = entry.Device.DeviceId,
            DeviceName = entry.Device.DeviceName,
            RemoteEndPoint = HttpContext.Connection.RemoteIpAddress?.ToString() ?? string.Empty
        }).ConfigureAwait(false);

        if (string.IsNullOrEmpty(result?.AccessToken))
        {
            _logger.LogError("AuthenticateDirect returned no access token for {User}.", user.Username);
            return Html(SsoCallbackPage.RenderError("Could not establish a Jellyfin session. Try again shortly."));
        }

        var nonce = _handoffs.Put(new PendingHandoff
        {
            Nonce = PkceUtils.GenerateState(),
            AccessToken = result.AccessToken,
            UserId = user.Id,
            Username = user.Username,
            ServerId = result.ServerId ?? string.Empty,
            CreatedAt = DateTimeOffset.UtcNow
        });

        _logger.LogInformation("SSO established session for {User} (Discord {DiscordId}).", user.Username, discordUser.Id);
        return Html(SsoCallbackPage.Render(nonce, BuildBaseUrl()));
    }

    /// <summary>
    /// One-time exchange of a handoff nonce for the session material.
    /// Single-use and two-minute TTL; the nonce is the only credential.
    /// </summary>
    /// <param name="request">Handoff request with nonce.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>Access token + user identity.</returns>
    [HttpPost("Handoff")]
    [AllowAnonymous]
    [ProducesResponseType(typeof(HandoffResponse), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status410Gone)]
    public ActionResult<HandoffResponse> Handoff([FromBody] HandoffRequest request, CancellationToken ct)
    {
        _ = ct;
        var handoff = _handoffs.Take(request.Nonce);
        if (handoff is null)
        {
            return StatusCode(StatusCodes.Status410Gone, new { error = "This sign-in has already completed or expired." });
        }

        return new HandoffResponse(handoff.AccessToken, handoff.UserId, handoff.Username);
    }

    /// <summary>
    /// Static login-page script (served to the middleware injection).
    /// </summary>
    /// <returns>JavaScript.</returns>
    [HttpGet("login.js")]
    [AllowAnonymous]
    public ContentResult LoginJs() =>
        Content(SsoLoginScript.JavaScript, "application/javascript; charset=utf-8");

    /// <summary>
    /// Anonymous reachability probe used by the config page.
    /// </summary>
    /// <returns>Always ok when the plugin is loaded.</returns>
    [HttpGet("Health")]
    [AllowAnonymous]
    public ActionResult Health() => Ok(new { ok = true });

    /// <summary>Embedded set-password page (M6.2, #55).</summary>
    [HttpGet("PasswordPage")]
    [AllowAnonymous]
    public async Task<ActionResult> SetPasswordPage(
        [FromQuery] string? token, CancellationToken cancellationToken)
    {
        if (!string.IsNullOrEmpty(token))
        {
            try
            {
                await _tickets.PeekAsync(token, cancellationToken).ConfigureAwait(false);
                return Html(PasswordPage.Render(token, null));
            }
            catch (KeyNotFoundException)
            {
                // fall through to the uniform error view
            }
        }

        return Html(PasswordPage.Render(
            null, PasswordTicketService.InvalidTicketMessage));
    }

    /// <summary>
    /// Applies a ticketed password change. Every ticket failure returns the
    /// same message (anti-enumeration); weak passwords count toward the
    /// five-attempt lockout.
    /// </summary>
    [HttpPost("Password")]
    [AllowAnonymous]
    public async Task<ActionResult> SetPassword(
        [FromBody] PasswordSetRequest? request, CancellationToken cancellationToken)
    {
        if (request is null || string.IsNullOrEmpty(request.Token))
        {
            return BadRequest(new
            {
                ok = false,
                error = PasswordTicketService.InvalidTicketMessage
            });
        }

        try
        {
            await _tickets.PeekAsync(request.Token, cancellationToken)
                .ConfigureAwait(false);
        }
        catch (KeyNotFoundException)
        {
            return BadRequest(new
            {
                ok = false,
                error = PasswordTicketService.InvalidTicketMessage
            });
        }

        if (string.IsNullOrEmpty(request.Password) ||
            request.Password.Length < MinPasswordLength)
        {
            try
            {
                await _tickets.RecordAttemptAsync(request.Token, cancellationToken)
                    .ConfigureAwait(false);
            }
            catch (KeyNotFoundException)
            {
                // raced out from under us — uniform response below
            }

            return BadRequest(new
            {
                ok = false,
                error = $"Password must be at least {MinPasswordLength} characters."
            });
        }

        if (request.Password != request.ConfirmPassword)
        {
            return BadRequest(new { ok = false, error = "Passwords do not match." });
        }

        try
        {
            await _tickets.SetPasswordAsync(
                request.Token, request.Password, cancellationToken)
                .ConfigureAwait(false);
        }
        catch (KeyNotFoundException)
        {
            return BadRequest(new
            {
                ok = false,
                error = PasswordTicketService.InvalidTicketMessage
            });
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Password set failed after ticket consumption.");
            return BadRequest(new
            {
                ok = false,
                error = "The password could not be set. Request a new link."
            });
        }

        return Ok(new { ok = true });
    }

    /// <summary>Request body for POST /DiscordAuth/Password.</summary>
    public sealed record PasswordSetRequest(
        string Token, string Password, string ConfirmPassword);

    private string BuildRedirectUri() => BuildBaseUrl() + "/DiscordAuth/Callback";

    private string BuildBaseUrl()
    {
        var request = HttpContext.Request;
        return (request.Scheme + "://" + request.Host.Value).TrimEnd('/');
    }

    private ContentResult Html(string content) =>
        Content(content, HtmlContentType);

    private ContentResult BadRequestHtml(string message) => new()
    {
        Content = SsoCallbackPage.RenderError(message),
        ContentType = HtmlContentType,
        // ContentResult defaults to 200 — the RFC-visible status for an
        // invalid/replayed state must actually be 400 (caught by the M2
        // container test).
        StatusCode = StatusCodes.Status400BadRequest
    };

    private static string Truncate(string value, int max) =>
        value.Length <= max ? value : value[..max];

    /// <summary>
    /// Conservative username derivation: trim, drop control characters and
    /// Jellyfin's structural separators, cap length. Never silently maps
    /// two different Discord users onto one name — collisions deny instead.
    /// </summary>
    internal static string SanitizeUsername(string raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            return string.Empty;
        }

        var sb = new StringBuilder(Math.Min(raw.Length, 64));
        foreach (var ch in raw.Trim())
        {
            if (sb.Length >= 64)
            {
                break;
            }

            if (char.IsControl(ch) || ch is '/' or '\\' or '<' or '>')
            {
                continue;
            }

            sb.Append(ch);
        }

        return sb.ToString().Trim();
    }
}
