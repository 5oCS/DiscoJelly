using Discord.WebSocket;
using MediaBrowser.Controller.Library;
using Jellyfin.Plugin.DiscoJelly.Configuration;
using Jellyfin.Plugin.DiscoJelly.Sso;

namespace Jellyfin.Plugin.DiscoJelly.Commands;

/// <summary>
/// Account-link commands (M6.1, issue #54): <c>/discojelly-linkcode</c>
/// issues a 10-minute one-time code for a Jellyfin user (Manage Server
/// permission — only Discord-trusted operators may mint), and
/// <c>/discojelly-linkclaim</c> lets any Discord member claim a code,
/// binding their identity to that Jellyfin account. Replaces the M2
/// stopgap <c>/admin-link</c> flow (issue #30).
/// </summary>
public sealed class SsoCommands
{
    private readonly AccountLinkService _links;
    private readonly IUserManager _users;
    private readonly PasswordTicketService _tickets;
    private readonly IPluginConfigProvider _config;

    /// <summary>Initializes a new instance of the <see cref="SsoCommands"/> class.</summary>
    public SsoCommands(
        AccountLinkService links,
        IUserManager users,
        PasswordTicketService tickets,
        IPluginConfigProvider config)
    {
        ArgumentNullException.ThrowIfNull(links);
        ArgumentNullException.ThrowIfNull(users);
        ArgumentNullException.ThrowIfNull(tickets);
        ArgumentNullException.ThrowIfNull(config);
        _links = links;
        _users = users;
        _tickets = tickets;
        _config = config;
    }

    /// <summary>Registers account-link commands.</summary>
    /// <param name="registry">Target registry.</param>
    public void Register(CommandRegistry registry)
    {
        ArgumentNullException.ThrowIfNull(registry);

        registry.Register(new CommandDefinition(
            "discojelly-linkcode",
            "Issue a one-time code linking a Jellyfin user to Discord (admin)",
            HandleIssueAsync,
            new[]
            {
                new CommandParameter(
                    "user",
                    "Jellyfin username to link",
                    CommandParameterType.String,
                    Required: true),
            }));

        registry.Register(new CommandDefinition(
            "discojelly-linkclaim",
            "Claim a link code to connect your Discord account to Jellyfin",
            HandleClaimAsync,
            new[]
            {
                new CommandParameter(
                    "code",
                    "The one-time code you received",
                    CommandParameterType.String,
                    Required: true),
            }));

        registry.Register(new CommandDefinition(
            "discojelly-password",
            "Get a link to set your Jellyfin password (admin: pass a username)",
            HandlePasswordAsync,
            new[]
            {
                new CommandParameter(
                    "user", "Jellyfin username (admin only; omit for yourself)",
                    CommandParameterType.String, Required: false),
            }));
    }

    private async Task HandleIssueAsync(IDiscoInteraction interaction)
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

        var name = interaction.Options.TryGetValue("user", out var v) ? v as string : null;
        if (string.IsNullOrWhiteSpace(name))
        {
            await interaction.RespondAsync(
                "Provide the Jellyfin username to link.",
                ephemeral: true).ConfigureAwait(false);
            return;
        }

        var user = _users.GetUserByName(name.Trim());
        if (user is null)
        {
            await interaction.RespondAsync(
                "No Jellyfin user named `" + name.Trim() + "`.",
                ephemeral: true).ConfigureAwait(false);
            return;
        }

