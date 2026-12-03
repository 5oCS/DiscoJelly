using System.Collections.Concurrent;
using Discord.WebSocket;
using Jellyfin.Plugin.DiscoJelly.Bot;
using Jellyfin.Plugin.DiscoJelly.Commands;
using Jellyfin.Plugin.DiscoJelly.Configuration;
using Jellyfin.Plugin.DiscoJelly.Security;
using Microsoft.Extensions.Logging;

namespace DiscoJelly.Tests;

/// <summary>
/// ILogger capturing formatted messages for assertions (including the
/// "no secret ever logged" checks required by issue #17).
/// </summary>
internal sealed class CapturingLogger<T> : ILogger<T>
{
    public ConcurrentQueue<(LogLevel Level, string Message)> Entries { get; } = new();

    public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

    public bool IsEnabled(LogLevel logLevel) => true;

    public void Log<TState>(
        LogLevel logLevel,
        EventId eventId,
        TState state,
        Exception? exception,
        Func<TState, Exception?, string> formatter)
        => Entries.Enqueue((logLevel, formatter(state, exception)));

    public bool Contains(string fragment) =>
        Entries.Any(e => e.Message.Contains(fragment, StringComparison.Ordinal));
}

/// <summary>
/// IPluginConfigProvider the tests can mutate and trigger manually.
/// </summary>
internal sealed class FakeConfigProvider : IPluginConfigProvider
{
    public PluginConfiguration Config { get; set; } = new();

    public PluginConfiguration Current => Config;

    public event EventHandler<PluginConfiguration>? Changed;

    public void RaiseChanged() => Changed?.Invoke(this, Config);
}

/// <summary>
/// IDiscoInteraction recording every response.
/// </summary>
internal sealed class FakeInteraction : IDiscoInteraction
{
    public string CommandName { get; init; } = string.Empty;

    public ulong? GuildId { get; init; }

    public SocketInteraction? Raw => null;

    /// <summary>Test-settable invoker id (hides the interface default).</summary>
    public ulong? DiscordUserId { get; init; }

    public IReadOnlyDictionary<string, object?> Options { get; init; } =
        new Dictionary<string, object?>();

    public List<(string Content, bool Ephemeral)> Responses { get; } = new();

    // Realistic ack state: both a defer and a response mark the
    // interaction as answered (Discord's HasResponded semantics), while
    // ResponseSent stays false after a defer alone so the registry's
    // no-output safety net can fire.
    public bool HasResponded { get; private set; }

    public int DeferCalls { get; private set; }

    public bool DeferEphemeral { get; private set; }

    public bool ResponseSent => Responses.Count > 0 || LastEmbed is not null;

    public Task DeferAsync(bool ephemeral)
    {
        if (HasResponded)
        {
            return Task.CompletedTask;
        }

        DeferCalls++;
        DeferEphemeral = ephemeral;
        HasResponded = true;
        return Task.CompletedTask;
    }

    public Task RespondAsync(string content, bool ephemeral)
    {
        Responses.Add((content, ephemeral));
        HasResponded = true;
        return Task.CompletedTask;
    }

    public Discord.Embed? LastEmbed { get; private set; }

    public Task RespondAsync(string content, Discord.Embed embed, bool ephemeral)
    {
        LastEmbed = embed;
        Responses.Add((content, ephemeral));
        HasResponded = true;
        return Task.CompletedTask;
    }
}

/// <summary>
/// Scriptable IDiscordGateway: controllable login failures, disconnects and
/// publish recording. Login resets the disconnect signal (mirroring a fresh
/// connection cycle in the real gateway).
/// </summary>
internal sealed class FakeGateway : IDiscordGateway
{
    private TaskCompletionSource _dropped = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public int LatencyMs { get; set; } = 42;

    public int GuildCount { get; set; } = 2;

    public bool IsConnected { get; private set; }

    public int LoginCalls { get; private set; }

    public int StartCalls { get; private set; }

    public int StopCalls { get; private set; }

    public string? LastLoginToken { get; private set; }

    /// <summary>Thrown by the next LoginAsync, then cleared (fail once, recover).</summary>
    public Exception? LoginException { get; set; }

    /// <summary>Throw once on the next command publish.</summary>
    public bool FailNextPublish { get; set; }

    public List<(ulong GuildId, string[] Names)> GuildPublishes { get; } = new();

    public List<string[]> GlobalPublishes { get; } = new();

    public List<(string UserId, string Content)> DirectMessages { get; } = new();

    public List<(string ChannelId, string Content)> ChannelMessages { get; } = new();

