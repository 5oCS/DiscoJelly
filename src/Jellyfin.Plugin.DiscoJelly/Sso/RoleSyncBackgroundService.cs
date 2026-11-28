using Jellyfin.Plugin.DiscoJelly.Configuration;
using MediaBrowser.Controller.Library;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.DiscoJelly.Sso;

/// <summary>
/// Periodic role reconciliation (M2, issue #28): every
/// <c>RoleSyncIntervalMinutes</c> re-applies Discord role grants for every
/// linked user while SSO is enabled. This is what catches role changes
/// missed by gateway events (bot offline, intent off, missed window).
/// </summary>
public sealed class RoleSyncBackgroundService : BackgroundService
{
    private static readonly TimeSpan MinInterval = TimeSpan.FromMinutes(1);

    private readonly ILinkStore _links;
    private readonly IPluginConfigProvider _config;
    private readonly IRoleSyncService _roleSync;
    private readonly IUserManager _users;
    private readonly ILogger<RoleSyncBackgroundService> _logger;

    /// <summary>Initializes a new instance of the <see cref="RoleSyncBackgroundService"/> class.</summary>
    public RoleSyncBackgroundService(
        ILinkStore links,
        IPluginConfigProvider config,
        IRoleSyncService roleSync,
        IUserManager users,
        ILogger<RoleSyncBackgroundService> logger)
    {
        ArgumentNullException.ThrowIfNull(links);
        ArgumentNullException.ThrowIfNull(config);
        ArgumentNullException.ThrowIfNull(roleSync);
        ArgumentNullException.ThrowIfNull(users);
        ArgumentNullException.ThrowIfNull(logger);
        _links = links;
        _config = config;
        _roleSync = roleSync;
        _users = users;
        _logger = logger;
    }

    /// <inheritdoc />
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            var configuration = _config.Current;
            var interval = TimeSpan.FromMinutes(Math.Max(configuration.RoleSyncIntervalMinutes, 1));
            if (interval < MinInterval)
            {
                interval = MinInterval;
            }

            try
            {
                await Task.Delay(interval, stoppingToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                return;
            }

            if (!configuration.SsoEnabled)
            {
                continue;
            }

            await ReconcileAsync(stoppingToken).ConfigureAwait(false);
        }
    }

    private async Task ReconcileAsync(CancellationToken ct)
    {
        var links = await _links.GetAllAsync(ct).ConfigureAwait(false);
        var synced = 0;
        foreach (var link in links)
        {
            ct.ThrowIfCancellationRequested();
            var user = _users.GetUserById(link.JellyfinUserId);
            if (user is null)
            {
                continue;
            }

            try
            {
                var applied = await _roleSync
                    .SyncAsync(user, link.DiscordId, knownRoles: null, ct)
                    .ConfigureAwait(false);
                if (applied is not null)
                {
                    synced++;
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _logger.LogWarning(
                    ex,
                    "Periodic role sync failed for {User} (Discord {DiscordId}).",
                    user.Username,
                    link.DiscordId);
            }
        }

        if (synced > 0)
        {
            _logger.LogDebug("Periodic role sync applied grants to {Count} linked user(s).", synced);
        }
    }
}
