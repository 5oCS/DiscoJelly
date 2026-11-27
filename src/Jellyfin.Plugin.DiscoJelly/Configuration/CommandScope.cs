namespace Jellyfin.Plugin.DiscoJelly.Configuration;

/// <summary>
/// Where slash commands are registered with Discord (M1.2, issue #18).
/// </summary>
public enum CommandScope
{
    /// <summary>
    /// Register commands only in allowlisted guilds — fast propagation,
    /// no global review-style latency, invisible everywhere else.
    /// </summary>
    GuildOnly = 0,

    /// <summary>
    /// Register commands globally on the Discord application. Propagation
    /// to all guilds can take up to an hour; only used when the operator
    /// explicitly wants DM-visible commands.
    /// </summary>
    Global = 1
}