        try
        {
            var code = await _links.IssueAsync(
                user.Id,
                actor: "discord:" + guildUser.Id.ToString(System.Globalization.CultureInfo.InvariantCulture),
                issuedTo: guildUser.Id.ToString(System.Globalization.CultureInfo.InvariantCulture))
                .ConfigureAwait(false);

            var minutes = _config.Current.LinkCodeTtlMinutes.ToString(
                "0", System.Globalization.CultureInfo.InvariantCulture);
            await interaction.RespondAsync(
                "Link code for **" + user.Username + "**: `" + code + "`\n" +
                "It expires in " + minutes + " minutes and works once. " +
                "Have the Discord user run `/discojelly-linkclaim code:" + code + "`.",
                ephemeral: true).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is InvalidOperationException or ArgumentException)
        {
            await interaction.RespondAsync(ex.Message, ephemeral: true).ConfigureAwait(false);
        }
    }

    private async Task HandleClaimAsync(IDiscoInteraction interaction)
    {
        var raw = interaction.Raw;
        if (raw?.User is null)
        {
            await interaction.RespondAsync(
                "Could not resolve your Discord identity.",
                ephemeral: true).ConfigureAwait(false);
            return;
        }

        var code = interaction.Options.TryGetValue("code", out var v) ? v as string : null;
        if (string.IsNullOrWhiteSpace(code))
        {
            await interaction.RespondAsync(
                "Provide the link code you received.",
                ephemeral: true).ConfigureAwait(false);
            return;
        }

        try
        {
            var entry = await _links.ClaimAsync(
                code,
                raw.User.Id.ToString(System.Globalization.CultureInfo.InvariantCulture),
                raw.User.Username)
                .ConfigureAwait(false);

            var linked = _users.GetUserById(entry.JellyfinUserId);
            await interaction.RespondAsync(
                "Linked to Jellyfin account **" + (linked?.Username ?? "unknown") + "**. " +
                "Role sync will run on your next login.",
                ephemeral: true).ConfigureAwait(false);
        }
        catch (KeyNotFoundException)
        {
            await interaction.RespondAsync(
                "That link code is invalid or expired.",
                ephemeral: true).ConfigureAwait(false);
        }
        catch (InvalidOperationException ex)
        {
            await interaction.RespondAsync(ex.Message, ephemeral: true).ConfigureAwait(false);
        }
    }
    private async Task HandlePasswordAsync(IDiscoInteraction interaction)
    {
        var raw = interaction.Raw;
        if (raw?.User is null)
        {
            await interaction.RespondAsync(
                "Could not resolve your Discord identity.",
                ephemeral: true).ConfigureAwait(false);
            return;
        }

        var username = interaction.Options.TryGetValue("user", out var v)
            ? v as string
            : null;
        Jellyfin.Database.Implementations.Entities.User? user;
        string actor;

        if (string.IsNullOrWhiteSpace(username))
        {
            var discordId = raw.User.Id.ToString(
                System.Globalization.CultureInfo.InvariantCulture);
            var link = await _links.FindByDiscordUserAsync(
                discordId, CancellationToken.None).ConfigureAwait(false);
            if (link is null)
            {
                await interaction.RespondAsync(
                    "Your Discord account is not linked to a Jellyfin user. " +
                    "Ask an admin for `/discojelly-linkcode` first.",
                    ephemeral: true).ConfigureAwait(false);
                return;
            }

            user = _users.GetUserById(link.JellyfinUserId);
            if (user is null)
            {
                await interaction.RespondAsync(
                    "The linked Jellyfin account no longer exists.",
                    ephemeral: true).ConfigureAwait(false);
                return;
            }

            actor = "discord:" + discordId;
        }
        else
        {
            var guildUser = raw.User as SocketGuildUser;
            if (guildUser is null || !guildUser.GuildPermissions.ManageGuild)
            {
                await interaction.RespondAsync(
                    "This command requires the **Manage Server** permission.",
                    ephemeral: true).ConfigureAwait(false);
                return;
            }

            user = _users.GetUserByName(username.Trim());
            if (user is null)
            {
                await interaction.RespondAsync(
                    "No Jellyfin user named `" + username.Trim() + "`.",
                    ephemeral: true).ConfigureAwait(false);
                return;
            }

            actor = "discord:" + guildUser.Id.ToString(
                System.Globalization.CultureInfo.InvariantCulture);
        }

        string token;
        try
        {
            token = await _tickets.IssueAsync(
                user!.Id, actor,
                revokeSessions: _config.Current.PasswordRevokeSessionsDefault,
                CancellationToken.None).ConfigureAwait(false);
        }
        catch (InvalidOperationException ex)
        {
            await interaction.RespondAsync(ex.Message, ephemeral: true)
                .ConfigureAwait(false);
            return;
        }

        var path = "/DiscordAuth/PasswordPage?token=" +
                   Uri.EscapeDataString(token);
        var baseUrl = (_config.Current.PublicBaseUrl ?? string.Empty)
            .TrimEnd('/');
        var url = baseUrl.Length > 0
            ? baseUrl + path
            : path;

        var reply = "Set-password link for **" + user!.Username + "**:\n" +
                    url + "\n" +
                    "Valid 30 minutes, works once, and revokes the user's " +
                    "other sessions.";
        if (baseUrl.Length == 0)
        {
            reply += "\n(No PublicBaseUrl configured — prefix this path " +
                     "with your Jellyfin server URL.)";
        }

        await interaction.RespondAsync(reply, ephemeral: true)
            .ConfigureAwait(false);
    }
}
