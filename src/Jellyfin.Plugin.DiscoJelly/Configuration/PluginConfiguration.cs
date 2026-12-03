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
    /// When true, every member who passes the (optional) guild gate gets
    /// access to ALL Jellyfin libraries — <c>EnableAllFolders</c> is set
    /// during role sync and role&rarr;library matching is bypassed for
    /// library grants (issue #101). Role-based admin is unaffected.
    /// </summary>
    public bool GrantAllLibraries { get; set; }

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

    /// <summary>Enable Discord Rich Presence (M3, issue #38).</summary>
    public bool PresenceEnabled { get; set; }

    /// <summary>
    /// Public base URL of this Jellyfin server used to build artwork links
    /// (poster images) for presence activities. Must be an absolute
    /// http(s) URL and must NOT be loopback — Discord cannot reach
    /// localhost (M3.5/#35). Empty = no artwork, fallback image only.
    /// </summary>
    public string PresencePublicUrl { get; set; } = string.Empty;

    /// <summary>
    /// Registered OAuth redirect URI for the presence link flow (M3.7/#37).
    /// Must be added to the Discord application's redirect list alongside the
    /// SSO redirect, e.g. https://server/DiscoJelly/api/presence/callback.
    /// </summary>
    public string PresenceRedirectUri { get; set; } = string.Empty;

    /// <summary>
    /// Absolute http(s) URL of a fallback artwork image used when no
    /// poster is available (M3.5/#35). Empty = activities ship without
    /// assets rather than a placeholder.
    /// </summary>
    public string PresenceFallbackImage { get; set; } = string.Empty;

    /// <summary>
    /// Content kinds allowed to publish presence (M3.4/#34). Stored as
    /// names ("Movie", "Episode", "Song") so the config page can round-trip
    /// them; anything not listed is filtered, and unknown kinds are always
    /// denied (deny-by-default). Empty by default: XmlSerializer appends
    /// XML elements onto a non-empty list default at load time (observed
    /// duplication on restart), and deny-by-default means nothing publishes
    /// until an operator enables a kind here.
    /// </summary>
    public List<string> PresenceKinds { get; set; } = new();

    /// <summary>
    /// When true, a paused playback clears presence instead of publishing a
    /// "(paused)" activity (M3.4/#34).
    /// </summary>
    public bool HideWhilePaused { get; set; }

    /// <summary>
    /// Seconds to keep the activity visible after playback stops before
    /// clearing it (M3.6/#36). Clamped to 0–3600 at use sites; 0 = clear
    /// immediately.
    /// </summary>
    public int PresenceClearDelaySeconds { get; set; } = 30;

    /// <summary>
    /// Item tags that mark content private — such items never publish
    /// presence (M3.4/#34). Example: "hidden".
    /// </summary>
    public List<string> PresencePrivateTags { get; set; } = new();

    /// <summary>
    /// Jellyfin users who opted out of presence — no activity is ever
    /// published for them (M3.4/#34).
    /// </summary>
    public List<Guid> PresenceOptOutUserIds { get; set; } = new();

    /// <summary>Enable music bot commands (M4).</summary>
    public bool MusicEnabled { get; set; }

    /// <summary>
    /// Seconds without playback before the bot auto-leaves an empty/idle
    /// voice channel (M4.2/#40).
    /// </summary>
    public int VoiceIdleSeconds { get; set; } = 300;

    /// <summary>
    /// Start playback when tracks arrive while the bot is idle and a voice
    /// channel was supplied (JMusic behavior; M4.5/#43).
    /// </summary>
    public bool MusicAutoPlay { get; set; } = true;

    /// <summary>
    /// Attribute bot playback to the requesting linked user (M4.7/#45).
    /// Off = requester correlation id is dropped and scrobbling skips.
    /// </summary>
    public bool MusicAttributeToUser { get; set; } = true;

    /// <summary>
    /// Report bot playback to Jellyfin (resume points / play state,
    /// M4.7/#45).
    /// </summary>
    public bool MusicScrobbleEnabled { get; set; } = true;

    /// <summary>
    /// Behavior for unlinked requesters: "skip" (default, documented) or
    /// "service" (attribute to <see cref="MusicScrobbleServiceUser"/>).
    /// </summary>
    public string MusicScrobbleUnlinked { get; set; } = "skip";

    /// <summary>Jellyfin username used when MusicScrobbleUnlinked = "service".</summary>
    public string MusicScrobbleServiceUser { get; set; } = string.Empty;

    /// <summary>
    /// Guild the Jellyfin-web bridge enqueues into (M4.7/#45). 0 = first
    /// allowlisted guild.
    /// </summary>
    public ulong MusicBridgeGuildId { get; set; }

    /// <summary>
    /// Explicit ffmpeg binary path (M4.3/#41). Empty = auto-detect:
    /// Jellyfin's bundled /usr/lib/jellyfin-ffmpeg/ffmpeg, distro locations,
    /// then PATH.
    /// </summary>
    public string FfmpegOverridePath { get; set; } = string.Empty;

    /// <summary>
    /// Role name allowed to control music beyond the allowlist gate
    /// (empty = any allowlisted member may control; M4.5/#43).
    /// </summary>
    public string MusicDjRole { get; set; } = string.Empty;

    /// <summary>
    /// Default playback volume percent (0-100) for new connections (M4.6/#44).
    /// </summary>
    public int MusicDefaultVolume { get; set; } = 100;

    /// <summary>Enable leaderboards and achievements (M5).</summary>
    public bool GamificationEnabled { get; set; }

    /// <summary>How achievement unlocks are announced (M5, issue #50):
    /// dm (default) | channel | log | disabled.</summary>
    public string AnnouncementMode { get; set; } = "dm";

    /// <summary>Discord channel snowflake for AnnouncementMode=channel
    /// (string: snowflakes exceed 2^53).</summary>
    public string AnnouncementChannelId { get; set; } = string.Empty;

    /// <summary>Default metric for /leaderboard when the option is omitted
    /// (M5.7/#53): watch|movies|episodes|series.</summary>
    public string DefaultLeaderboardMetric { get; set; } = "watch";

    /// <summary>When true, /leaderboard responses are ephemeral instead
    /// of public (M5.6/#52; personal commands are always ephemeral).</summary>
    public bool LeaderboardEphemeral { get; set; }

    /// <summary>Custom achievement definitions as a JSON array
    /// <c>[{"id":..,"name":..,"description":..,"metric":..,"threshold":..}]</c>
    /// merged over the shipped seeds by id (M5, issue #50).</summary>
    public string CustomAchievementsJson { get; set; } = string.Empty;

    /// <summary>Months of playback_sessions rows to keep; stats are lifetime and never pruned (M5, #49).</summary>
    public int GamificationRetentionMonths { get; set; } = 12;

    /// <summary>Audit log retention in days (M6, issue #59). Rows older
    /// than this are purged at plugin start. Default 365; bounded 1–3650.</summary>
    public int AuditRetentionDays { get; set; } = 365;

    /// <summary>Channel that receives a gateway-outage alert once per
    /// incident (M6, issue #57). Optional; empty disables alerting.</summary>
    public string HealthAlertChannelId { get; set; } = string.Empty;

    /// <summary>Seconds the gateway must stay down before the outage
    /// alert fires (M6, issue #57). Default 120; bounded 30–3600.</summary>
    public int HealthOutageSeconds { get; set; } = 120;

    /// <summary>Lifetime of a link code in minutes (M6, issue #54).
    /// Default 10; bounded 1–120.</summary>
    public int LinkCodeTtlMinutes { get; set; } = 10;

    /// <summary>Lifetime of a set-password ticket in minutes (M6,
    /// issue #55). Default 30; bounded 5–1440.</summary>
    public int PasswordTicketTtlMinutes { get; set; } = 30;

    /// <summary>Whether /password tickets revoke the user's
    /// other sessions when applied (M6, issue #55). Default true.</summary>
    public bool PasswordRevokeSessionsDefault { get; set; } = true;

    /// <summary>Per-operation rate-limit overrides (M6, issue #58);
    /// empty = built-in defaults.</summary>
    public List<RateLimitOverride> RateLimits { get; set; } = new();

    /// <summary>Max in-flight Discord REST sends across the bot (M6,
    /// issue #58). Default 4; bounded 1–50.</summary>
    public int DiscordApiMaxConcurrency { get; set; } = 4;

    /// <summary>Discord role ids allowed to approve/reject onboarding
    /// requests (M6, issue #56). Empty = nobody (fail closed).</summary>
    public List<string> OnboardingOwnerRoleIds { get; set; } = new();

    /// <summary>Channel that receives the review embed when DMs to the
    /// owner roles fail (M6, issue #56). Optional.</summary>
    public string OnboardingReviewChannelId { get; set; } = string.Empty;

    /// <summary>Hours before a pending onboarding request auto-expires
    /// (M6, issue #56). Default 48; bounded 1–720.</summary>
    public int RequestExpiryHours { get; set; } = 48;

    /// <summary>Hours a rejected requester must wait before re-requesting
    /// (M6, issue #56). Default 24; 0 disables the cooldown; bounded 0–720.</summary>
    public int OnboardingCooldownHours { get; set; } = 24;

    /// <summary>Optional external base URL of this Jellyfin server (e.g.
    /// https://jellyfin.example), used to build absolute links that Discord
    /// commands hand out (M6.2 set-password links). When empty, commands
    /// emit relative paths the user prefixes themselves.</summary>
    public string? PublicBaseUrl { get; set; }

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

        // --- Audit (M6.6/#59) ---
        if (AuditRetentionDays < 1 || AuditRetentionDays > 3650)
        {
            yield return new ValidationResult(
                "AuditRetentionDays must be between 1 and 3650.",
                new[] { nameof(AuditRetentionDays) });
        }

        // --- Linking / password tickets (M6.1-6.2) ---
        if (LinkCodeTtlMinutes is < 1 or > 120)
        {
            yield return new ValidationResult(
                "LinkCodeTtlMinutes must be between 1 and 120.",
                new[] { nameof(LinkCodeTtlMinutes) });
        }

        if (PasswordTicketTtlMinutes is < 5 or > 1440)
        {
            yield return new ValidationResult(
                "PasswordTicketTtlMinutes must be between 5 and 1440.",
                new[] { nameof(PasswordTicketTtlMinutes) });
        }

        // --- Rate limits (M6.5/#58) ---
        var knownOperations = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "onboarding_request", "link_claim", "password_issue",
            "personal_command", "discord_api"
        };
        var seenOperations = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        for (var i = 0; i < RateLimits.Count; i++)
        {
            var entry = RateLimits[i];
            if (!knownOperations.Contains(entry.Operation))
            {
                yield return new ValidationResult(
                    $"RateLimits[{i}].Operation '{entry.Operation}' is not a known operation.",
                    new[] { nameof(RateLimits) });
            }

            if (!seenOperations.Add(entry.Operation))
            {
                yield return new ValidationResult(
                    $"RateLimits contains duplicate operation '{entry.Operation}'.",
                    new[] { nameof(RateLimits) });
            }

            if (entry.Limit is < 1 or > 1000)
            {
                yield return new ValidationResult(
                    $"RateLimits[{i}].Limit must be between 1 and 1000.",
                    new[] { nameof(RateLimits) });
            }

            if (entry.WindowSeconds is < 1 or > 86400)
            {
                yield return new ValidationResult(
                    $"RateLimits[{i}].WindowSeconds must be between 1 and 86400.",
                    new[] { nameof(RateLimits) });
            }
        }

        if (DiscordApiMaxConcurrency is < 1 or > 50)
        {
            yield return new ValidationResult(
                "DiscordApiMaxConcurrency must be between 1 and 50.",
                new[] { nameof(DiscordApiMaxConcurrency) });
        }

        // --- Health (M6.4/#57) ---
        if (!string.IsNullOrEmpty(HealthAlertChannelId) &&
            !HealthAlertChannelId.All(char.IsAsciiDigit))
        {
            yield return new ValidationResult(
                "HealthAlertChannelId must be a Discord snowflake (digits only).",
                new[] { nameof(HealthAlertChannelId) });
        }

        if (HealthOutageSeconds is < 30 or > 3600)
        {
            yield return new ValidationResult(
                "HealthOutageSeconds must be between 30 and 3600.",
                new[] { nameof(HealthOutageSeconds) });
        }

        // --- Onboarding (M6.3/#56) ---
        for (var i = 0; i < OnboardingOwnerRoleIds.Count; i++)
        {
            var roleId = OnboardingOwnerRoleIds[i];
            if (roleId.Length == 0 || !roleId.All(char.IsAsciiDigit))
            {
                yield return new ValidationResult(
                    $"OnboardingOwnerRoleIds[{i}] must be a non-zero Discord snowflake (digits only).",
                    new[] { nameof(OnboardingOwnerRoleIds) });
            }
        }

        if (!string.IsNullOrEmpty(OnboardingReviewChannelId) &&
            !OnboardingReviewChannelId.All(char.IsAsciiDigit))
        {
            yield return new ValidationResult(
                "OnboardingReviewChannelId must be a Discord snowflake (digits only).",
                new[] { nameof(OnboardingReviewChannelId) });
        }

        if (RequestExpiryHours is < 1 or > 720)
        {
            yield return new ValidationResult(
                "RequestExpiryHours must be between 1 and 720.",
                new[] { nameof(RequestExpiryHours) });
        }

        if (OnboardingCooldownHours is < 0 or > 720)
        {
            yield return new ValidationResult(
                "OnboardingCooldownHours must be between 0 and 720.",
                new[] { nameof(OnboardingCooldownHours) });
        }

        // --- External links (M6.2/#55) ---
        if (!string.IsNullOrWhiteSpace(PublicBaseUrl) &&
            !PublicBaseUrl.StartsWith("http://", StringComparison.OrdinalIgnoreCase) &&
            !PublicBaseUrl.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
        {
            yield return new ValidationResult(
                "PublicBaseUrl must start with http:// or https://.",
                new[] { nameof(PublicBaseUrl) });
        }

        // --- Presence (M3.8/#38) ---
        if (!string.IsNullOrWhiteSpace(PresenceRedirectUri) &&
            (!Uri.TryCreate(PresenceRedirectUri, UriKind.Absolute, out var pr) ||
             (pr.Scheme != Uri.UriSchemeHttps && pr.Scheme != Uri.UriSchemeHttp) ||
             pr.IsLoopback))
        {
            yield return new ValidationResult(
                "PresenceRedirectUri must be an absolute non-loopback http(s) URL (registered in the Discord application).",
                new[] { nameof(PresenceRedirectUri) });
        }

        if (!string.IsNullOrWhiteSpace(PresencePublicUrl))
        {
            if (!Uri.TryCreate(PresencePublicUrl, UriKind.Absolute, out var pub) ||
                (pub.Scheme != Uri.UriSchemeHttp && pub.Scheme != Uri.UriSchemeHttps))
            {
                yield return new ValidationResult(
                    "PresencePublicUrl must be an absolute http(s) URL.",
                    new[] { nameof(PresencePublicUrl) });
            }
            else if (pub.IsLoopback || IsLoopbackHost(pub.Host))
            {
                yield return new ValidationResult(
                    "PresencePublicUrl must not be a loopback/localhost address — Discord cannot fetch artwork from it.",
                    new[] { nameof(PresencePublicUrl) });
            }
        }

        if (!string.IsNullOrWhiteSpace(PresenceFallbackImage) &&
            (!Uri.TryCreate(PresenceFallbackImage, UriKind.Absolute, out var fb) ||
             (fb.Scheme != Uri.UriSchemeHttp && fb.Scheme != Uri.UriSchemeHttps)))
        {
            yield return new ValidationResult(
                "PresenceFallbackImage must be an absolute http(s) URL.",
                new[] { nameof(PresenceFallbackImage) });
        }

        var allowedKinds = new HashSet<string>(StringComparer.Ordinal)
        {
            "Movie", "Episode", "Song",
        };
        for (var i = 0; i < PresenceKinds.Count; i++)
        {
            if (!allowedKinds.Contains(PresenceKinds[i]))
            {
                yield return new ValidationResult(
                    $"PresenceKinds[{i}] must be one of Movie, Episode, Song.",
                    new[] { nameof(PresenceKinds) });
            }
        }

        if (PresenceClearDelaySeconds < 0 || PresenceClearDelaySeconds > 3600)
        {
            yield return new ValidationResult(
                "PresenceClearDelaySeconds must be between 0 and 3600.",
                new[] { nameof(PresenceClearDelaySeconds) });
        }
    }

    /// <summary>Loopback host check that also covers IPv6 bracket form.</summary>
    /// <param name="host">Host part of the URL.</param>
    /// <returns>True when the host addresses the local machine.</returns>
    private static bool IsLoopbackHost(string host)
    {
        return host.Equals("localhost", StringComparison.OrdinalIgnoreCase) ||
               host.Equals("127.0.0.1", StringComparison.OrdinalIgnoreCase) ||
               host.Equals("[::1]", StringComparison.OrdinalIgnoreCase) ||
               host.Equals("::1", StringComparison.OrdinalIgnoreCase);
    }
}
