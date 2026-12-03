using System.Text.Json;
using Jellyfin.Plugin.DiscoJelly.Bot;
using Jellyfin.Plugin.DiscoJelly.Configuration;
using Jellyfin.Plugin.DiscoJelly.Security;
using Jellyfin.Plugin.DiscoJelly.Sso;
using MediaBrowser.Common.Api;
using MediaBrowser.Common.Configuration;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.DiscoJelly.Api;

/// <summary>
/// Admin API for Discord SSO (M2, issue #30): client-secret management,
/// configuration summary for the config page, and live health probing
/// (configured flags, bot presence in the guild, Discord API reachability).
/// </summary>
[ApiController]
[Authorize(Policy = Policies.RequiresElevation)]
[Route("DiscoJelly/api/sso")]
public class SsoApiController : ControllerBase
{
    private const string JsonContentType = "application/json; charset=utf-8";

    private readonly ISecretStore _secrets;
    private readonly IPluginConfigProvider _config;
    private readonly IDiscordOAuthService _discord;
    private readonly Health.HealthMonitoringService _health;
    private readonly Sso.PasswordTicketService _tickets;
    private readonly Sso.AccountLinkService _linkService;
    private readonly MediaBrowser.Controller.Library.IUserManager _users;
    private readonly ILogger<SsoApiController> _logger;

    /// <summary>Initializes a new instance of the <see cref="SsoApiController"/> class.</summary>
    public SsoApiController(
        ISecretStore secrets,
        IPluginConfigProvider config,
        IDiscordOAuthService discord,
        Health.HealthMonitoringService health,
        Sso.PasswordTicketService tickets,
        Sso.AccountLinkService linkService,
        MediaBrowser.Controller.Library.IUserManager users,
        ILogger<SsoApiController> logger)
    {
        ArgumentNullException.ThrowIfNull(secrets);
        ArgumentNullException.ThrowIfNull(config);
        ArgumentNullException.ThrowIfNull(discord);
        ArgumentNullException.ThrowIfNull(health);
        ArgumentNullException.ThrowIfNull(tickets);
        ArgumentNullException.ThrowIfNull(linkService);
        ArgumentNullException.ThrowIfNull(users);
        ArgumentNullException.ThrowIfNull(logger);
        _secrets = secrets;
        _config = config;
        _discord = discord;
        _health = health;
        _tickets = tickets;
        _linkService = linkService;
        _users = users;
        _logger = logger;
    }

    /// <summary>Admin-triggered password ticket result.</summary>
    /// <param name="Username">Jellyfin user the ticket is for.</param>
    /// <param name="SetPasswordUrl">Absolute URL of the embedded page.</param>
    public record PasswordIssueResponse(string Username, string SetPasswordUrl);

    /// <summary>Admin-triggered password ticket request.</summary>
    /// <param name="Username">Jellyfin username.</param>
    /// <param name="RevokeSessions">Overrides the config default when set.</param>
    public record PasswordIssueRequest(string Username, bool? RevokeSessions);

    /// <summary>An admin-managed Jellyfin↔Discord account link (issue #101 #2).</summary>
    /// <param name="JellyfinUserId">Jellyfin user GUID.</param>
    /// <param name="JellyfinUsername">Display name ("(deleted user)" when gone).</param>
    /// <param name="DiscordId">Discord user snowflake.</param>
    /// <param name="DiscordUsername">Discord username at link time (cosmetic).</param>
    /// <param name="LinkedAt">ISO-8601 UTC link time.</param>
    public record LinkedAccountDto(
        Guid JellyfinUserId,
        string JellyfinUsername,
        string DiscordId,
        string DiscordUsername,
        string LinkedAt);

    /// <summary>Admin direct-link request (issue #101 #2).</summary>
    /// <param name="JellyfinUserId">Jellyfin user GUID to bind.</param>
    /// <param name="DiscordId">Discord user snowflake (17–20 digits).</param>
    /// <param name="DiscordUsername">Optional Discord username (cosmetic).</param>
    public record AdminLinkRequest(Guid JellyfinUserId, string DiscordId, string? DiscordUsername);

    /// <summary>Error payload.</summary>
    public sealed class ErrorResponse
    {
        /// <summary>Error message.</summary>
        public string Error { get; set; } = string.Empty;
    }

