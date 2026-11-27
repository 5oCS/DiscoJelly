using Jellyfin.Plugin.DiscoJelly.Api;
using Jellyfin.Plugin.DiscoJelly.Bot;
using Jellyfin.Plugin.DiscoJelly.Commands;
using Jellyfin.Plugin.DiscoJelly.Configuration;
using Jellyfin.Plugin.DiscoJelly.Security;
using MediaBrowser.Controller;
using MediaBrowser.Controller.Plugins;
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
    /// Called by Jellyfin after plugin assembly load. Registers M1
    /// services: encrypted secret store, config provider, command registry,
    /// Discord gateway, and the hosted bot service.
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

        // NOTE: BotApiController is intentionally NOT registered. Jellyfin
        // calls AddControllersAsServices(); a shared singleton controller
        // would race on per-request ControllerContext state. The framework
        // builds one instance per request via ActivatorUtilities, which
        // resolves the constructor dependencies registered above.
    }
}
