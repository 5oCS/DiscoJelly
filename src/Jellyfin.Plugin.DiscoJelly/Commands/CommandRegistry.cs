using System.Collections.Concurrent;
using Jellyfin.Plugin.DiscoJelly.Configuration;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.DiscoJelly.Commands;

/// <summary>
/// In-process slash-command router (M1.4, issue #20): registration with
/// collision detection, allowlist gating at dispatch, and per-command
/// failure isolation. Publishing to Discord (scope + guild allowlist) is
/// driven by <see cref="Bot.DiscordBotService"/> from
/// <see cref="Definitions"/>.
/// </summary>
public sealed class CommandRegistry
{
    /// <summary>Default defer race threshold (Discord's 3 s window minus margin).</summary>
    internal const int DefaultDeferThresholdMs = 2500;

    private readonly ConcurrentDictionary<string, CommandDefinition> _commands =
        new(StringComparer.OrdinalIgnoreCase);

    private readonly ILogger<CommandRegistry> _logger;
    private readonly IPluginConfigProvider _config;
    private readonly int _deferThresholdMs;

    /// <summary>
    /// Initializes a new instance of the <see cref="CommandRegistry"/> class.
    /// </summary>
    /// <param name="logger">Logger.</param>
    /// <param name="config">Live configuration (scope + allowlist).</param>
    public CommandRegistry(ILogger<CommandRegistry> logger, IPluginConfigProvider config)
        : this(logger, config, DefaultDeferThresholdMs)
    {
    }

    /// <summary>
    /// Test-only constructor with a shortened defer threshold so slow-handler
    /// tests do not wait out the real 2.5 s window.
    /// </summary>
    internal CommandRegistry(ILogger<CommandRegistry> logger, IPluginConfigProvider config, int deferThresholdMs)
    {
        _logger = logger;
        _config = config;
        _deferThresholdMs = deferThresholdMs;
    }

    /// <summary>Number of registered commands.</summary>
    public int Count => _commands.Count;

    /// <summary>
    /// Registered commands in stable name order, ready for publishing.
    /// </summary>
    public IReadOnlyList<CommandDefinition> Definitions =>
        _commands.Values
            .Where(c => c.Publish) // component routes are dispatched, not published
            .OrderBy(c => c.Name, StringComparer.Ordinal)
            .ToList();

    /// <summary>
    /// Registers a button/component route keyed by its custom id
    /// (M5.6/#52). Component routes dispatch through the same
    /// <see cref="DispatchAsync"/> pipeline (scope gating + failure
    /// isolation) but are never published as slash commands.
    /// </summary>
    /// <param name="customId">Exact component custom id.</param>
    /// <param name="handler">Click handler.</param>
    public void RegisterComponent(string customId, Func<IDiscoInteraction, Task> handler)
    {
        ArgumentNullException.ThrowIfNull(customId);
        ArgumentNullException.ThrowIfNull(handler);
        Register(new CommandDefinition(customId, "component", handler, Publish: false));
    }

    /// <summary>
    /// Registers a command. On name collision the first registration wins
    /// and a warning is logged (issue #20: modules must not silently
    /// shadow each other).
    /// </summary>
    /// <param name="definition">Command definition.</param>
    public void Register(CommandDefinition definition)
    {
        ArgumentNullException.ThrowIfNull(definition);

        if (!_commands.TryAdd(definition.Name, definition))
        {
            _logger.LogWarning(
                "Command '{Command}' is already registered; keeping the first handler",
                definition.Name);
        }
    }