    /// <summary>One probe row for the config-page health panel.</summary>
    /// <param name="Name">Probe name.</param>
    /// <param name="Status">healthy|degraded|error|disabled.</param>
    /// <param name="Detail">Human-readable detail.</param>
    /// <param name="CheckedAt">ISO-8601 probe time.</param>
    public record HealthProbeDto(
        string Name, string Status, string? Detail, string CheckedAt);

    /// <summary>Full health snapshot for the config page (M6.4/#57).</summary>
    /// <param name="Worst">Most severe status across probes.</param>
    /// <param name="CheckedAt">ISO-8601 snapshot time.</param>
    /// <param name="Probes">Per-subsystem probes.</param>
    public record HealthDetailResponse(
        string Worst, string CheckedAt, IReadOnlyList<HealthProbeDto> Probes);

    /// <summary>Request body for storing the OAuth client secret.</summary>
    /// <param name="Value">Client secret value; null clears it.</param>
    public record SecretRequest(string? Value);

    /// <summary>Status summary for the config page.</summary>
    /// <param name="SsoEnabled">Master switch.</param>
    /// <param name="ClientIdConfigured">Application (client) ID present.</param>
    /// <param name="ClientSecretConfigured">Client secret present.</param>
    /// <param name="BotTokenConfigured">Bot token present.</param>
    /// <param name="GuildConfigured">Guild gate present.</param>
    /// <param name="RoleGatingConfigured">Role admin/map config present.</param>
    /// <param name="RedirectUri">Callback URL to register with Discord.</param>
    public record StatusResponse(
        bool SsoEnabled,
        bool ClientIdConfigured,
        bool ClientSecretConfigured,
        bool BotTokenConfigured,
        bool GuildConfigured,
        bool RoleGatingConfigured,
        string RedirectUri);

    /// <summary>Health probe result.</summary>
    /// <param name="Configured">All required config present.</param>
    /// <param name="BotPingOk">Bot token verified against Discord just now.</param>
    /// <param name="BotPingError">Failure reason when the ping failed.</param>
    /// <param name="BotInGuild">Bot is a member of the configured guild.</param>
    /// <param name="Error">Configuration problems, if any.</param>
    public record HealthResponse(
        bool Configured,
        bool? BotPingOk,
        string? BotPingError,
        bool? BotInGuild,
        string? Error);

    /// <summary>Stores or clears the OAuth client secret.</summary>
    /// <param name="request">Secret value (null clears).</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>Status flag.</returns>
    [HttpPost("Secret")]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    public async Task<IActionResult> SetSecret([FromBody] SecretRequest request, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(request.Value))
        {
            await _secrets.DeleteAsync(DiscordOAuthService.SecretName, ct).ConfigureAwait(false);
        }
        else
        {
            await _secrets.SetAsync(
                DiscordOAuthService.SecretName,
                request.Value,
                ct).ConfigureAwait(false);
        }

