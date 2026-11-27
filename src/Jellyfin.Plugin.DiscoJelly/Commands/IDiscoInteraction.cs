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
    /// <summary>Invoked command name (e.g. <c>discojelly-ping</c>).</summary>
    string CommandName { get; }

    /// <summary>Guild the interaction came from; null for DMs.</summary>
    ulong? GuildId { get; }

    /// <summary>
    /// Underlying Discord.NET interaction for modules that need options,
    /// attachments, or component payloads. Null only in unit tests.
    /// </summary>
    SocketInteraction? Raw { get; }

    /// <summary>
    /// Responds to the interaction (first response only).
    /// </summary>
    /// <param name="content">Message body.</param>
    /// <param name="ephemeral">Whether only the invoker sees it.</param>
    /// <returns>Task.</returns>
    Task RespondAsync(string content, bool ephemeral);
}