    /// <summary>Throw once on the next send (announcement-failure tests).</summary>
    public bool FailNextSend { get; set; }

    public Task SendDirectMessageAsync(string discordUserId, string content, CancellationToken ct)
    {
        if (FailNextSend)
        {
            FailNextSend = false;
            throw new InvalidOperationException("simulated gateway failure");
        }

        DirectMessages.Add((discordUserId, content));
        return Task.CompletedTask;
    }

    public Task SendChannelMessageAsync(string channelId, string content, CancellationToken ct)
    {
        if (FailNextSend)
        {
            FailNextSend = false;
            throw new InvalidOperationException("simulated gateway failure");
        }

        ChannelMessages.Add((channelId, content));
        return Task.CompletedTask;
    }

    public List<(string UserId, string Content, string[] ButtonIds)> ButtonDms { get; } = new();

    public List<(string ChannelId, string Content, string[] ButtonIds)> ButtonChannels { get; } = new();

    /// <summary>When set, button DMs return this id (null = closed DM).</summary>
    public string? NextButtonDmId { get; set; } = "dm-msg-1";

    /// <summary>Role ids returned by GetMemberRolesAsync / GetUserIdsWithRoleAsync.</summary>
    public List<string> RoleMembers { get; } = new();

    public List<string> MemberRoles { get; } = new();

    public Task<string?> SendDirectMessageWithButtonsAsync(
        string discordUserId, string content,
        IReadOnlyList<ComponentButton> buttons, CancellationToken ct)
    {
        ButtonDms.Add((discordUserId, content, buttons.Select(b => b.CustomId).ToArray()));
        return Task.FromResult(NextButtonDmId);
    }

    public Task<string?> SendChannelMessageWithButtonsAsync(
        string channelId, string content,
        IReadOnlyList<ComponentButton> buttons, CancellationToken ct)
    {
        ButtonChannels.Add((channelId, content, buttons.Select(b => b.CustomId).ToArray()));
        return Task.FromResult<string?>("chan-msg-1");
    }

    public Task<IReadOnlyList<string>> GetUserIdsWithRoleAsync(
        string guildId, string roleId, CancellationToken ct)
        => Task.FromResult<IReadOnlyList<string>>(RoleMembers.ToList());

    public Task<IReadOnlyList<string>> GetMemberRolesAsync(
        string guildId, string userId, CancellationToken ct)
        => Task.FromResult<IReadOnlyList<string>>(MemberRoles.ToList());

    public event Action<IDiscoInteraction>? InteractionReceived;

    public Task LoginAsync(string token, CancellationToken ct)
    {
        LoginCalls++;
        LastLoginToken = token;
        if (LoginException is { } ex)
        {
            LoginException = null;
            throw ex;
        }

        _dropped = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        return Task.CompletedTask;
    }

    public Task StartAsync(CancellationToken ct)
    {
        StartCalls++;
        IsConnected = true;
        return Task.CompletedTask;
    }

    public Task StopAsync(CancellationToken ct)
    {
        StopCalls++;
        IsConnected = false;
        return Task.CompletedTask;
    }

    public Task WaitForDisconnectAsync(CancellationToken ct) =>
        _dropped.Task.WaitAsync(ct);

    public Task OverwriteGlobalCommandsAsync(IReadOnlyList<CommandDefinition> commands, CancellationToken ct)
    {
        if (FailNextPublish)
        {
            FailNextPublish = false;
            throw new InvalidOperationException("simulated Discord API failure");
        }

        GlobalPublishes.Add(commands.Select(c => c.Name).ToArray());
        return Task.CompletedTask;
    }

    public (string? Details, string? State, bool Listening)? LastPresence { get; private set; }

    public Task SetPresenceAsync(string? details, string? state, bool listening, CancellationToken ct)
    {
        LastPresence = (details, state, listening);
        return Task.CompletedTask;
    }

    public Task OverwriteGuildCommandsAsync(
        ulong guildId,
        IReadOnlyList<CommandDefinition> commands,
        CancellationToken ct)
    {
        if (FailNextPublish)
        {
            FailNextPublish = false;
            throw new InvalidOperationException("simulated Discord API failure");
        }

        GuildPublishes.Add((guildId, commands.Select(c => c.Name).ToArray()));
        return Task.CompletedTask;
    }

    public void DropConnection()
    {
        IsConnected = false;
        _dropped.TrySetResult();
    }

    public void RaiseInteraction(IDiscoInteraction interaction) =>
        InteractionReceived?.Invoke(interaction);
}
