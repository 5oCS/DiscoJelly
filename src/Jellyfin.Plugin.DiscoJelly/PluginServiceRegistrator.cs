using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.Session;
using Jellyfin.Plugin.DiscoJelly.Api;
using Jellyfin.Plugin.DiscoJelly.Authentication;
using Jellyfin.Plugin.DiscoJelly.Bot;
using Jellyfin.Plugin.DiscoJelly.Commands;
using Jellyfin.Plugin.DiscoJelly.Configuration;
using Jellyfin.Plugin.DiscoJelly.Data;
using Jellyfin.Plugin.DiscoJelly.Gamification;
using Jellyfin.Plugin.DiscoJelly.Middleware;
using Jellyfin.Plugin.DiscoJelly.Music;
using Jellyfin.Plugin.DiscoJelly.Music.Voice;
using Jellyfin.Plugin.DiscoJelly.Presence;
using Jellyfin.Plugin.DiscoJelly.Tracking;
using Jellyfin.Plugin.DiscoJelly.Security;
using Jellyfin.Plugin.DiscoJelly.Sso;
using MediaBrowser.Controller;
using MediaBrowser.Controller.Authentication;
using MediaBrowser.Controller.Plugins;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.DiscoJelly;

/// <summary>
/// Jellyfin discovers this type from the plugin assembly and calls
/// <see cref="RegisterServices"/> before the host starts. Registration is
/// eager and explicit — no assembly scanning in the request path.
/// </summary>
public class PluginServiceRegistrator : IPluginServiceRegistrator
{
    /// <summary>
    /// Called by Jellyfin after plugin assembly load. Registers M1 services
    /// (encrypted secret store, config provider, command registry, Discord
    /// gateway, hosted bot service) and the M2 Discord SSO services
    /// (issues #24–#30): state/PKCE store, OAuth service, link store,
    /// authentication provider, login-button injection, role reconciler.
    /// </summary>
    /// <param name="serviceCollection">Jellyfin's service collection.</param>
    /// <param name="applicationHost">Server application host.</param>
    public void RegisterServices(IServiceCollection serviceCollection, IServerApplicationHost applicationHost)
    {
        ArgumentNullException.ThrowIfNull(serviceCollection);
        ArgumentNullException.ThrowIfNull(applicationHost);

        // SecretStore: the data directory is resolved lazily because the
        // plugin instance (which owns DataFolderPath) is created by the
        // plugin loader, not by DI.
        serviceCollection.AddSingleton<ISecretStore>(static provider =>
            new AesGcmSecretStore(
                provider.GetRequiredService<ILogger<AesGcmSecretStore>>(),
                static () => Plugin.Instance?.DataFolderPath
                             ?? throw new InvalidOperationException(
                                 "DiscoJelly plugin instance is not initialized yet")));

        serviceCollection.AddSingleton<IPluginConfigProvider, PluginConfigProvider>();

        // Command registry. Placeholders are registered by the bot service
        // when it starts — one shared registration path for production and
        // tests (double registration would collision-warn on every restart).
        serviceCollection.AddSingleton(static provider => new CommandRegistry(
            provider.GetRequiredService<ILogger<CommandRegistry>>(),
            provider.GetRequiredService<IPluginConfigProvider>()));

        serviceCollection.AddSingleton<IDiscordGateway, DiscordGateway>();

        // Single instance used both as the hosted service and by the
        // controller (status + token wake-ups).
        serviceCollection.AddSingleton<DiscordBotService>();
        serviceCollection.AddHostedService(static provider =>
            provider.GetRequiredService<DiscordBotService>());

        // --- M2: Discord SSO (issues #24–#30) -----------------------------

        // Browser-flow stores: authorize-state/PKCE, one-time handoff, and
        // Discord link codes. All in-memory and process-local (single Jellyfin
        // process; a restart drops in-flight flows, which is safe — they are
        // short-lived and single-use).
        serviceCollection.AddSingleton<OAuthStateStore>();
        serviceCollection.AddSingleton<SsoHandoffStore>();
        // Jellyfin ↔ Discord account links (M6.1/#54: SQLite account_links
        // with one-time import of the legacy sso-links.json file).
        serviceCollection.AddSingleton<ILinkStore>(static provider =>
            new SqliteLinkStore(
                provider.GetRequiredService<Data.DiscoJellyDatabase>(),
                static () => Plugin.Instance?.DataFolderPath
                             ?? throw new InvalidOperationException(
                                 "DiscoJelly plugin instance is not initialized yet"),
                provider.GetRequiredService<ILogger<SqliteLinkStore>>()));

        // Shared sliding-window rate limiter (M6.5/#58).
        serviceCollection.AddSingleton(static provider =>
            new RateLimiting.OperationRateLimiter(
                provider.GetRequiredService<IPluginConfigProvider>(),
                provider.GetService<TimeProvider>()));

        // Account linking: issue/claim/unlink with audit + presence +
        // role cascade (M6.1/#54).
        serviceCollection.AddSingleton(static provider =>
            new AccountLinkService(
                provider.GetRequiredService<Data.DiscoJellyDatabase>(),
                provider.GetRequiredService<ILinkStore>(),
                provider.GetRequiredService<Presence.IPresenceLinkStore>(),
                provider.GetRequiredService<IRoleSyncService>(),
                provider.GetRequiredService<IUserManager>(),
                provider.GetRequiredService<Audit.AuditLog>(),
                provider.GetRequiredService<IPluginConfigProvider>(),
                limiter: provider.GetRequiredService<RateLimiting.OperationRateLimiter>()));

        // One-time password tickets for the embedded set-password page
        // (M6.2/#55).
        serviceCollection.AddSingleton(static provider =>
            new PasswordTicketService(
                provider.GetRequiredService<Data.DiscoJellyDatabase>(),
                provider.GetRequiredService<IPluginConfigProvider>(),
                provider.GetRequiredService<IUserManager>(),
                provider.GetRequiredService<ISessionManager>(),
                provider.GetRequiredService<Audit.AuditLog>(),
                limiter: provider.GetRequiredService<RateLimiting.OperationRateLimiter>()));

        // Onboarding: Discord-native request/approve flow (M6.3/#56).
        serviceCollection.AddSingleton<Onboarding.IOnboardingDelivery, Bot.OnboardingDelivery>();
        serviceCollection.AddSingleton(static provider =>
            new Onboarding.OnboardingService(
                provider.GetRequiredService<Data.DiscoJellyDatabase>(),
                provider.GetRequiredService<IUserManager>(),
                provider.GetRequiredService<ILinkStore>(),
                provider.GetRequiredService<IRoleSyncService>(),
                provider.GetRequiredService<PasswordTicketService>(),
                provider.GetRequiredService<Audit.AuditLog>(),
                provider.GetRequiredService<IPluginConfigProvider>(),
                provider.GetRequiredService<Onboarding.IOnboardingDelivery>(),
                limiter: provider.GetRequiredService<RateLimiting.OperationRateLimiter>()));
        serviceCollection.AddSingleton<Commands.OnboardingCommands>();

        // Health: isolated probes, 30 s cache, outage alert (M6.4/#57).
        serviceCollection.AddSingleton<IReadOnlyList<Health.HealthProbeSpec>>(
            static provider => Health.HealthProbeFactory.Create(
                provider.GetRequiredService<IDiscordGateway>(),
                provider.GetRequiredService<VoiceConnectionManager>(),
                provider.GetRequiredService<MusicService>(),
                provider.GetRequiredService<Data.DiscoJellyDatabase>(),
                provider.GetRequiredService<FfmpegLocator>(),
                provider.GetRequiredService<ISecretStore>(),
                provider.GetRequiredService<Presence.IPresenceLinkStore>()));
        serviceCollection.AddSingleton(static provider =>
            new Health.HealthMonitoringService(
                provider.GetRequiredService<IReadOnlyList<Health.HealthProbeSpec>>(),
                provider.GetRequiredService<IDiscordGateway>(),
                provider.GetRequiredService<IPluginConfigProvider>(),
                provider.GetService<TimeProvider>()));
        serviceCollection.AddSingleton<Commands.HealthCommands>();
        serviceCollection.AddSingleton<Commands.AuditCommands>();
        serviceCollection.AddHostedService(static provider =>
            new Health.ConfigAuditService(
                provider.GetRequiredService<IPluginConfigProvider>(),
                provider.GetRequiredService<Audit.AuditLog>()));
        // NOTE: the health poller is registered AFTER
        // DatabaseStartupService (below) on purpose — hosted services
        // start in registration order, and the first poll must not cache
        // a pre-migration snapshot (observed live as "schema v0").
        serviceCollection.AddHostedService(static provider =>
            new Health.HealthWatchService(
                provider.GetRequiredService<Health.HealthMonitoringService>()));

        // Discord REST (OAuth2 + bot probes). One long-lived HttpClient:
        // the only host is discord.com, endpoints are absolute, and
        // SocketsHttpHandler handles connection pooling + DNS refresh.
        serviceCollection.AddSingleton<IDiscordOAuthService>(static provider =>
            new DiscordOAuthService(
                new HttpClient(),
                provider.GetRequiredService<IPluginConfigProvider>(),
                provider.GetRequiredService<ISecretStore>(),
                provider.GetRequiredService<ILogger<DiscordOAuthService>>()));

        serviceCollection.AddSingleton<IRoleSyncService, RoleSyncService>();

        // linkcode/linkclaim commands (M6.1/#54); handed to the bot
        // service (optional ctor parameter) so M1 tests keep constructing
        // it unchanged.
        serviceCollection.AddSingleton<SsoCommands>();

        // Authentication provider: registered as IAuthenticationProvider so
        // Jellyfin's UserManager picks it up from DI (M2.5, issue #27).
        serviceCollection.AddSingleton<IAuthenticationProvider, DiscoJellyAuthenticationProvider>();

        // Login-button script injection into /web/ pages (M2.7, issue #29).
        // IStartupFilter is the plugin-side door into the ASP.NET pipeline.
        serviceCollection.AddSingleton<IStartupFilter, SsoStartupFilter>();

        // Periodic role reconciliation (M2.6, issue #28, trigger 2).
        serviceCollection.AddHostedService<RoleSyncBackgroundService>();

        // --- M3: Rich Presence (issues #31–#38) --------------------------

        // Pure policy + payload building + artwork (no I/O except the
        // artwork cache, which is pure-memory).
        serviceCollection.AddSingleton<PresenceDecision>();
        serviceCollection.AddSingleton<ArtworkResolver>();
        serviceCollection.AddSingleton<PresenceOAuthStateStore>();

        // Per-user presence opt-in records (SecretStore-backed).
        serviceCollection.AddSingleton<IPresenceLinkStore, PresenceLinkStore>();

        // Bot-embed fallback sink: rides the M1 gateway.
        serviceCollection.AddSingleton<BotPresenceSink>();

        // Headless primary sink (M3.1 GO): its own HttpClient because the
        // sink issues relative paths against discord.com/api.
        serviceCollection.AddSingleton(static provider =>
            new HeadlessSessionSink(
                new HttpClient { BaseAddress = new Uri("https://discord.com/api/v10/") },
                provider.GetRequiredService<IPresenceLinkStore>(),
                provider.GetRequiredService<IPluginConfigProvider>(),
                provider.GetRequiredService<ArtworkResolver>(),
                provider.GetRequiredService<IDiscordOAuthService>(),
                provider.GetRequiredService<ILogger<HeadlessSessionSink>>()));

        // Preference order: headless → bot-embed → null. The selector picks
        // the first available; NullSink is the terminal no-op.
        serviceCollection.AddSingleton(static provider =>
            new SinkSelector(
                provider.GetRequiredService<HeadlessSessionSink>(),
                provider.GetRequiredService<BotPresenceSink>(),
                NullSink.Instance));

        // Playback events → decisions → sink. Hosted so it attaches to
        // ISessionManager for the lifetime of the server.
        serviceCollection.AddSingleton<PlaybackTracker>();
        serviceCollection.AddHostedService(static provider =>
            provider.GetRequiredService<PlaybackTracker>());

        // --- M4: Music in voice (issues #39–#46) --------------------------

        // Voice gateway: shares the M1 socket client (same connection the
        // bot already has) instead of opening a second gateway session.
        serviceCollection.AddSingleton<IVoiceGateway>(static provider =>
            new DiscordVoiceGateway(
                ((DiscordGateway)provider.GetRequiredService<IDiscordGateway>()).SocketClient,
                provider.GetRequiredService<ILogger<DiscordVoiceGateway>>()));

        // Connection manager: one endpoint per guild, idle auto-leave,
        // transparent voice-server reconnects. Options are read from config
        // on every use so dashboard edits apply without a restart.
        serviceCollection.AddSingleton(static provider =>
        {
            var config = provider.GetRequiredService<IPluginConfigProvider>();
            return new VoiceConnectionManager(
                provider.GetRequiredService<IVoiceGateway>(),
                () => new VoiceConnectionManagerOptions
                {
                    VoiceIdleSeconds = Math.Clamp(config.Current.VoiceIdleSeconds, 30, 86_400)
                },
                logger: provider.GetRequiredService<ILogger<VoiceConnectionManager>>());
        });

        // M4 music: queue, library resolver, ffmpeg pipeline, orchestrator,
        // and the slash-command module (#43).
        serviceCollection.AddSingleton<QueueService>();
        serviceCollection.AddSingleton<JellyfinMusicResolver>();
        serviceCollection.AddSingleton<IMusicResolver>(static p => p.GetRequiredService<JellyfinMusicResolver>());
        serviceCollection.AddSingleton(static provider =>
        {
            var config = provider.GetRequiredService<IPluginConfigProvider>();
            return new FfmpegLocator(
                overridePath: config.Current.FfmpegOverridePath,
                exists: null,
                logger: provider.GetRequiredService<ILogger<FfmpegLocator>>());
        });
        serviceCollection.AddSingleton<IFfmpegLocator>(static p => p.GetRequiredService<FfmpegLocator>());
        serviceCollection.AddSingleton<IFfmpegLauncher, FfmpegLauncher>();
        serviceCollection.AddSingleton(static provider => new AudioPipeline(
            provider.GetRequiredService<IFfmpegLocator>(),
            provider.GetRequiredService<IFfmpegLauncher>(),
            provider.GetRequiredService<ILogger<AudioPipeline>>()));
        // M4.7 scrobbling + reverse bridge (#45).
        serviceCollection.AddSingleton(static provider => new ScrobbleReporter(
            provider.GetRequiredService<MediaBrowser.Controller.Session.ISessionManager>(),
            provider.GetRequiredService<MediaBrowser.Controller.Library.IUserManager>(),
            provider.GetRequiredService<IPluginConfigProvider>(),
            provider.GetRequiredService<ILogger<ScrobbleReporter>>()));
        serviceCollection.AddSingleton(static provider => new MusicService(
            provider.GetRequiredService<VoiceConnectionManager>(),
            provider.GetRequiredService<QueueService>(),
            provider.GetRequiredService<IMusicResolver>(),
            provider.GetRequiredService<AudioPipeline>(),
            provider.GetRequiredService<IPluginConfigProvider>(),
            provider.GetRequiredService<ILogger<MusicService>>(),
            provider.GetRequiredService<IVoiceGateway>(),
            provider.GetRequiredService<ScrobbleReporter>()));
        serviceCollection.AddSingleton(static provider => new RemoteControlBridge(
            provider.GetRequiredService<MediaBrowser.Controller.Session.ISessionManager>(),
            provider.GetRequiredService<MusicService>(),
            provider.GetRequiredService<IPluginConfigProvider>(),
            provider.GetRequiredService<ILogger<RemoteControlBridge>>()));
        serviceCollection.AddHostedService(static provider =>
            provider.GetRequiredService<RemoteControlBridge>());
        serviceCollection.AddSingleton(static provider => new MusicCommands(
            provider.GetRequiredService<MusicService>(),
            provider.GetRequiredService<IPluginConfigProvider>(),
            voiceChannelOf: null,
            links: provider.GetRequiredService<ILinkStore>()));

        // M4.6 utility surface (#44): playlists (JSON, M5 SQLite swap point),
        // idle auto-leave ticker, utility commands.
        serviceCollection.AddSingleton(static provider =>
        {
            var paths = provider.GetRequiredService<MediaBrowser.Common.Configuration.IApplicationPaths>();
            var dir = Path.Combine(paths.DataPath, "DiscoJelly");
            return new PlaylistStore(
                Path.Combine(dir, "playlists.json"),
                provider.GetRequiredService<ILogger<PlaylistStore>>());
        });
        serviceCollection.AddSingleton(static provider => new MusicUtilityCommands(
            provider.GetRequiredService<MusicService>(),
            provider.GetRequiredService<PlaylistStore>(),
            provider.GetRequiredService<ILinkStore>(),
            provider.GetRequiredService<IDiscordGateway>(),
            provider.GetRequiredService<IFfmpegLocator>(),
            provider.GetRequiredService<CommandRegistry>()));
        serviceCollection.AddHostedService<VoiceIdleTicker>();

        // M5.1 (#47): plugin database — host-provided SQLite, migrations run
        // once at start via DatabaseStartupService (logged).
        // Path resolution is DEFERRED to first use: Jellyfin 12 builds
        // part of this graph in Program.StartServer before Plugin.Instance
        // exists (M6.7 lesson — the eager read crashed startup).
        serviceCollection.AddSingleton(static provider =>
            new DiscoJellyDatabase(() =>
            {
                if (Plugin.Instance?.DataFolderPath is { } folder)
                {
                    return Path.Combine(folder, "discojelly.db");
                }

                // Same layout as BasePlugin.DataFolderPath
                // ({PluginsPath}/{AssemblyName}) for the rare pre-plugin use.
                var paths = provider.GetRequiredService<
                    MediaBrowser.Common.Configuration.IApplicationPaths>();
                return Path.Combine(
                    paths.DataPath, "plugins",
                    "Jellyfin.Plugin.DiscoJelly", "discojelly.db");
            }));
        serviceCollection.AddSingleton<DiscoJellyMigrator>();
        serviceCollection.AddSingleton(static provider => new Audit.AuditLog(
            provider.GetRequiredService<Data.DiscoJellyDatabase>(),
            provider.GetRequiredService<IPluginConfigProvider>(),
            provider.GetService<TimeProvider>(),
            provider.GetRequiredService<Microsoft.Extensions.Logging.ILogger<Audit.AuditLog>>()));
        serviceCollection.AddHostedService<DatabaseStartupService>();
        serviceCollection.AddHostedService(static provider =>
            new Health.HealthWatchService(
                provider.GetRequiredService<Health.HealthMonitoringService>()));

        // M5 gamification (#50): achievements evaluate on every stats write,
        // so the service is the tracking hook's IAchievementUnlockSink.
        serviceCollection.AddSingleton<AchievementStore>();
        serviceCollection.AddSingleton<IGamificationItemInfo, LibraryItemInfo>();
        serviceCollection.AddSingleton<AchievementAnnouncer>();
        serviceCollection.AddSingleton<AchievementService>();
        serviceCollection.AddSingleton<IAchievementUnlockSink>(
            provider => provider.GetRequiredService<AchievementService>());
        serviceCollection.AddSingleton<IGamificationUsers, LibraryUsers>();
        serviceCollection.AddSingleton<LeaderboardService>();
        serviceCollection.AddSingleton(static provider => new GamificationCommands(
            provider.GetRequiredService<LeaderboardService>(),
            provider.GetRequiredService<PlaybackSessionStore>(),
            provider.GetRequiredService<AchievementService>(),
            provider.GetRequiredService<AchievementStore>(),
            provider.GetRequiredService<IGamificationItemInfo>(),
            provider.GetRequiredService<ILinkStore>(),
            provider.GetRequiredService<IPluginConfigProvider>(),
            limiter: provider.GetRequiredService<RateLimiting.OperationRateLimiter>()));
        serviceCollection.AddSingleton<PlaybackSessionStore>();
        serviceCollection.AddHostedService<PlaybackTrackingService>();

        // NOTE: Controllers are intentionally NOT registered. Jellyfin calls
        // AddControllersAsServices(); a shared singleton controller would
        // race on per-request ControllerContext state. The framework builds
        // one instance per request via ActivatorUtilities, which resolves
        // the constructor dependencies registered above.
    }
}
