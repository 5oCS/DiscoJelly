using Jellyfin.Plugin.DiscoJelly.Bot;
using Jellyfin.Plugin.DiscoJelly.Configuration;
using Jellyfin.Plugin.DiscoJelly.Security;
using MediaBrowser.Common.Api;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;

namespace Jellyfin.Plugin.DiscoJelly.Api;

/// <summary>
/// Admin-only bot management API (M1.5, issue #21): token set/clear/status
/// and live gateway status. The token value is write-only — GET never
/// returns it, only whether one is configured.
/// </summary>
[ApiController]
[Authorize(Policy = Policies.RequiresElevation)]
[Route("DiscoJelly/api/bot")]
public class BotApiController : ControllerBase
{
    private const int MaxTokenLength = 2_048;

    private readonly ISecretStore _secrets;
    private readonly DiscordBotService _bot;
    private readonly IPluginConfigProvider _config;

    /// <summary>
    /// Initializes a new instance of the <see cref="BotApiController"/> class.
    /// </summary>
    /// <param name="secrets">Encrypted secret store.</param>
    /// <param name="bot">Bot lifecycle service.</param>
    /// <param name="config">Live plugin configuration.</param>
    public BotApiController(
        ISecretStore secrets,
        DiscordBotService bot,
        IPluginConfigProvider config)
    {
        _secrets = secrets;
        _bot = bot;
        _config = config;
    }

    /// <summary>Request body for setting the bot token.</summary>
    /// <param name="Value">The bot token; never echoed back.</param>
    public record TokenRequest(string Value);

    /// <summary>Token configuration flag. Never contains the value.</summary>
    /// <param name="Configured">Whether a token is stored.</param>
    public record TokenStatusResponse(bool Configured);

    /// <summary>Gateway status for the config page.</summary>
    /// <param name="State">Bot lifecycle state.</param>
    /// <param name="LatencyMs">Latest gateway latency.</param>
    /// <param name="GuildCount">Guilds the bot has joined.</param>
    /// <param name="RegisteredCommands">In-process command count.</param>
    public record BotStatusResponse(
        string State,
        int LatencyMs,
        int GuildCount,
        int RegisteredCommands);

    /// <summary>
    /// Stores the bot token in the SecretStore, flips the configuration
    /// indicator, and wakes the gateway loop to reconnect with it.
    /// </summary>
    /// <param name="request">Token payload.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>Configured flag.</returns>
    [HttpPost("token")]
    [ProducesResponseType(typeof(TokenStatusResponse), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    public async Task<ActionResult<TokenStatusResponse>> SetToken(
        [FromBody] TokenRequest request,
        CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(request.Value))
        {
            return BadRequest(new { error = "Token value must not be empty." });
        }

        var value = request.Value.Trim();
        if (value.Length > MaxTokenLength)
        {
            return BadRequest(new { error = "Token value is implausibly long." });
        }

        await _secrets.SetAsync(DiscordBotService.BotTokenSecretName, value, ct)
            .ConfigureAwait(false);

        await SyncConfiguredFlagAsync(true, ct).ConfigureAwait(false);
        _bot.NotifyTokenChanged();

        // Only the flag — the value never leaves this process.
        return new TokenStatusResponse(Configured: true);
    }

    /// <summary>
    /// Removes the token and wakes the loop so the gateway stops.
    /// </summary>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>Configured flag.</returns>
    [HttpDelete("token")]
    [ProducesResponseType(typeof(TokenStatusResponse), StatusCodes.Status200OK)]
    public async Task<ActionResult<TokenStatusResponse>> DeleteToken(CancellationToken ct)
    {
        await _secrets.DeleteAsync(DiscordBotService.BotTokenSecretName, ct)
            .ConfigureAwait(false);

        await SyncConfiguredFlagAsync(false, ct).ConfigureAwait(false);
        _bot.NotifyTokenChanged();

        return new TokenStatusResponse(Configured: false);
    }

    /// <summary>
    /// Reports whether a token is stored. Never returns the value.
    /// </summary>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>Configured flag.</returns>
    [HttpGet("token")]
    [ProducesResponseType(typeof(TokenStatusResponse), StatusCodes.Status200OK)]
    public async Task<ActionResult<TokenStatusResponse>> GetToken(CancellationToken ct)
    {
        var configured = await _secrets
            .ExistsAsync(DiscordBotService.BotTokenSecretName, ct)
            .ConfigureAwait(false);
        return new TokenStatusResponse(Configured: configured);
    }

    /// <summary>
    /// Live gateway status for the config page's Test Connection area.
    /// </summary>
    /// <returns>State, latency, guild count, command count.</returns>
    [HttpGet("status")]
    [ProducesResponseType(typeof(BotStatusResponse), StatusCodes.Status200OK)]
    public ActionResult<BotStatusResponse> GetStatus() =>
        new BotStatusResponse(
            State: _bot.State.ToString(),
            LatencyMs: _bot.LatencyMs,
            GuildCount: _bot.GuildCount,
            RegisteredCommands: _bot.RegisteredCommandCount);

    private async Task SyncConfiguredFlagAsync(bool configured, CancellationToken ct)
    {
        _ = ct;
        var configuration = _config.Current;
        if (configuration.BotTokenConfigured == configured)
        {
            return;
        }

        configuration.BotTokenConfigured = configured;

        // UpdateConfiguration persists + raises ConfigurationChanged, which
        // the bot service already treats as a wake signal.
        Plugin.Instance?.UpdateConfiguration(configuration);
    }
}
