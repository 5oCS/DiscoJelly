using Discord.WebSocket;
using Jellyfin.Plugin.DiscoJelly.Sso;

namespace Jellyfin.Plugin.DiscoJelly.Commands;

/// <summary>
/// SSO commands (M2, issue #30): <c>/admin-link</c> mints a short-lived
/// one-time code that binds the invoker's Discord identity to the Jellyfin
/// account redeeming it in the dashboard. Requires the Manage Server
/// permission — only Discord-trusted operators may mint link codes
/// (behavior spec §5).
/// </summary>
public sealed class SsoCommands
{
    private readonly LinkCodeStore _linkCodes;

    /// <summary>Initializes a new instance of the <see cref="SsoCommands"/> class.</summary>
    public SsoCommands(LinkCodeStore linkCodes)
    {
        ArgumentNullException.ThrowIfNull(linkCodes);
        _linkCodes = linkCodes;
    }

    /// <summary>Registers SSO commands.</summary>
    /// <param name="registry">Target registry.</param>
    public void Register(CommandRegistry registry)
    {
        ArgumentNullException.ThrowIfNull(registry);

        registry.Register(new CommandDefinition(
            "admin-link",
            "Get a one-time code to link your Discord account to Jellyfin",
            HandleAsync));
    }

    private async Task HandleAsync(IDiscoInteraction interaction)
    {
        var raw = interaction.Raw;
        if (raw is null)
        {
            await interaction.RespondAsync(
                "Could not resolve your Discord identity.",
                ephemeral: true).ConfigureAwait(false);
            return;
        }

        var guildUser = raw.User as SocketGuildUser;
        if (guildUser is null || !guildUser.GuildPermissions.ManageGuild)
        {
            await interaction.RespondAsync(
                "This command requires the **Manage Server** permission.",
                ephemeral: true).ConfigureAwait(false);
            return;
        }

        var code = _linkCodes.Issue(
            guildUser.Id.ToString(System.Globalization.CultureInfo.InvariantCulture),
            guildUser.Username);

        await interaction.RespondAsync(
            "Your Jellyfin link code: `" + code.Code + "`\n" +
            "Redeem it in the Jellyfin dashboard under Plugins → DiscoJelly within " +
            LinkCodeStore.Ttl.TotalMinutes.ToString("0", System.Globalization.CultureInfo.InvariantCulture) +
            " minutes (Dashboard → Link Discord account). It can be used once.",
            ephemeral: true).ConfigureAwait(false);
    }
}
