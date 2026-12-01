using Jellyfin.Plugin.DiscoJelly.Audit;
using Jellyfin.Plugin.DiscoJelly.Configuration;

namespace Jellyfin.Plugin.DiscoJelly.Commands;

/// <summary>
/// <c>/discojelly-audit [count]</c> (M6.6, issue #59): the recent audit
/// trail as an ephemeral message. Same fail-closed authorization ladder
/// as /discojelly-health (admin role, onboarding-owner role, or Manage
/// Server); details render through the stored (already-scrubbed) JSON,
/// truncated for chat.
/// </summary>
public sealed class AuditCommands
{
    private const int DefaultCount = 10;
    private const int MaxCount = 25;

    private readonly AuditLog _audit;
    private readonly IPluginConfigProvider _config;

    /// <summary>Initializes a new instance of the <see cref="AuditCommands"/> class.</summary>
    public AuditCommands(AuditLog audit, IPluginConfigProvider config)
    {
        ArgumentNullException.ThrowIfNull(audit);
        ArgumentNullException.ThrowIfNull(config);
        _audit = audit;
        _config = config;
    }

    /// <summary>Registers the audit command.</summary>
    /// <param name="registry">Target registry.</param>
    public void Register(CommandRegistry registry)
    {
        ArgumentNullException.ThrowIfNull(registry);
        registry.Register(new CommandDefinition(
            "discojelly-audit",
            "Recent DiscoJelly audit entries (admin)",
            HandleAsync,
            new[]
            {
                new CommandParameter(
                    "count", "How many entries (1-25, default 10)",
                    CommandParameterType.String, Required: false)
            }));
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

        var guildUser = raw.User as Discord.WebSocket.SocketGuildUser;
        var roleIds = guildUser?.Roles
            .Select(r => r.Id.ToString(
                System.Globalization.CultureInfo.InvariantCulture))
            .ToList() ?? (IReadOnlyList<string>)Array.Empty<string>();
        var manageServer = guildUser?.GuildPermissions.ManageGuild ?? false;
        if (!HealthCommands.IsAuthorized(roleIds, manageServer, _config.Current))
        {
            await interaction.RespondAsync(
                "⛔ This command is admin-only.",
                ephemeral: true).ConfigureAwait(false);
            return;
        }

        var count = DefaultCount;
        if (interaction.Options.TryGetValue("count", out var rawCount) &&
            rawCount is string text &&
            int.TryParse(text, out var parsed))
        {
            count = Math.Clamp(parsed, 1, MaxCount);
        }

        var rows = await _audit.RecentAsync(count, CancellationToken.None)
            .ConfigureAwait(false);
        if (rows.Count == 0)
        {
            await interaction.RespondAsync(
                "The audit log is empty.", ephemeral: true).ConfigureAwait(false);
            return;
        }

        var builder = new System.Text.StringBuilder();
        builder.Append("**Audit — last ").Append(rows.Count).Append("**\n```");
        foreach (var row in rows)
        {
            builder.Append(row.At.ToLocalTime().ToString("MM-dd HH:mm:ss"))
                .Append(' ').Append(row.Action)
                .Append(" | ").Append(row.Actor);
            if (!string.IsNullOrEmpty(row.Target))
            {
                builder.Append(" -> ").Append(row.Target);
            }

            builder.Append('\n');
        }

        builder.Append("```");
        await interaction.RespondAsync(builder.ToString(), ephemeral: true)
            .ConfigureAwait(false);
    }
}