    /// <summary>
    /// Routes an interaction to its handler. Unknown commands are ignored;
    /// commands invoked outside the configured scope get an ephemeral
    /// refusal; handler exceptions are contained and answered with an
    /// ephemeral failure so a broken module never breaks the gateway.
    /// </summary>
    /// <param name="interaction">Incoming interaction.</param>
    /// <returns>Task.</returns>
    public async Task DispatchAsync(IDiscoInteraction interaction)
    {
        ArgumentNullException.ThrowIfNull(interaction);

        if (!_commands.TryGetValue(interaction.CommandName, out var definition))
        {
            // Empty names mean the interaction is not an application
            // command or a routed component (e.g. a modal or an
            // unrecognized interaction type) — log the concrete kinds so
            // the next occurrence is diagnosable from the log alone
            // (issue #97: the bare '""' gave no way to tell what arrived).
            if (string.IsNullOrEmpty(interaction.CommandName))
            {
                _logger.LogWarning(
                    "Ignored interaction with an empty command name (interaction {InteractionKind}, data {DataKind})",
                    interaction.Raw?.GetType().Name ?? "unknown",
                    interaction.Raw?.Data?.GetType().Name ?? "null");
            }
            else
            {
                _logger.LogWarning("Unknown command '{Command}' ignored", interaction.CommandName);

                // Answer instead of staying silent: an interaction that is
                // never acknowledged makes Discord show "The application did
                // not respond" (issue #105 — stale global command cache
                // after a rename, or a publish that failed). Ephemeral so
                // only the invoker sees the notice.
                if (!interaction.HasResponded)
                {
                    try
                    {
                        await interaction.RespondAsync(
                            "⚠️ That command isn't registered on this server. Command updates can take a minute to sync — try again shortly.",
                            ephemeral: true).ConfigureAwait(false);
                    }
                    catch (Exception ex)
                    {
                        _logger.LogDebug(ex, "Could not acknowledge unknown command '{Command}'", interaction.CommandName);
                    }
                }
            }

            return;
        }

        var config = _config.Current;

        // GuildOnly: only allowlisted guilds (DMs refused).
        // Global: allowed everywhere, including DMs — the allowlist then
        // only controls where commands are *published*, not who may run them.
        // Onboarding review buttons arrive from DMs (no guild context);
        // their authorization is the owner-role guard inside the handler,
        // so the guild-scope gate must not swallow them (M6.3/#56).
        var isReviewButton = interaction.CommandName
            .StartsWith("dj-onb-", StringComparison.Ordinal);
        var allowed = isReviewButton
                      || config.CommandScope == CommandScope.Global
                      || (interaction.GuildId is { } guildId && config.GuildAllowlist.Contains(guildId));

        if (!allowed)
        {
            _logger.LogWarning(
                "Command '{Command}' refused: guild {GuildId} is not in the allowlist",
                definition.Name,
                interaction.GuildId?.ToString() ?? "DM");
            try
            {
                await interaction.RespondAsync(
                    "⛔ This command is not allowed here.",
                    ephemeral: true).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                _logger.LogDebug(ex, "Could not deliver allowlist refusal for '{Command}'", definition.Name);
            }

            return;
        }

        try
        {
            // Discord requires the initial response within 3 seconds; a
            // handler that does network or database work first (onboarding
            // DMs, health probes, role lookups) can blow past that and the
            // client shows "The application did not respond" even though the
            // handler later succeeds (issue #105). Race the handler against
            // the window and claim the interaction with a defer if it is
            // still running; the handler's own RespondAsync then delivers the
            // real output as a followup (see DiscoInteraction).
            var handlerTask = definition.Handler(interaction);
            var completed = await Task.WhenAny(handlerTask, Task.Delay(_deferThresholdMs)).ConfigureAwait(false);
            if (!ReferenceEquals(completed, handlerTask) && !interaction.HasResponded)
            {
                await interaction.DeferAsync(ephemeral: false).ConfigureAwait(false);
            }

            await handlerTask.ConfigureAwait(false);

            if (!interaction.ResponseSent)
            {
                // Handler returned without replying (directly or after a
                // defer): answer explicitly instead of leaving Discord's
                // placeholder up forever.
                await interaction.RespondAsync(
                    "⚠️ The command finished without a response.",
                    ephemeral: true).ConfigureAwait(false);
            }
        }
        catch (Exception ex)
        {
            // One failing module must not poison the interaction pipeline.
            _logger.LogError(ex, "Command '{Command}' failed", definition.Name);
            try
            {
                await interaction.RespondAsync(
                    "⚠️ The command failed to run.",
                    ephemeral: true).ConfigureAwait(false);
            }
            catch (Exception respondEx)
            {
                _logger.LogDebug(respondEx, "Could not deliver failure notice for '{Command}'", definition.Name);
            }
        }
    }
}
