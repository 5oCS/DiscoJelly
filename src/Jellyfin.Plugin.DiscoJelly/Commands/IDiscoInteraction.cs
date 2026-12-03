using Discord;

using Discord.WebSocket;

namespace Jellyfin.Plugin.DiscoJelly.Commands;

/// <summary>
/// Minimal view of an incoming slash-command interaction. Abstracting away
/// <c>SocketInteraction</c> lets the registry be unit-tested without
/// Discord.NET internals (constructors are not usable outside the library);
/// modules that need raw options/attachments use <see cref="Raw"/>.
/// </summary>
public interface IDiscoInteraction
{
    /// <summary>Invoked command name (e.g. <c>ping</c>).</summary>
    string CommandName { get; }

    /// <summary>Guild the interaction came from; null for DMs.</summary>
    ulong? GuildId { get; }

    /// <summary>
    /// Underlying Discord.NET interaction for modules that need options,
    /// attachments, or component payloads. Null only in unit tests.
    /// </summary>
    SocketInteraction? Raw { get; }

    /// <summary>
    /// Top-level slash options as sent by the Discord client, keyed by
    /// option name. Empty when the interaction carries no options (or in
    /// unit tests, where <see cref="Raw"/> is null — the fake populates this
    /// directly). Values: string / long / bool per the published parameter
    /// type.
    /// </summary>
    IReadOnlyDictionary<string, object?> Options { get; }

    /// <summary>
    /// Discord user id of the invoker, when the interaction carries one
    /// (null in unit tests that do not set it). Used to resolve the linked
    /// Jellyfin account (M5.6/#52).
    /// </summary>
    ulong? DiscordUserId => Raw?.User?.Id;

    /// <summary>
    /// True once the interaction's initial response has been sent — either
    /// a direct <see cref="RespondAsync"/> or a <see cref="DeferAsync"/>.
    /// Registry code uses this to avoid acknowledging twice.
    /// </summary>
    bool HasResponded => false;

    /// <summary>
    /// True once handler-visible output (a response or followup) has been
    /// sent. After a registry-initiated defer this stays false until the
    /// handler actually replies, letting the registry catch a handler that
    /// finished without producing output instead of leaving Discord's
    /// "thinking..." placeholder up forever.
    /// </summary>
    bool ResponseSent => true;

    /// <summary>
    /// Acknowledges the interaction without producing the final message yet
    /// (Discord's 3-second window). The handler's first
    /// <see cref="RespondAsync"/> then delivers the real output. Callers
    /// must check <see cref="HasResponded"/> first.
    /// </summary>
    /// <param name="ephemeral">Whether the deferred response is only visible to the invoker.</param>
    /// <returns>Task.</returns>
    Task DeferAsync(bool ephemeral) => Task.CompletedTask;

    /// <summary>
    /// Responds to the interaction (first response only).
    /// </summary>
    /// <param name="content">Message body.</param>
    /// <param name="ephemeral">Whether only the invoker sees it.</param>
    /// <returns>Task.</returns>
    Task RespondAsync(string content, bool ephemeral);

    /// <summary>
    /// Responds with an embed alongside the text (M4.6/#44). Default
    /// implementation drops the embed (text-only fallback), so simple
    /// surfaces keep working; <see cref="DiscoInteraction"/> renders the
    /// real embed.
    /// </summary>
    /// <param name="content">Message body.</param>
    /// <param name="embed">Embed payload.</param>
    /// <param name="ephemeral">Whether only the invoker sees it.</param>
    /// <returns>Task.</returns>
    Task RespondAsync(string content, Discord.Embed embed, bool ephemeral)
        => RespondAsync(content, ephemeral);

    /// <summary>
    /// Responds with an embed plus component rows (buttons — M5.6/#52).
    /// Default implementation drops the components (text-only fallback), so
    /// simple surfaces keep working; <see cref="DiscoInteraction"/> renders
    /// the real components.
    /// </summary>
    /// <param name="content">Message body.</param>
    /// <param name="embed">Embed payload.</param>
    /// <param name="rows">Action rows (buttons) to attach.</param>
    /// <param name="ephemeral">Whether only the invoker sees it.</param>
    /// <returns>Task.</returns>
    Task RespondAsync(
        string content,
        Discord.Embed embed,
        IReadOnlyList<Discord.ActionRowBuilder>? rows,
        bool ephemeral)
        => RespondAsync(content, embed, ephemeral);
}
