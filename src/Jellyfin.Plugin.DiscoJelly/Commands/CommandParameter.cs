namespace Jellyfin.Plugin.DiscoJelly.Commands;

/// <summary>Discord slash-command parameter type (M4.5/#43).</summary>
public enum CommandParameterType
{
    /// <summary>String option.</summary>
    String,

    /// <summary>Integer option.</summary>
    Integer,

    /// <summary>Boolean option.</summary>
    Boolean
}

/// <summary>A slash-command option: published to Discord so the client
/// prompts for it, and read back from <c>IDiscoInteraction.Options</c>.
/// </summary>
/// <param name="Name">Option name (lowercase, no spaces).</param>
/// <param name="Description">Discord-visible description.</param>
/// <param name="Type">Value type.</param>
/// <param name="Required">Whether Discord enforces presence.</param>
public sealed record CommandParameter(
    string Name,
    string Description,
    CommandParameterType Type,
    bool Required = false);
