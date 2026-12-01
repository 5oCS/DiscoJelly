using Jellyfin.Plugin.DiscoJelly.Commands;
using Jellyfin.Plugin.DiscoJelly.Configuration;
using Jellyfin.Plugin.DiscoJelly.Security;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.DiscoJelly.Bot;

/// <summary>
/// Gateway lifecycle (M1.3, issue #19): reads the bot token from the
/// <see cref="ISecretStore"/>, connects through <see cref="IDiscordGateway"/>,
/// publishes slash commands per the configured scope, and retries with
/// exponential backoff (1s → 60s cap, ±20% jitter). No token → idle
/// without throwing. Token changes are picked up live via
/// <see cref="NotifyTokenChanged"/>.
/// </summary>
public sealed class DiscordBotService : BackgroundService
{
    /// <summary>SecretStore name of the Discord bot token.</summary>
    public const string BotTokenSecretName = "bot-token";

    private const long BackoffBaseMs = 1_000;
    private const long BackoffMaxMs = 60_000;

    private readonly ISecretStore _secrets;
    private readonly IDiscordGateway _gateway;
    private readonly IPluginConfigProvider _config;
    private readonly CommandRegistry _commands;
    private readonly SsoCommands? _ssoCommands;
    private readonly MusicCommands? _musicCommands;
    private readonly GamificationCommands? _gamificationCommands;
    private readonly MusicUtilityCommands? _musicUtilityCommands;
    private readonly OnboardingCommands? _onboardingCommands;
    private readonly HealthCommands? _healthCommands;
    private readonly AuditCommands? _auditCommands;
    private readonly ILogger<DiscordBotService> _logger;
    private readonly Random _random;
    private readonly Func<TimeSpan, CancellationToken, Task> _delay;
    private int _placeholdersRegistered;

    // Binary semaphore acting as a one-shot wake signal: NotifyTokenChanged
    // releases it, the loop consumes it. Capped at one permit so bursts of
    // notifications collapse into a single wake-up.
    private readonly SemaphoreSlim _wakeSignal = new(0, 1);

    private volatile BotState _state = BotState.Stopped;

    /// <summary>
    /// Production constructor used by DI.
    /// </summary>
    /// <param name="secrets">Encrypted secret store.</param>
    /// <param name="gateway">Discord gateway.</param>
    /// <param name="config">Live plugin configuration.</param>
    /// <param name="commands">Command registry.</param>
    /// <param name="logger">Logger.</param>
    /// <param name="ssoCommands">SSO command registrar (M2); optional so M1 tests construct unchanged.</param>
    /// <param name="musicCommands">Music command registrar (M4); optional likewise.</param>
    public DiscordBotService(
        ISecretStore secrets,
        IDiscordGateway gateway,
        IPluginConfigProvider config,
        CommandRegistry commands,
        ILogger<DiscordBotService> logger,
        SsoCommands? ssoCommands = null,
        MusicCommands? musicCommands = null,
        MusicUtilityCommands? musicUtilityCommands = null,
        GamificationCommands? gamificationCommands = null,
        OnboardingCommands? onboardingCommands = null,
        HealthCommands? healthCommands = null,
        AuditCommands? auditCommands = null)
        : this(secrets, gateway, config, commands, logger, Random.Shared, Task.Delay, ssoCommands, musicCommands, musicUtilityCommands, gamificationCommands, onboardingCommands, healthCommands, auditCommands)
    {
    }

    /// <summary>
    /// Test constructor: seeded <see cref="Random"/> for deterministic
    /// backoff and a replaceable delay so tests run instantly.
    /// </summary>
    internal DiscordBotService(
        ISecretStore secrets,
        IDiscordGateway gateway,
        IPluginConfigProvider config,
        CommandRegistry commands,
        ILogger<DiscordBotService> logger,
        Random random,
        Func<TimeSpan, CancellationToken, Task> delay,
        SsoCommands? ssoCommands = null,
        MusicCommands? musicCommands = null,
        MusicUtilityCommands? musicUtilityCommands = null,
        GamificationCommands? gamificationCommands = null,
        OnboardingCommands? onboardingCommands = null,
        HealthCommands? healthCommands = null,
        AuditCommands? auditCommands = null)
    {
        _ssoCommands = ssoCommands;
        _musicCommands = musicCommands;
        _musicUtilityCommands = musicUtilityCommands;
        _gamificationCommands = gamificationCommands;
        _onboardingCommands = onboardingCommands;
        _healthCommands = healthCommands;
        _auditCommands = auditCommands;
        _secrets = secrets;
        _gateway = gateway;
        _config = config;
        _commands = commands;
        _logger = logger;
        _random = random;
        _delay = delay;

        _gateway.InteractionReceived += OnInteractionReceived;
        _config.Changed += OnConfigChanged;
    }

