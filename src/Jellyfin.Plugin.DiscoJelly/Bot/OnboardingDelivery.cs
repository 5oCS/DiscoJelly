using Jellyfin.Plugin.DiscoJelly.Configuration;
using Jellyfin.Plugin.DiscoJelly.Onboarding;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Jellyfin.Plugin.DiscoJelly.Bot;

/// <summary>
/// Discord-side delivery for onboarding (M6.3, issue #56): the review
/// embed with ✅/❌ buttons goes to the members of the configured owner
/// roles by DM; when no DM lands (closed DMs, no guild) it falls back to
/// the configured review channel. Decision/expiry notices DM the
/// requester directly.
/// </summary>
public sealed class OnboardingDelivery : IOnboardingDelivery
{
    /// <summary>Fixed custom id — the registry routes it like a command
    /// and the handler resolves the request via the message id.</summary>
    public const string ApproveCustomId = "dj-onb-approve";

    /// <summary>Fixed custom id for the reject button.</summary>
    public const string RejectCustomId = "dj-onb-reject";

    private readonly IDiscordGateway _gateway;
    private readonly IPluginConfigProvider _config;
    private readonly RateLimiting.OperationRateLimiter _limiter;
    private readonly ILogger<OnboardingDelivery> _logger;

    /// <summary>Initializes a new instance of the <see cref="OnboardingDelivery"/> class.</summary>
    public OnboardingDelivery(
        IDiscordGateway gateway,
        IPluginConfigProvider config,
        RateLimiting.OperationRateLimiter limiter,
        ILogger<OnboardingDelivery>? logger = null)
    {
        ArgumentNullException.ThrowIfNull(gateway);
        ArgumentNullException.ThrowIfNull(config);
        ArgumentNullException.ThrowIfNull(limiter);
        _gateway = gateway;
        _config = config;
        _limiter = limiter;
        _logger = logger ?? NullLogger<OnboardingDelivery>.Instance;
    }

    /// <inheritdoc />
    public async Task<ReviewDelivery> SendReviewAsync(
        OnboardingRequest request, string? guildId, CancellationToken ct)
    {
        var content =
            "🎫 **Onboarding request** from **" + request.DiscordUsername + "** (<@" +
            request.DiscordId + ">)\n" +
            "Requested <t:" + request.CreatedAt.ToUnixTimeSeconds() + ":R> — " +
            "approve or reject.\n" +
            "Request id `" + request.RequestId + "`";
        var buttons = new List<ComponentButton>
        {
            new(ApproveCustomId, "✅ Approve", Danger: false),
            new(RejectCustomId, "❌ Reject", Danger: true)
        };

        var messageIds = new List<string>();
        var delivered = false;

        // Primary: DM every member holding a configured owner role.
        if (!string.IsNullOrEmpty(guildId))
        {
            foreach (var roleId in _config.Current.OnboardingOwnerRoleIds)
            {
                IReadOnlyList<string> members;
                try
                {
                    members = await _gateway.GetUserIdsWithRoleAsync(
                        guildId, roleId, ct).ConfigureAwait(false);
                }
                catch (Exception ex)
                {
                    _logger.LogWarning(
                        ex, "Could not enumerate members of owner role {RoleId}.", roleId);
                    continue;
                }

                foreach (var memberId in members)
                {
                    // M6.5 discord_api gate: bound in-flight REST fan-out
                    // (a fan-out to many owners must not burst the API).
                    if (!_limiter.TryEnterApi(2000))
                    {
                        _logger.LogWarning(
                            "Discord API concurrency saturated; skipping review DM to {MemberId}.",
                            memberId);
                        continue;
                    }

                    try
                    {
                        var messageId = await _gateway.SendDirectMessageWithButtonsAsync(
                            memberId, content, buttons, ct).ConfigureAwait(false);
                        if (messageId is not null)
                        {
                            messageIds.Add(messageId);
                            delivered = true;
                        }
                    }
                    catch (Exception ex)
                    {
                        _logger.LogInformation(
                            ex, "Owner DM to {MemberId} failed; continuing.", memberId);
                    }
                    finally
                    {
                        _limiter.ExitApi();
                    }
                }
            }
        }

        // Fallback (also the only path when no owner roles are configured):
        // post into the review channel.
        var usedFallback = false;
        var channelId = _config.Current.OnboardingReviewChannelId;
        if (!delivered && !string.IsNullOrEmpty(channelId))
        {
            try
            {
                var messageId = await _gateway.SendChannelMessageWithButtonsAsync(
                    channelId, content, buttons, ct).ConfigureAwait(false);
                if (messageId is not null)
                {
                    messageIds.Add(messageId);
                    delivered = true;
                    usedFallback = true;
                }
            }
            catch (Exception ex)
            {
                _logger.LogWarning(
                    ex, "Onboarding review channel {ChannelId} post failed.", channelId);
            }
        }

        return new ReviewDelivery(delivered, usedFallback, messageIds);
    }

    /// <inheritdoc />
    public async Task<bool> NotifyRequesterAsync(
        string discordId, string message, CancellationToken ct)
    {
        try
        {
            await _gateway.SendDirectMessageAsync(discordId, message, ct)
                .ConfigureAwait(false);
            return true;
        }
        catch (Exception ex)
        {
            _logger.LogInformation(
                ex, "Requester DM to {DiscordId} failed (closed DMs?).", discordId);
            return false;
        }
    }
}
