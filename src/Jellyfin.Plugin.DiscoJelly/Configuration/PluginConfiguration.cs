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
    /// Indicator (never the value) that the OAuth client secret is present
    /// in the SecretStore (M2, issue #30).
    /// </summary>
    public bool SsoClientSecretConfigured { get; set; }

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

    /// <summary>
    /// When true, users linked to Discord may only sign in through SSO —
    /// password logins are rejected by the DiscoJelly authentication
    /// provider (M2, issue #27). Unlinked users are unaffected.
    /// </summary>
    public bool SsoOnlyForLinked { get; set; }

    /// <summary>
    /// What to do for a Discord user with no Jellyfin account (M2, #26).
    /// </summary>
    public SsoUserPolicy SsoUserPolicy { get; set; } = SsoUserPolicy.LinkOnly;

    /// <summary>
    /// Discord guild whose membership gates SSO (empty = no guild gate).
    /// String because snowflakes exceed 2^53 (M2, issue #26).
    /// </summary>
    public string SsoGuildId { get; set; } = string.Empty;

    /// <summary>
    /// Discord role IDs that grant Jellyfin administrator (M2, #28).
    /// Strings for the snowflake precision reason above.
    /// </summary>
    public List<string> RoleAdminIds { get; set; } = new();

    /// <summary>
    /// Discord role → library grants (M2, issue #28).
    /// </summary>
    public List<RoleLibraryMapping> RoleLibraryMap { get; set; } = new();

    /// <summary>
    /// Libraries granted to every SSO user when no role mapping matches
    /// (M2, issue #28). Empty means: no libraries when gating is active.
    /// </summary>
    public List<string> DefaultLibraryIds { get; set; } = new();

    /// <summary>
    /// When true (default), losing a Discord role revokes the grants it
    /// provided on the next sync (M2, issue #28). When false, grants
    /// already applied are kept and only new ones are added.
    /// </summary>
    public bool RevokeOnRoleLoss { get; set; } = true;

    /// <summary>
    /// Minutes between background role reconciliations (M2, #28).
    /// Clamped to 1–1440 at use sites.
    /// </summary>
    public int RoleSyncIntervalMinutes { get; set; } = 15;

    /// <summary>
    /// Indicator (never the value) that the Discord OAuth client secret is
    /// present in the SecretStore — same pattern as
    /// <see cref="BotTokenConfigured"/>.
    /// </summary>
    public bool SsoSecretConfigured { get; set; }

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

        if (!string.IsNullOrWhiteSpace(SsoGuildId) &&
            (SsoGuildId.Any(c => !char.IsDigit(c)) || SsoGuildId == "0"))
        {
            yield return new ValidationResult(
                "SsoGuildId must be a non-zero Discord snowflake (digits only).",
                new[] { nameof(SsoGuildId) });
        }

        var seenRoles = new HashSet<string>();
        for (var i = 0; i < RoleAdminIds.Count; i++)
        {
            var roleId = RoleAdminIds[i];
            if (string.IsNullOrWhiteSpace(roleId) || roleId.Any(c => !char.IsDigit(c)) || roleId == "0")
            {
                yield return new ValidationResult(
                    $"RoleAdminIds[{i}] must be a non-zero Discord snowflake (digits only).",
                    new[] { nameof(RoleAdminIds) });
            }
            else if (!seenRoles.Add(roleId))
            {
                yield return new ValidationResult(
                    $"RoleAdminIds contains duplicate entry {roleId}.",
                    new[] { nameof(RoleAdminIds) });
            }
        }

        for (var i = 0; i < RoleLibraryMap.Count; i++)
        {
            var map = RoleLibraryMap[i];
            if (string.IsNullOrWhiteSpace(map.RoleId) ||
                map.RoleId.Any(c => !char.IsDigit(c)) ||
                map.RoleId == "0")
            {
                yield return new ValidationResult(
                    $"RoleLibraryMap[{i}].RoleId must be a non-zero Discord snowflake (digits only).",
                    new[] { nameof(RoleLibraryMap) });
            }

            if (map.LibraryIds.Count == 0)
            {
                yield return new ValidationResult(
                    $"RoleLibraryMap[{i}] must grant at least one library.",
                    new[] { nameof(RoleLibraryMap) });
            }
        }

        if (RoleSyncIntervalMinutes < 1 || RoleSyncIntervalMinutes > 1440)
        {
            yield return new ValidationResult(
                "RoleSyncIntervalMinutes must be between 1 and 1440.",
                new[] { nameof(RoleSyncIntervalMinutes) });
        }
    }
}
