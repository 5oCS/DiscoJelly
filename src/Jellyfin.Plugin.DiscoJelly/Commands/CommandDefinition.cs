namespace Jellyfin.Plugin.DiscoJelly.Commands;

/// <summary>
/// A registered slash command: identity, Discord-visible description, and
/// the handler invoked on dispatch.
/// </summary>
/// <param name="Name">Command name; lowercase, max 32 chars, no spaces.</param>
/// <param name="Description">Discord-visible description; max 100 chars.</param>
/// <param name="Handler">Invocation handler.</param>
/// <param name="Parameters">Slash options published to Discord (M4.5);
/// null/empty = plain command like M1's.</param>
/// <param name="Publish">False for component (button) routes: dispatched
/// in-process by custom id but never published as a slash command
/// (M5.6/#52).</param>
public sealed record CommandDefinition(
    string Name,
    string Description,
    Func<IDiscoInteraction, Task> Handler,
    IReadOnlyList<CommandParameter>? Parameters = null,
    bool Publish = true)
{
    /// <summary>Convenience for single-option commands.</summary>
    public static CommandDefinition With(
        string name,
        string description,
        CommandParameter parameter,
        Func<IDiscoInteraction, Task> handler)
        => new(name, description, handler, new[] { parameter });
}
