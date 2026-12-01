using Discord.WebSocket;
using Jellyfin.Plugin.DiscoJelly.Onboarding;

namespace Jellyfin.Plugin.DiscoJelly.Commands;

/// <summary>
/// Onboarding commands and review buttons (M6.3, issue #56):
/// <c>/discojelly-request-access</c> starts a request; the ✅/❌ buttons on
/// the review message decide it. Button clicks resolve their request via
/// the message id (fixed custom ids), and the owner-role spoof guard runs
/// inside <see cref="OnboardingService.DecideAsync"/> — including DM clicks,
/// whose clicker roles are resolved against the request's stored guild.
/// </summary>
public sealed class OnboardingCommands
{
    private readonly OnboardingService _onboarding;
    private readonly Bot.IDiscordGateway _gateway;

    /// <summary>Initializes a new instance of the <see cref="OnboardingCommands"/> class.</summary>
    public OnboardingCommands(OnboardingService onboarding, Bot.IDiscordGateway gateway)
    {
        ArgumentNullException.ThrowIfNull(onboarding);
        ArgumentNullException.ThrowIfNull(gateway);
        _onboarding = onboarding;
        _gateway = gateway;
    }

    /// <summary>Registers the command and both decision buttons.</summary>
    /// <param name="registry">Target registry.</param>
    public void Register(CommandRegistry registry)
    {
        ArgumentNullException.ThrowIfNull(registry);

        registry.Register(new CommandDefinition(
            "discojelly-request-access",
            "Ask for a Jellyfin account (reviewed by the server owners)",
            HandleRequestAsync));

        registry.RegisterComponent(
            Bot.OnboardingDelivery.ApproveCustomId,
            interaction => HandleDecisionAsync(interaction, approve: true));
        registry.RegisterComponent(
            Bot.OnboardingDelivery.RejectCustomId,
            interaction => HandleDecisionAsync(interaction, approve: false));
    }

    private async Task HandleRequestAsync(IDiscoInteraction interaction)
    {
        var raw = interaction.Raw;
        if (raw?.User is null)
        {
            await interaction.RespondAsync(
                "Could not resolve your Discord identity.",
                ephemeral: true).ConfigureAwait(false);
            return;
        }

        var guildUser = raw.User as SocketGuildUser;
        var username = guildUser?.Username ?? raw.User.Username;
        var discordId = raw.User.Id.ToString(
            System.Globalization.CultureInfo.InvariantCulture);
        var guildId = interaction.GuildId?.ToString(
            System.Globalization.CultureInfo.InvariantCulture);

        var outcome = await _onboarding.RequestAsync(
            discordId, username, guildId, CancellationToken.None)
            .ConfigureAwait(false);

        var reply = outcome.Status switch
        {
            RequestStatus.Pending =>
                "✅ Request sent — the server owners have been notified. " +
                "Watch your DMs for the verdict.",
            RequestStatus.AlreadyPending =>
                "You already have a request pending — hang tight.",
            RequestStatus.OnCooldown =>
                "⏳ Your last request was rejected — you can request again " +
                (outcome.CooldownUntil is { } until
                    ? $"<t:{until.ToUnixTimeSeconds()}:R>."
                    : "after the cooldown."),
            RequestStatus.ReviewUnavailable =>
                "⚠️ Couldn't reach the reviewers right now — try again in a few minutes.",
            RequestStatus.RateLimited =>
                "⏳ Slow down — try again in " +
                Math.Max(1, (int)Math.Ceiling(
                    (outcome.RetryAfter ?? TimeSpan.FromSeconds(1)).TotalSeconds)) +
                " second(s).",
            _ => "Unexpected onboarding result."
        };

        await interaction.RespondAsync(reply, ephemeral: true).ConfigureAwait(false);
    }

    private async Task HandleDecisionAsync(
        IDiscoInteraction interaction, bool approve)
    {
        var component = interaction.Raw as SocketMessageComponent;
        var messageId = component?.Message.Id.ToString(
            System.Globalization.CultureInfo.InvariantCulture);
        var clicker = component?.User;
        if (messageId is null || clicker is null)
        {
            await interaction.RespondAsync(
                "Could not resolve this review action.",
                ephemeral: true).ConfigureAwait(false);
            return;
        }

        var requestId = await _onboarding.GetRequestIdByMessageIdAsync(
            messageId, CancellationToken.None).ConfigureAwait(false);
        if (requestId is null)
        {
            await interaction.RespondAsync(
                "That request no longer exists.",
                ephemeral: true).ConfigureAwait(false);
            return;
        }

        var request = await _onboarding.GetRequestAsync(
            requestId.Value, CancellationToken.None).ConfigureAwait(false);

        // Roles: in-guild clicks carry them; DM clicks are resolved
        // against the guild the request came from (stored on the row).
        IReadOnlyList<string> roles;
        if (clicker is SocketGuildUser guildClicker)
        {
            roles = guildClicker.Roles
                .Select(r => r.Id.ToString(
                    System.Globalization.CultureInfo.InvariantCulture))
                .ToList();
        }
        else if (!string.IsNullOrEmpty(request?.GuildId))
        {
            roles = await _gateway.GetMemberRolesAsync(
                request.GuildId!,
                clicker.Id.ToString(System.Globalization.CultureInfo.InvariantCulture),
                CancellationToken.None).ConfigureAwait(false);
        }
        else
        {
            roles = Array.Empty<string>();
        }

        var approverId = clicker.Id.ToString(
            System.Globalization.CultureInfo.InvariantCulture);
        var outcome = await _onboarding.DecideAsync(
            requestId.Value, approverId, roles, approve,
            reason: null, CancellationToken.None).ConfigureAwait(false);

        var reply = outcome.Status switch
        {
            DecideStatus.Approved =>
                "✅ Approved — **" + outcome.Username + "** was created and " +
                "DM'd their set-password link.",
            DecideStatus.Rejected =>
                "❌ Rejected — the requester was notified.",
            DecideStatus.NotAuthorized =>
                "⛔ Only the configured onboarding owners can decide.",
            DecideStatus.AlreadyDecided =>
                "This request was already handled.",
            DecideStatus.NotFound =>
                "That request no longer exists.",
            DecideStatus.Failed =>
                "⚠️ Approval failed — the request was reopened; check the logs.",
            _ => "Unexpected decision result."
        };

        await interaction.RespondAsync(reply, ephemeral: true).ConfigureAwait(false);
    }
}