    /// <summary>Current lifecycle state.</summary>
    public BotState State => _state;

    /// <summary>Raised after every state transition (M6 health watches this).</summary>
    public event EventHandler<BotState>? StateChanged;

    /// <summary>Latest gateway latency in milliseconds.</summary>
    public int LatencyMs => _gateway.LatencyMs;

    /// <summary>Number of guilds the bot has joined.</summary>
    public int GuildCount => _gateway.GuildCount;

    /// <summary>Slash commands currently registered in-process.</summary>
    public int RegisteredCommandCount => _commands.Count;

    /// <summary>
    /// Wakes the loop so it re-reads the token and configuration. Called by
    /// the config API after set/clear token and after config saves.
    /// </summary>
    public void NotifyTokenChanged()
    {
        try
        {
            _wakeSignal.Release();
        }
        catch (SemaphoreFullException)
        {
            // Already pending — one wake is enough.
        }
    }

    /// <summary>
    /// Runs the connection loop until the host shuts down.
    /// </summary>
    /// <param name="stoppingToken">Host shutdown token.</param>
    /// <returns>Task.</returns>
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        // Single registration path for production and tests — the DI factory
        // must not also register, or every registration would collide-warn.
        if (Interlocked.Exchange(ref _placeholdersRegistered, 1) == 0)
        {
            new PlaceholderCommands().RegisterAll(_commands);
            _ssoCommands?.Register(_commands);
            _musicCommands?.Register(_commands);
            _musicUtilityCommands?.Register(_commands);
            _gamificationCommands?.Register(_commands);
            _onboardingCommands?.Register(_commands);
            _healthCommands?.Register(_commands);
            _auditCommands?.Register(_commands);
        }

        var attempt = 0;
        var everConnected = false;

        try
        {
            while (!stoppingToken.IsCancellationRequested)
            {
                string? token;
                try
                {
                    token = await _secrets
                        .GetAsync(BotTokenSecretName, stoppingToken)
                        .ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    break;
                }

                if (string.IsNullOrWhiteSpace(token))
                {
                    // No token: idle (no crash loop, no exception spam).
                    SetState(BotState.Stopped);
                    _logger.LogWarning(
                        "Bot token not configured; gateway idle — set it in the DiscoJelly configuration page");
                    try
                    {
                        await _wakeSignal.WaitAsync(stoppingToken).ConfigureAwait(false);
                    }
                    catch (OperationCanceledException)
                    {
                        break;
                    }

                    continue;
                }

                try
                {
                    if (!_gateway.IsConnected)
                    {
                        SetState(everConnected ? BotState.Reconnecting : BotState.Connecting);

                        // Clear any half-open session before (re)login so a
                        // failed attempt cannot leave Discord.NET logged in.
                        await _gateway.StopAsync(stoppingToken).ConfigureAwait(false);
                        await _gateway.LoginAsync(token, stoppingToken).ConfigureAwait(false);
                        await _gateway.StartAsync(stoppingToken).ConfigureAwait(false);
                        attempt = 0;

                        await PublishCommandsAsync(stoppingToken).ConfigureAwait(false);
                    }

                    everConnected = true;
                    SetState(BotState.Connected);
                    _logger.LogInformation(
                        "Gateway connected ({GuildCount} guilds, {CommandCount} commands)",
                        _gateway.GuildCount,
                        _commands.Count);

                    var signal = await WaitForSignalAsync(stoppingToken).ConfigureAwait(false);
                    if (signal == LoopSignal.Wake)
                    {
                        var latest = await _secrets
                            .GetAsync(BotTokenSecretName, stoppingToken)
                            .ConfigureAwait(false);

                        if (!string.Equals(latest, token, StringComparison.Ordinal))
                        {
                            // New token: tear down and reconnect with it.
                            _logger.LogInformation("Bot token changed; restarting gateway");
                            await _gateway.StopAsync(CancellationToken.None).ConfigureAwait(false);
                            continue;
                        }

                        // Same token: a configuration save (scope/allowlist)
                        // happened — republish without dropping the session.
                        await PublishCommandsAsync(stoppingToken).ConfigureAwait(false);
                        continue;
                    }

                    // Socket dropped. Discord.NET may already be recovering
                    // internally; the next iteration reconnects only if it
                    // did not.
                    SetState(BotState.Reconnecting);
                    attempt++;
                    await _delay(CalculateBackoff(attempt, _random), stoppingToken)
                        .ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
                {
                    break;
                }
                catch (Exception ex)
                {
                    SetState(BotState.Reconnecting);
                    _logger.LogWarning(
                        ex,
                        "Gateway attempt failed (attempt {Attempt}); retrying with backoff",
                        attempt + 1);
                    attempt++;
                    try
                    {
                        await _delay(CalculateBackoff(attempt, _random), stoppingToken)
                            .ConfigureAwait(false);
                    }
                    catch (OperationCanceledException)
                    {
                        break;
                    }
                }
            }
        }
        finally
        {
            SetState(BotState.Stopped);
            try
            {
                await _gateway.StopAsync(CancellationToken.None).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                _logger.LogDebug(ex, "Gateway stop during shutdown reported an error");
            }
        }
    }

