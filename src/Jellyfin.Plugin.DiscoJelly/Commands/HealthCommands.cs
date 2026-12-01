using Discord.WebSocket;
using Jellyfin.Plugin.DiscoJelly.Configuration;
using Jellyfin.Plugin.DiscoJelly.Health;

namespace Jellyfin.Plugin.DiscoJelly.Commands;

/// <summary>
/// <c>/discojelly-health</c> (M6.4, issue #57): ephemeral health snapshot
/// for administrators. Authorization ladder, fail closed: a configured
/// admin role (RoleAdminIds) or onboarding-owner role
/// (OnboardingOwnerRoleIds), otherwise the Manage Server permission —
/// the same posture as the link-code command.
/// </summary>
public sealed class HealthCommands
{
    private readonly HealthMonitoringService _health;
    private readonly IPluginConfigProvider _config;

    /// <summary>Initializes a new instance of the <see cref="HealthCommands"/> class.</summary>
    public HealthCommands(HealthMonitoringService health, IPluginConfigProvider config)
    {
        ArgumentNullException.ThrowIfNull(health);
        ArgumentNullException.ThrowIfNull(config);
        _health = health;
        _config = config;
    }

    /// <summary>Registers the health command.</summary>
    /// <param name="registry">Target registry.</param>
    public void Register(CommandRegistry registry)
    {
        ArgumentNullException.ThrowIfNull(registry);
        registry.Register(new CommandDefinition(
            "discojelly-health",
            "DiscoJelly health snapshot (admin)",
            HandleAsync));
    }

    /// <summary>Shared authorization check (unit-testable without socket
    /// objects): admin/owner roles or Manage Server.</summary>
    public static bool IsAuthorized(
        IReadOnlyList<string> roleIds, bool manageServer, PluginConfiguration config)
    {
        if (manageServer)
        {
            return true;
        }

        foreach (var roleId in roleIds)
        {
            if (config.RoleAdminIds.Contains(roleId) ||
                config.OnboardingOwnerRoleIds.Contains(roleId))
            {
                return true;
            }
        }

        return false;
    }

    private async Task HandleAsync(IDiscoInteraction interaction)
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
        var roleIds = guildUser?.Roles
            .Select(r => r.Id.ToString(
                System.Globalization.CultureInfo.InvariantCulture))
            .ToList() ?? (IReadOnlyList<string>)Array.Empty<string>();
        var manageServer = guildUser?.GuildPermissions.ManageGuild ?? false;

        if (!IsAuthorized(roleIds, manageServer, _config.Current))
        {
            await interaction.RespondAsync(
                "⛔ This command is admin-only.",
                ephemeral: true).ConfigureAwait(false);
            return;
        }

        var snapshot = await _health.SnapshotAsync(CancellationToken.None)
            .ConfigureAwait(false);

        var builder = new System.Text.StringBuilder();
        builder.Append("**DiscoJelly health — ").Append(Emoji(snapshot.Worst))
            .Append(' ').Append(snapshot.Worst).Append("**\n");
        foreach (var probe in snapshot.Probes)
        {
            builder.Append(Emoji(probe.Status)).Append(' ')
                .Append('`').Append(probe.Name).Append("` — ")
                .Append(probe.Detail ?? probe.Status.ToString())
                .Append('\n');
        }

        await interaction.RespondAsync(builder.ToString(), ephemeral: true)
            .ConfigureAwait(false);
    }

    private static string Emoji(HealthStatus status) => status switch
    {
        HealthStatus.Healthy => "🟢",
        HealthStatus.Degraded => "🟡",
        HealthStatus.Error => "🔴",
        _ => "⚪"
    };
}