        await SyncConfiguredFlagAsync(ct).ConfigureAwait(false);
        return NoContent();
    }

    /// <summary>Clears the OAuth client secret.</summary>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>Status flag.</returns>
    [HttpDelete("Secret")]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    public async Task<IActionResult> ClearSecret(CancellationToken ct)
    {
        await _secrets.DeleteAsync(DiscordOAuthService.SecretName, ct).ConfigureAwait(false);
        await SyncConfiguredFlagAsync(ct).ConfigureAwait(false);
        return NoContent();
    }

    /// <summary>Configuration summary for the config page.</summary>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>Status.</returns>
    /// <summary>
    /// Full per-subsystem health snapshot backing the config-page panel
    /// (M6.4, issue #57). Admin-elevated by the controller policy.
    /// </summary>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>Snapshot.</returns>
    [HttpGet("HealthDetail")]
    [ProducesResponseType(typeof(HealthDetailResponse), StatusCodes.Status200OK)]
    public async Task<ActionResult<HealthDetailResponse>> GetHealthDetail(
        CancellationToken ct)
    {
        var snapshot = await _health.SnapshotAsync(ct).ConfigureAwait(false);
        var response = new HealthDetailResponse(
            snapshot.Worst.ToString(),
            snapshot.CheckedAt.ToString("O"),
            snapshot.Probes.Select(p => new HealthProbeDto(
                p.Name, p.Status.ToString(), p.Detail,
                p.CheckedAt.ToString("O"))).ToList());
        return Ok(response);
    }

    /// <summary>
    /// Issues a set-password ticket for a user (M6.2 admin-trigger; also
    /// the live-testable half of the password flow that Discord's
    /// /password drives). Admin-elevated by the policy.
    /// </summary>
    /// <param name="request">Who gets the ticket.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>Ticket URL.</returns>
    [HttpPost("PasswordIssue")]
    [ProducesResponseType(typeof(PasswordIssueResponse), StatusCodes.Status200OK)]
    public async Task<ActionResult<PasswordIssueResponse>> IssuePassword(
        [FromBody] PasswordIssueRequest request, CancellationToken ct)
    {
        if (request is null || string.IsNullOrWhiteSpace(request.Username))
        {
            return BadRequest(new { error = "Username is required." });
        }

        var user = _users.GetUserByName(request.Username.Trim());
        if (user is null)
        {
            return NotFound(new
            {
                error = $"No Jellyfin user named '{request.Username.Trim()}'."
            });
        }

        var token = await _tickets.IssueAsync(
            user.Id, "system",
            request.RevokeSessions ?? _config.Current.PasswordRevokeSessionsDefault,
            ct).ConfigureAwait(false);

        var baseUrl = (Request.Scheme + "://" + Request.Host.Value).TrimEnd('/');
        var url = baseUrl + "/DiscordAuth/PasswordPage?token=" + Uri.EscapeDataString(token);
        return Ok(new PasswordIssueResponse(user.Username, url));
    }

    [HttpGet("Status")]
    [ProducesResponseType(typeof(StatusResponse), StatusCodes.Status200OK)]
    public async Task<ActionResult<StatusResponse>> GetStatus(CancellationToken ct)
    {
        var configuration = _config.Current;
        var clientSecret = await _secrets.ExistsAsync(
            DiscordOAuthService.SecretName, ct).ConfigureAwait(false);
        return new StatusResponse(
            configuration.SsoEnabled,
            !string.IsNullOrWhiteSpace(configuration.ApplicationId),
            clientSecret,
            await _secrets.ExistsAsync(DiscordBotService.BotTokenSecretName, ct).ConfigureAwait(false),
            !string.IsNullOrWhiteSpace(configuration.SsoGuildId),
            configuration.RoleAdminIds.Count > 0 || configuration.RoleLibraryMap.Count > 0,
            BuildRedirectUri());
    }

    /// <summary>
    /// Live health: Discord API reachable with the bot token, and the bot
    /// present in the configured guild.
    /// </summary>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>Health.</returns>
    [HttpGet("Health")]
    [ProducesResponseType(typeof(HealthResponse), StatusCodes.Status200OK)]
    public async Task<ActionResult<HealthResponse>> GetHealth(CancellationToken ct)
    {
        var configuration = _config.Current;
        var clientSecret = await _secrets.ExistsAsync(
            DiscordOAuthService.SecretName, ct).ConfigureAwait(false);

        var problems = new List<string>();
        if (string.IsNullOrWhiteSpace(configuration.ApplicationId))
        {
            problems.Add("Application (client) ID is not set.");
        }

        if (!clientSecret)
        {
            problems.Add("OAuth client secret is not set.");
        }

        if (problems.Count > 0)
        {
            return new HealthResponse(
                Configured: false,
                BotPingOk: null,
                BotPingError: null,
                BotInGuild: null,
                Error: string.Join(' ', problems));
        }

        var botToken = await _secrets.GetAsync(DiscordBotService.BotTokenSecretName, ct).ConfigureAwait(false);
        if (string.IsNullOrWhiteSpace(botToken))
        {
            return new HealthResponse(
                Configured: true,
                BotPingOk: false,
                BotPingError: "Bot token is not set.",
                BotInGuild: false,
                Error: null);
        }

        var pingError = await _discord.PingBotAsync(botToken, ct).ConfigureAwait(false);
        if (pingError is not null)
        {
            return new HealthResponse(
                Configured: true,
                BotPingOk: false,
                BotPingError: pingError,
                BotInGuild: null,
                Error: null);
        }

        bool? inGuild = null;
        var guildId = configuration.SsoGuildId;
        if (!string.IsNullOrWhiteSpace(guildId))
        {
            try
            {
                inGuild = await _discord.IsBotInGuildAsync(botToken, guildId, ct).ConfigureAwait(false);
            }
            catch (DiscordOAuthException ex)
            {
                _logger.LogWarning(ex, "SSO guild presence probe failed.");
                return new HealthResponse(
                    Configured: true,
                    BotPingOk: true,
                    BotPingError: null,
                    BotInGuild: null,
                    Error: "Guild presence check failed: Discord error " +
                        ex.StatusCode?.ToString(System.Globalization.CultureInfo.InvariantCulture));
            }
        }

        return new HealthResponse(
            Configured: true,
            BotPingOk: true,
            BotPingError: null,
            BotInGuild: inGuild,
            Error: null);
    }

    /// <summary>
    /// Admin: every Jellyfin↔Discord account link, with usernames
    /// resolved (issue #101 #2).
    /// </summary>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>Link rows.</returns>
    [HttpGet("Links")]
    [ProducesResponseType(typeof(IReadOnlyList<LinkedAccountDto>), StatusCodes.Status200OK)]
    public async Task<ActionResult<IReadOnlyList<LinkedAccountDto>>> GetLinks(CancellationToken ct)
    {
        var links = await _linkService.GetAllAsync(ct).ConfigureAwait(false);
        var rows = new List<LinkedAccountDto>(links.Count);
        foreach (var link in links)
        {
            rows.Add(ToDto(link));
        }

        return rows;
    }

    /// <summary>
    /// Admin: bind an existing Jellyfin user to a Discord identity
    /// directly — no claim code (issue #101 #2).
    /// </summary>
    /// <param name="request">Link target.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>The stored link.</returns>
    [HttpPost("Links")]
    [ProducesResponseType(typeof(LinkedAccountDto), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ErrorResponse), StatusCodes.Status400BadRequest)]
    [ProducesResponseType(typeof(ErrorResponse), StatusCodes.Status404NotFound)]
    [ProducesResponseType(typeof(ErrorResponse), StatusCodes.Status409Conflict)]
    public async Task<ActionResult<LinkedAccountDto>> PostLink(
        AdminLinkRequest request,
        CancellationToken ct)
    {
        try
        {
            var entry = await _linkService.AdminLinkAsync(
                    request.JellyfinUserId,
                    request.DiscordId,
                    request.DiscordUsername,
                    ct)
                .ConfigureAwait(false);
            return Ok(ToDto(entry));
        }
        catch (ArgumentException ex)
        {
            return BadRequest(new ErrorResponse { Error = ex.Message });
        }
        catch (KeyNotFoundException ex)
        {
            return NotFound(new ErrorResponse { Error = ex.Message });
        }
        catch (InvalidOperationException ex)
        {
            return Conflict(new ErrorResponse { Error = ex.Message });
        }
    }

    /// <summary>
    /// Admin: remove an account link (issue #101 #2). Unlink semantics are
    /// the shared service's: presence grant cleared, role grants recomputed
    /// as unlinked, audit record written.
    /// </summary>
    /// <param name="jellyfinUserId">User to unlink.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>204, or 404 when no link existed.</returns>
    [HttpDelete("Links/{jellyfinUserId:guid}")]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    [ProducesResponseType(typeof(ErrorResponse), StatusCodes.Status404NotFound)]
    public async Task<ActionResult> DeleteLink(Guid jellyfinUserId, CancellationToken ct)
    {
        var removed = await _linkService.UnlinkAsync(jellyfinUserId, "admin", ct)
            .ConfigureAwait(false);
        if (!removed)
        {
            return NotFound(new ErrorResponse
            {
                Error = "That Jellyfin user has no link."
            });
        }

        return NoContent();
    }

    private LinkedAccountDto ToDto(Sso.LinkEntry link)
    {
        var username = _users.GetUserById(link.JellyfinUserId)?.Username ?? "(deleted user)";
        return new LinkedAccountDto(
            link.JellyfinUserId,
            username,
            link.DiscordId,
            link.DiscordUsername,
            link.LinkedAt.ToUniversalTime().ToString("O", System.Globalization.CultureInfo.InvariantCulture));
    }

    private async Task SyncConfiguredFlagAsync(CancellationToken ct)
    {
        var configuration = _config.Current;
        var hasSecret = await _secrets.ExistsAsync(
            DiscordOAuthService.SecretName, ct).ConfigureAwait(false);
        if (configuration.SsoClientSecretConfigured == hasSecret)
        {
            return;
        }

        configuration.SsoClientSecretConfigured = hasSecret;
        Plugin.Instance?.UpdateConfiguration(configuration);
    }

    private string BuildRedirectUri()
    {
        var request = HttpContext.Request;
        return (request.Scheme + "://" + request.Host.Value + "/DiscordAuth/Callback").TrimEnd('/');
    }
}
