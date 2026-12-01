using System.Text;
using Discord;
using Discord.WebSocket;
using Jellyfin.Plugin.DiscoJelly.Commands;
using Jellyfin.Plugin.DiscoJelly.Security;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.DiscoJelly.Bot;

/// <summary>
/// Production <see cref="IDiscordGateway"/> over Discord.NET's
/// <c>DiscordSocketClient</c> (M1.3). Notable choices (issue #19):
/// <list type="bullet">
/// <item>Intents: Guilds + GuildMembers + GuildVoiceStates only —
/// GuildPresences is deliberately NOT requested (privileged, and presence
/// tracking arrives later with M3).</item>
/// <item>Every Discord.Net log line passes through <see cref="LogScrubber"/>
/// with the live token before reaching our logger.</item>
/// <item>Discord.NET reconnects internally after blips; the bot service
/// treats <see cref="WaitForDisconnectAsync"/> as "check your state" rather
/// than tearing the session down unconditionally.</item>
/// </list>
/// </summary>
public sealed class DiscordGateway : IDiscordGateway
{
    private readonly DiscordSocketClient _client;
    private readonly ILogger<DiscordGateway> _logger;
    private readonly object _gate = new();

    private string? _liveToken;
    private TaskCompletionSource _disconnected =
        new(TaskCreationOptions.RunContinuationsAsynchronously);

    /// <summary>
    /// Initializes a new instance of the <see cref="DiscordGateway"/> class.
    /// </summary>
    /// <param name="logger">Logger; Discord messages are scrubbed first.</param>
    public DiscordGateway(ILogger<DiscordGateway> logger)
    {
        _logger = logger;

        var config = new DiscordSocketConfig
        {
            // No GuildPresences: privileged intent we do not need yet.
            GatewayIntents = GatewayIntents.Guilds
                             | GatewayIntents.GuildMembers
                             | GatewayIntents.GuildVoiceStates,
            LogLevel = LogSeverity.Info,
            ConnectionTimeout = 30_000,
            // M3 may update presence frequently; keep message queue shallow.
            MessageCacheSize = 0
        };

        _client = new DiscordSocketClient(config);
        _client.Log += OnDiscordLog;
        _client.Disconnected += OnDisconnected;
        _client.InteractionCreated += OnInteractionCreated;
    }

    /// <inheritdoc />
    public int LatencyMs => _client.Latency;

    /// <inheritdoc />
    public int GuildCount => _client.Guilds.Count;

    /// <summary>
    /// The bot's socket client — shared with M4's voice factory so voice
    /// and gateway events come from one connection (internal: not part of
    /// the <see cref="IDiscordGateway"/> boundary).
    /// </summary>
    internal DiscordSocketClient SocketClient => _client;

    /// <inheritdoc />
    public bool IsConnected => _client.ConnectionState == ConnectionState.Connected;

    /// <inheritdoc />
    public event Action<IDiscoInteraction>? InteractionReceived;

