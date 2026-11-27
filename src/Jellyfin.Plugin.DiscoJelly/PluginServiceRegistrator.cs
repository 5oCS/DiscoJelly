using MediaBrowser.Controller;
using MediaBrowser.Controller.Plugins;
using Microsoft.Extensions.DependencyInjection;

namespace Jellyfin.Plugin.DiscoJelly;

/// <summary>
/// Registers DiscoJelly services into the Jellyfin DI container.
/// Jellyfin instantiates this class via its parameterless constructor.
/// </summary>
public class PluginServiceRegistrator : IPluginServiceRegistrator
{
    /// <inheritdoc />
    public void RegisterServices(IServiceCollection serviceCollection, IServerApplicationHost applicationHost)
    {
        // M1+: SecretStore, DiscordBotService, CommandRegistry
        // M2+: DiscordOAuthService, RoleSyncService
        // M3+: PlaybackTracker, HeadlessSessionSink
        // M4+: VoiceConnectionManager, QueueService
        // M5+: AchievementService, LeaderboardService
        // M6+: AccountLinkService, OnboardingService, AuditLog
    }
}
