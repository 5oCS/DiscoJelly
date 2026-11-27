using System.ComponentModel.DataAnnotations;
using System.Text.Json.Serialization;
using MediaBrowser.Model.Plugins;

namespace Jellyfin.Plugin.DiscoJelly.Configuration;

/// <summary>
/// DiscoJelly plugin configuration. Feature switches ship disabled until
/// their milestone lands (M0.4). The bot token is NOT stored here — it lives
/// in the encrypted <see cref="Security.ISecretStore"/>.
/// </summary>
public class PluginConfiguration : BasePluginConfiguration, IValidatableObject
{
    /// <summary>
    /// Increment when the shape of this configuration changes so future
    /// migrations can detect legacy files.
    /// </summary>
    public int ConfigVersion { get; set; } = 1;

    /// <summary>
    /// Discord application (client) ID. Not a secret.
    /// </summary>
    public string ApplicationId { get; set; } = string.Empty;

    /// <summary>
    /// Indicator (never the value) that a bot token is present in the
    /// SecretStore. Owned by the SecretStore API — the config page never
    /// writes it directly.
    /// </summary>
    public bool BotTokenConfigured { get; set; }

    /// <summary>
    /// Discord guild IDs where the bot accepts commands (M1.4).
    /// Serialized as strings so browser round-trips cannot corrupt
    /// snowflakes beyond 2^53 (see GuildIdListJsonConverter).
    /// </summary>
    [JsonConverter(typeof(GuildIdListJsonConverter))]
    public List<ulong> GuildAllowlist { get; set; } = new();

    /// <summary>
    /// Where slash commands are registered (M1.2).
    /// </summary>
    public CommandScope CommandScope { get; set; } = CommandScope.GuildOnly;

    /// <summary>Enable Discord single sign-on (M2).</summary>
    public bool SsoEnabled { get; set; }

    /// <summary>Enable Discord Rich Presence (M3).</summary>
    public bool PresenceEnabled { get; set; }

    /// <summary>Enable music bot commands (M4).</summary>
    public bool MusicEnabled { get; set; }

    /// <summary>Enable leaderboards and achievements (M5).</summary>
    public bool GamificationEnabled { get; set; }

    /// <summary>Enable account linking and onboarding (M6).</summary>
    public bool AccountsEnabled { get; set; }

    /// <summary>
    /// Validation rules (M1.2): guild IDs must be positive snowflakes and
    /// unique. Jellyfin's configuration pipeline does not invoke this
    /// automatically — the API layer and tests call it.
    /// </summary>
    /// <param name="validationContext">Validation context.</param>
    /// <returns>Validation results; empty when valid.</returns>
    public IEnumerable<ValidationResult> Validate(ValidationContext validationContext)
    {
        _ = validationContext;

        var seen = new HashSet<ulong>();
        for (var i = 0; i < GuildAllowlist.Count; i++)
        {
            var id = GuildAllowlist[i];
            if (id == 0)
            {
                yield return new ValidationResult(
                    $"GuildAllowlist[{i}] must be a valid Discord guild ID (non-zero snowflake).",
                    new[] { nameof(GuildAllowlist) });
            }
            else if (!seen.Add(id))
            {
                yield return new ValidationResult(
                    $"GuildAllowlist contains duplicate entry {id}.",
                    new[] { nameof(GuildAllowlist) });
            }
        }

        if (!string.IsNullOrWhiteSpace(ApplicationId) &&
            !ApplicationId.All(char.IsDigit))
        {
            yield return new ValidationResult(
                "ApplicationId must contain only digits (Discord application IDs are numeric).",
                new[] { nameof(ApplicationId) });
        }
    }
}