    /// <inheritdoc />
    public async Task LoginAsync(string token, CancellationToken ct)
    {
        lock (_gate)
        {
            _liveToken = token;
            // Fresh disconnect signal for this connection cycle.
            _disconnected = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        }

        await _client.LoginAsync(TokenType.Bot, token).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async Task StartAsync(CancellationToken ct)
    {
        await _client.StartAsync().ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async Task StopAsync(CancellationToken ct)
    {
        try
        {
            if (_client.ConnectionState != ConnectionState.Disconnected)
            {
                await _client.StopAsync().ConfigureAwait(false);
            }

            if (_client.LoginState != LoginState.LoggedOut)
            {
                await _client.LogoutAsync().ConfigureAwait(false);
            }
        }
        catch (Exception ex)
        {
            // Stop must stay idempotent: the bot service calls it on every
            // reconnect cycle and during shutdown.
            _logger.LogDebug(ex, "Gateway stop reported an (ignorable) error");
        }

        lock (_gate)
        {
            _liveToken = null;
        }
    }

    /// <inheritdoc />
    public async Task WaitForDisconnectAsync(CancellationToken ct)
    {
        Task wait;
        lock (_gate)
        {
            wait = _disconnected.Task;
        }

        await wait.WaitAsync(ct).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async Task SetPresenceAsync(string? details, string? state, bool listening, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (details is null)
        {
            // Null game clears the bot's activity (Discord.Net semantics).
            await _client.SetGameAsync(null, null, Discord.ActivityType.Watching).ConfigureAwait(false);
            return;
        }

        // Degraded single-line presence: SetGameAsync cannot carry a
        // separate state field, so the mapper's two lines are joined.
        var text = string.IsNullOrEmpty(state) ? details : $"{details} — {state}";
        await _client
            .SetGameAsync(text, null, listening ? Discord.ActivityType.Listening : Discord.ActivityType.Watching)
            .ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async Task OverwriteGlobalCommandsAsync(
        IReadOnlyList<CommandDefinition> commands,
        CancellationToken ct)
    {
        var properties = BuildProperties(commands);
        // Explicit interface implementation — must go through IDiscordClient.
        await ((IDiscordClient)_client)
            .BulkOverwriteGlobalApplicationCommand(properties)
            .ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async Task OverwriteGuildCommandsAsync(
        ulong guildId,
        IReadOnlyList<CommandDefinition> commands,
        CancellationToken ct)
    {
        var guild = _client.GetGuild(guildId);
        if (guild is null)
        {
            // Not fatal: the bot may not have joined the guild yet.
            _logger.LogWarning(
                "Bot is not a member of guild {GuildId}; skipping command overwrite",
                guildId);
            return;
        }

        var properties = BuildProperties(commands);
        await guild.BulkOverwriteApplicationCommandAsync(properties).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async Task SendDirectMessageAsync(
        string discordUserId,
        string content,
        CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (!ulong.TryParse(discordUserId, out var userId))
        {
            throw new ArgumentException(
                $"Discord user id '{discordUserId}' is not a snowflake",
                nameof(discordUserId));
        }

        var user = _client.GetUser(userId) as IUser
                   ?? await _client.Rest.GetUserAsync(userId).ConfigureAwait(false)
                   ?? throw new InvalidOperationException(
                       $"Discord user {userId} not found");
        var channel = await user.CreateDMChannelAsync().ConfigureAwait(false);
        await channel.SendMessageAsync(content).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async Task SendChannelMessageAsync(
        string channelId,
        string content,
        CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (!ulong.TryParse(channelId, out var id))
        {
            throw new ArgumentException(
                $"Discord channel id '{channelId}' is not a snowflake",
                nameof(channelId));
        }

        if (await _client.GetChannelAsync(id).ConfigureAwait(false) is not IMessageChannel channel)
        {
            throw new InvalidOperationException(
                $"Channel {channelId} is not reachable by the bot");
        }

        await channel.SendMessageAsync(content).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async Task<string?> SendDirectMessageWithButtonsAsync(
        string discordUserId,
        string content,
        IReadOnlyList<ComponentButton> buttons,
        CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (!ulong.TryParse(discordUserId, out var userId))
        {
            throw new ArgumentException(
                $"Discord user id '{discordUserId}' is not a snowflake",
                nameof(discordUserId));
        }

        var user = _client.GetUser(userId) as IUser
                   ?? await _client.Rest.GetUserAsync(userId).ConfigureAwait(false)
                   ?? throw new InvalidOperationException(
                       $"Discord user {userId} not found");
        try
        {
            var channel = await user.CreateDMChannelAsync().ConfigureAwait(false);
            var message = await channel.SendMessageAsync(
                content, false, null, null, null, null,
                BuildComponents(buttons)).ConfigureAwait(false);
            return message.Id.ToString(System.Globalization.CultureInfo.InvariantCulture);
        }
        catch (Exception ex) when (ex is Discord.Net.HttpException or ArgumentException)
        {
            // Closed DMs are the caller's fallback trigger, not an error.
            _logger.LogInformation(
                ex, "DM with buttons to {UserId} failed; caller may fall back.",
                userId);
            return null;
        }
    }

    /// <inheritdoc />
    public async Task<string?> SendChannelMessageWithButtonsAsync(
        string channelId,
        string content,
        IReadOnlyList<ComponentButton> buttons,
        CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (!ulong.TryParse(channelId, out var id))
        {
            throw new ArgumentException(
                $"Discord channel id '{channelId}' is not a snowflake",
                nameof(channelId));
        }

        if (await _client.GetChannelAsync(id).ConfigureAwait(false) is not IMessageChannel channel)
        {
            _logger.LogWarning(
                "Channel {ChannelId} is not reachable by the bot", channelId);
            return null;
        }

        var message = await channel.SendMessageAsync(
            content, false, null, null, null, null,
            BuildComponents(buttons)).ConfigureAwait(false);
        return message.Id.ToString(System.Globalization.CultureInfo.InvariantCulture);
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<string>> GetUserIdsWithRoleAsync(
        string guildId, string roleId, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (!ulong.TryParse(guildId, out var gid) ||
            !ulong.TryParse(roleId, out var rid))
        {
            return Array.Empty<string>();
        }

        var guild = _client.GetGuild(gid);
        if (guild is null)
        {
            return Array.Empty<string>();
        }

        var matched = new List<string>();
        await foreach (var batch in guild.GetUsersAsync().ConfigureAwait(false))
        {
            foreach (var user in batch)
            {
                if (user.RoleIds.Contains(rid))
                {
                    matched.Add(user.Id.ToString(
                        System.Globalization.CultureInfo.InvariantCulture));
                }
            }
        }

        return matched;
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<string>> GetMemberRolesAsync(
        string guildId, string userId, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (!ulong.TryParse(guildId, out var gid) ||
            !ulong.TryParse(userId, out var uid))
        {
            return Array.Empty<string>();
        }

        var guild = _client.GetGuild(gid);
        if (guild is null)
        {
            return Array.Empty<string>();
        }

        var member = await ((Discord.IGuild)guild).GetUserAsync(uid).ConfigureAwait(false);
        return member?.RoleIds
            .Select(r => r.ToString(System.Globalization.CultureInfo.InvariantCulture))
            .ToList() ?? (IReadOnlyList<string>)Array.Empty<string>();
    }

    private static MessageComponent? BuildComponents(IReadOnlyList<ComponentButton> buttons)
    {
        if (buttons is not { Count: > 0 })
        {
            return null;
        }

        var row = new ActionRowBuilder();
        foreach (var button in buttons)
        {
            row.AddComponent(new ButtonBuilder()
                .WithCustomId(button.CustomId)
                .WithLabel(button.Label)
                .WithStyle(button.Danger ? ButtonStyle.Danger : ButtonStyle.Success));
        }

        return new ComponentBuilder().AddRow(row).Build();
    }

    private static ApplicationCommandProperties[] BuildProperties(IReadOnlyList<CommandDefinition> commands)
    {
        var properties = new ApplicationCommandProperties[commands.Count];
        for (var i = 0; i < commands.Count; i++)
        {
            var builder = new SlashCommandBuilder
            {
                Name = commands[i].Name,
                Description = commands[i].Description
            };

            if (commands[i].Parameters is { Count: > 0 } parameters)
            {
                foreach (var parameter in parameters)
                {
                    builder = builder.AddOption(
                        parameter.Name,
                        parameter.Type switch
                        {
                            CommandParameterType.Integer => ApplicationCommandOptionType.Integer,
                            CommandParameterType.Boolean => ApplicationCommandOptionType.Boolean,
                            _ => ApplicationCommandOptionType.String
                        },
                        parameter.Description,
                        parameter.Required);
                }
            }

            properties[i] = builder.Build();
        }

        return properties;
    }

    private Task OnDisconnected(Exception exception)
    {
        _logger.LogWarning(exception, "Discord gateway disconnected");
        TaskCompletionSource signal;
        lock (_gate)
        {
            signal = _disconnected;
        }

        signal.TrySetResult();
        return Task.CompletedTask;
    }

    private Task OnInteractionCreated(SocketInteraction interaction)
    {
        InteractionReceived?.Invoke(new DiscoInteraction(interaction));
        return Task.CompletedTask;
    }

    private async Task OnDiscordLog(LogMessage message)
    {
        string? token;
        lock (_gate)
        {
            token = _liveToken;
        }

        // M1.3 exit criterion: the token value must never reach a log sink.
        var scrubbed = LogScrubber.Scrub(message.Message, new[] { token });

        var level = message.Severity switch
        {
            LogSeverity.Critical => LogLevel.Critical,
            LogSeverity.Error => LogLevel.Error,
            LogSeverity.Warning => LogLevel.Warning,
            LogSeverity.Info => LogLevel.Information,
            LogSeverity.Verbose => LogLevel.Debug,
            _ => LogLevel.Trace
        };

        _logger.Log(
            level,
            message.Exception,
            "Discord[{Source}]: {Message}",
            message.Source,
            scrubbed);

        await Task.CompletedTask.ConfigureAwait(false);
    }
}
