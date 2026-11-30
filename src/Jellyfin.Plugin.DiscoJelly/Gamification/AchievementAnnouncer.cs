using Jellyfin.Plugin.DiscoJelly.Bot;
using Jellyfin.Plugin.DiscoJelly.Configuration;
using Jellyfin.Plugin.DiscoJelly.Sso;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.DiscoJelly.Gamification;

/// <summary>
/// How an unlock is announced (issue #50): DM (default), a configured
/// channel, the server log (headless/testing), or not at all.
/// </summary>
public enum AnnouncementMode
{
    /// <summary>DM the user's linked Discord account (default).</summary>
    Dm,

    /// <summary>Post to <c>AnnouncementChannelId</c>.</summary>
    Channel,

    /// <summary>Write the announcement to the Jellyfin log.</summary>
    Log,

    /// <summary>Unlock silently.</summary>
    Disabled,
}

/// <summary>
/// Announces achievement unlocks. Every path is non-fatal: an announcement
/// failure must never roll back an unlock (the unlock row is already
/// committed before this runs — issue #50).
/// </summary>
public sealed class AchievementAnnouncer
{
    private readonly IPluginConfigProvider _config;
    private readonly IDiscordGateway _gateway;
    private readonly ILinkStore _links;
    private readonly ILogger<AchievementAnnouncer> _log;

    /// <summary>Initializes a new instance of the <see cref="AchievementAnnouncer"/> class.</summary>
    /// <param name="config">Plugin config provider.</param>
    /// <param name="gateway">Discord gateway (DM/channel sends).</param>
    /// <param name="links">Jellyfin ↔ Discord link store (DM targets).</param>
    /// <param name="log">Logger.</param>
    public AchievementAnnouncer(
        IPluginConfigProvider config,
        IDiscordGateway gateway,
        ILinkStore links,
        ILogger<AchievementAnnouncer> log)
    {
        _config = config;
        _gateway = gateway;
        _links = links;
        _log = log;
    }

    /// <summary>Current mode from config (unknown strings fall back to Dm).</summary>
    public AnnouncementMode Mode
    {
        get
        {
            var raw = _config.Current.AnnouncementMode;
            return Enum.TryParse<AnnouncementMode>(raw, ignoreCase: true, out var mode)
                ? mode
                : AnnouncementMode.Dm;
        }
    }

    /// <summary>
    /// Announces one unlock. Never throws.
    /// </summary>
    /// <param name="userId">Jellyfin user who unlocked.</param>
    /// <param name="definition">The achievement.</param>
    /// <param name="currentValue">Metric value at unlock time (progress text).</param>
    /// <param name="ct">Cancellation token.</param>
    public async Task AnnounceAsync(
        Guid userId,
        AchievementDefinition definition,
        long currentValue,
        CancellationToken ct = default)
    {
        var content = Format(definition, currentValue);
        try
        {
            switch (Mode)
            {
                case AnnouncementMode.Disabled:
                    _log.LogDebug(
                        "Achievement {Id} unlocked by {User} (announcement disabled)",
                        definition.Id, userId);
                    return;

                case AnnouncementMode.Log:
                    _log.LogInformation(
                        "Achievement unlocked: {Id} ({Name}) by {User} — {Progress}",
                        definition.Id, definition.Name, userId, content);
                    return;

                case AnnouncementMode.Channel:
                    await AnnounceToChannelAsync(content, ct).ConfigureAwait(false);
                    return;

                default:
                    await AnnounceDmAsync(userId, content, ct).ConfigureAwait(false);
                    return;
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // Non-fatal by contract (#50): the unlock row is already committed.
            _log.LogWarning(
                ex,
                "Achievement announcement failed for {Id} / {User} (unlock kept)",
                definition.Id, userId);
        }
    }

    /// <summary>Announcement text with emoji + progress.</summary>
    public static string Format(AchievementDefinition definition, long currentValue)
        => $"🏆 **{definition.Name}** — {definition.Description} " +
           $"(`{currentValue:N0}` / `{definition.Threshold:N0}`)";

    private async Task AnnounceDmAsync(Guid userId, string content, CancellationToken ct)
    {
        var link = await _links.FindByJellyfinUserAsync(userId, ct).ConfigureAwait(false);
        if (link is null)
        {
            _log.LogWarning(
                "Achievement unlocked but user {User} has no Discord link — DM skipped",
                userId);
            return;
        }

        await _gateway.SendDirectMessageAsync(link.DiscordId, content, ct)
            .ConfigureAwait(false);
        _log.LogDebug("Achievement DM sent to Discord {DiscordId}", link.DiscordId);
    }

    private async Task AnnounceToChannelAsync(string content, CancellationToken ct)
    {
        var channelId = _config.Current.AnnouncementChannelId;
        if (string.IsNullOrWhiteSpace(channelId)
            || !ulong.TryParse(channelId, out var parsed))
        {
            _log.LogWarning(
                "AnnouncementMode=Channel but AnnouncementChannelId is not a snowflake — skipped");
            return;
        }

        await _gateway.SendChannelMessageAsync(parsed.ToString(), content, ct)
            .ConfigureAwait(false);
        _log.LogDebug("Achievement announcement posted to channel {Channel}", parsed);
    }
}
