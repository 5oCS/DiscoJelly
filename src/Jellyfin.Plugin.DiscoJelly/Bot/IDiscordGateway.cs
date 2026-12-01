using Jellyfin.Plugin.DiscoJelly.Commands;

namespace Jellyfin.Plugin.DiscoJelly.Bot;

/// <summary>
/// Boundary around Discord.NET's <c>DiscordSocketClient</c>. The bot service
/// depends only on this interface so unit tests can simulate connects,
/// disconnects, and command publishing without a network or a real token
/// (M1.3/M1.4 exit criteria are exercised against a fake gateway).
/// </summary>
public interface IDiscordGateway
{
    /// <summary>Latest gateway latency in milliseconds.</summary>
    int LatencyMs { get; }

    /// <summary>Number of guilds the bot has joined.</summary>
    int GuildCount { get; }

    /// <summary>Whether the underlying socket is currently connected.</summary>
    bool IsConnected { get; }

    /// <summary>
    /// Raised for every incoming slash-command interaction.
    /// </summary>
    event Action<IDiscoInteraction>? InteractionReceived;

    /// <summary>
    /// Authenticates the gateway session with a bot token.
    /// </summary>
    /// <param name="token">Bot token (already fetched from the secret store).</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>Task.</returns>
    Task LoginAsync(string token, CancellationToken ct);

    /// <summary>
    /// Starts the gateway websocket.
    /// </summary>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>Task.</returns>
    Task StartAsync(CancellationToken ct);

    /// <summary>
    /// Stops the gateway and clears the authenticated session. Idempotent.
    /// </summary>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>Task.</returns>
    Task StopAsync(CancellationToken ct);

    /// <summary>
    /// Completes when the current connection drops. Each connection cycle
    /// (from <see cref="LoginAsync"/>) gets a fresh signal.
    /// </summary>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>Task that completes on disconnect.</returns>
    Task WaitForDisconnectAsync(CancellationToken ct);

    /// <summary>
    /// Sets (or clears, when <paramref name="details"/> is null) the bot's
    /// Rich Presence — the degraded "bot-embed" fallback sink (M3.6/#36).
    /// </summary>
    /// <param name="details">First activity line, or null to clear.</param>
    /// <param name="state">Second activity line, or null.</param>
    /// <param name="listening">True for Listening, false for Watching.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>Task.</returns>
    Task SetPresenceAsync(string? details, string? state, bool listening, CancellationToken ct);

    /// <summary>
    /// Replaces the globally registered slash commands.
    /// </summary>
    /// <param name="commands">Command definitions to publish.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>Task.</returns>
    Task OverwriteGlobalCommandsAsync(IReadOnlyList<CommandDefinition> commands, CancellationToken ct);

    /// <summary>
    /// Replaces the slash commands registered in a single guild.
    /// </summary>
    /// <param name="guildId">Target guild.</param>
    /// <param name="commands">Command definitions to publish.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>Task.</returns>
    Task OverwriteGuildCommandsAsync(ulong guildId, IReadOnlyList<CommandDefinition> commands, CancellationToken ct);

    /// <summary>
    /// Sends a direct message to a Discord user (achievement announcements,
    /// issue #50). Throws when the gateway is not connected or the user
    /// cannot be reached — callers treat failure as non-fatal.
    /// </summary>
    /// <param name="discordUserId">Discord user snowflake as string.</param>
    /// <param name="content">Message content (markdown).</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>Task.</returns>
    Task SendDirectMessageAsync(string discordUserId, string content, CancellationToken ct);

    /// <summary>
    /// Sends a message to a Discord channel (achievement announcements in
    /// channel mode, issue #50). Throws when unreachable — non-fatal for
    /// callers.
    /// </summary>
    /// <param name="channelId">Discord channel snowflake as string.</param>
    /// <param name="content">Message content (markdown).</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>Task.</returns>
    Task SendChannelMessageAsync(string channelId, string content, CancellationToken ct);

    /// <summary>
    /// Sends a DM carrying action buttons (onboarding review, issue #56).
    /// Returns the new message id, or null when the DM could not be
    /// delivered (closed DMs) — callers fall back to a channel.
    /// </summary>
    /// <param name="discordUserId">Discord user snowflake as string.</param>
    /// <param name="content">Message content (markdown).</param>
    /// <param name="buttons">Buttons to attach (one action row).</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>Message id or null.</returns>
    Task<string?> SendDirectMessageWithButtonsAsync(
        string discordUserId,
        string content,
        IReadOnlyList<ComponentButton> buttons,
        CancellationToken ct);

    /// <summary>
    /// Sends a channel message carrying action buttons (onboarding review
    /// fallback, issue #56). Returns the new message id, or null when the
    /// channel is unreachable.
    /// </summary>
    /// <param name="channelId">Discord channel snowflake as string.</param>
    /// <param name="content">Message content (markdown).</param>
    /// <param name="buttons">Buttons to attach (one action row).</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>Message id or null.</returns>
    Task<string?> SendChannelMessageWithButtonsAsync(
        string channelId,
        string content,
        IReadOnlyList<ComponentButton> buttons,
        CancellationToken ct);

    /// <summary>
    /// Lists guild members holding a role (onboarding reviewer fan-out,
    /// issue #56). Empty when the guild is unknown to the bot.
    /// </summary>
    /// <param name="guildId">Guild snowflake as string.</param>
    /// <param name="roleId">Role snowflake as string.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>User id snowflakes.</returns>
    Task<IReadOnlyList<string>> GetUserIdsWithRoleAsync(
        string guildId, string roleId, CancellationToken ct);

    /// <summary>
    /// Resolves a member's role ids (DM button clicks carry no guild
    /// context, issue #56). Empty when guild/member is unknown.
    /// </summary>
    /// <param name="guildId">Guild snowflake as string.</param>
    /// <param name="userId">Member snowflake as string.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>Role id snowflakes.</returns>
    Task<IReadOnlyList<string>> GetMemberRolesAsync(
        string guildId, string userId, CancellationToken ct);
}

/// <summary>A button on a bot-initiated message (M6.3, issue #56).</summary>
/// <param name="CustomId">Interaction custom id routed by the registry.</param>
/// <param name="Label">Visible label.</param>
/// <param name="Danger">True renders the red (danger) style.</param>
public sealed record ComponentButton(string CustomId, string Label, bool Danger);
