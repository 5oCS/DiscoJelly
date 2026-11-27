namespace Jellyfin.Plugin.DiscoJelly.Commands;

/// <summary>
/// A registered slash command: identity, Discord-visible description, and
/// the handler invoked on dispatch.
/// </summary>
/// <param name="Name">Command name; lowercase, max 32 chars, no spaces.</param>
/// <param name="Description">Discord-visible description; max 100 chars.</param>
/// <param name="Handler">Invocation handler.</param>
public sealed record CommandDefinition(
    string Name,
    string Description,
    Func<IDiscoInteraction, Task> Handler);