    /// <summary>
    /// Exponential backoff with jitter: base 1s doubling per attempt, capped
    /// at 60s, scaled by a random factor in [0.8, 1.2] (±20%, issue #19).
    /// Internal + deterministic under a seeded <see cref="Random"/> so tests
    /// can assert the sequence.
    /// </summary>
    /// <param name="attempt">1-based failure attempt.</param>
    /// <param name="random">Random source.</param>
    /// <returns>Delay before the next attempt.</returns>
    internal static TimeSpan CalculateBackoff(int attempt, Random random)
    {
        ArgumentNullException.ThrowIfNull(random);

        var exponent = Math.Clamp(attempt - 1, 0, 10);
        var baseMs = Math.Min(BackoffBaseMs * (1L << exponent), BackoffMaxMs);
        var jitter = 0.8 + (random.NextDouble() * 0.4);

        // Cap AFTER jitter so the 60 s ceiling is absolute.
        return TimeSpan.FromMilliseconds(Math.Min(baseMs * jitter, BackoffMaxMs));
    }

    private enum LoopSignal
    {
        Disconnect,
        Wake
    }

    private async Task<LoopSignal> WaitForSignalAsync(CancellationToken ct)
    {
        // Linked CTS so the losing waiter can be retired: an orphaned
        // SemaphoreSlim waiter would silently consume the NEXT wake permit
        // and a config save would be missed.
        using var wakeCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var wakeTask = _wakeSignal.WaitAsync(wakeCts.Token);
        var disconnectTask = _gateway.WaitForDisconnectAsync(ct);

        var completed = await Task.WhenAny(wakeTask, disconnectTask).ConfigureAwait(false);
        await wakeCts.CancelAsync().ConfigureAwait(false);
        ct.ThrowIfCancellationRequested();

        return completed == wakeTask ? LoopSignal.Wake : LoopSignal.Disconnect;
    }

    private void OnInteractionReceived(IDiscoInteraction interaction) =>
        _ = Task.Run(async () =>
        {
            try
            {
                await _commands.DispatchAsync(interaction).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Unhandled dispatch error for '{Command}'", interaction.CommandName);
            }
        });

    private void OnConfigChanged(object? sender, PluginConfiguration configuration) =>
        NotifyTokenChanged();

    private async Task PublishCommandsAsync(CancellationToken ct)
    {
        var definitions = _commands.Definitions;
        if (definitions.Count == 0)
        {
            return;
        }

        var config = _config.Current;
        try
        {
            if (config.CommandScope == CommandScope.Global)
            {
                await _gateway.OverwriteGlobalCommandsAsync(definitions, ct).ConfigureAwait(false);
                _logger.LogInformation(
                    "Published {Count} commands globally",
                    definitions.Count);
                return;
            }

            if (config.GuildAllowlist.Count == 0)
            {
                _logger.LogWarning(
                    "Command scope is GuildOnly but the allowlist is empty; commands are not published anywhere");
                return;
            }

            foreach (var guildId in config.GuildAllowlist)
            {
                await _gateway.OverwriteGuildCommandsAsync(guildId, definitions, ct)
                    .ConfigureAwait(false);
            }

            _logger.LogInformation(
                "Published {Count} commands to {GuildCount} allowlisted guild(s)",
                definitions.Count,
                config.GuildAllowlist.Count);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // Discord rejects names already taken by another application on
            // the same guild — log and keep the gateway alive (issue #20).
            _logger.LogError(ex, "Failed to publish slash commands to Discord");
        }
    }

    private void SetState(BotState next)
    {
        var previous = _state;
        if (previous == next)
        {
            return;
        }

        _state = next;
        _logger.LogInformation("Bot state: {Previous} → {Next}", previous, next);
        try
        {
            StateChanged?.Invoke(this, next);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "A StateChanged subscriber threw");
        }
    }
}
