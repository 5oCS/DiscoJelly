using MediaBrowser.Model.Plugins;

namespace Jellyfin.Plugin.DiscoJelly.Configuration;

/// <summary>
/// DiscoJelly configuration. Persisted by Jellyfin as XML under the plugin data
/// folder. Never store secrets here — tokens live in the SecretStore (M1.1).
/// </summary>
public class PluginConfiguration : BasePluginConfiguration
{
    /// <summary>
    /// Gets or sets the configuration schema version. Bump when the shape of
    /// this class changes so migrations can run on upgrade.
    /// </summary>
    public int ConfigVersion { get; set; } = 1;

    // ---- M1: bot ----------------------------------------------------------

    /// <summary>
    /// Gets or sets the Discord application (client) ID. Public identifier,
    /// safe in config; the bot token lives in the SecretStore.
    /// </summary>
    public string ApplicationId { get; set; } = string.Empty;

    /// <summary>
    /// Gets or sets a value indicating whether a bot token has been stored in
    /// the SecretStore. Display-only flag for the config UI; the token itself
    /// is never serialized into configuration.
    /// </summary>
    public bool BotTokenConfigured { get; set; }

    /// <summary>
    /// Gets or sets the guild allowlist. Empty means the bot ignores every
    /// guild. UI (M1.5) edits this as strings — Discord snowflakes exceed
    /// JavaScript's Number.MAX_SAFE_INTEGER.
    /// </summary>
    public List<ulong> GuildAllowlist { get; set; } = [];

    // ---- M2: SSO ----------------------------------------------------------

    /// <summary>
    /// Gets or sets a value indicating whether Discord SSO login is enabled.
    /// </summary>
    public bool SsoEnabled { get; set; }

    // ---- M3: presence -----------------------------------------------------

    /// <summary>
    /// Gets or sets a value indicating whether Rich Presence publishing is enabled.
    /// </summary>
    public bool PresenceEnabled { get; set; }

    // ---- M4: music --------------------------------------------------------

    /// <summary>
    /// Gets or sets a value indicating whether the music bot commands are enabled.
    /// </summary>
    public bool MusicEnabled { get; set; }

    // ---- M5: gamification -------------------------------------------------

    /// <summary>
    /// Gets or sets a value indicating whether leaderboards and achievements are enabled.
    /// </summary>
    public bool GamificationEnabled { get; set; }

    // ---- M6: accounts -----------------------------------------------------

    /// <summary>
    /// Gets or sets a value indicating whether account linking and onboarding are enabled.
    /// </summary>
    public bool AccountsEnabled { get; set; }
}
