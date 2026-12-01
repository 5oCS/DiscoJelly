using Jellyfin.Plugin.DiscoJelly.Configuration;
using MediaBrowser.Common.Configuration;
using MediaBrowser.Common.Plugins;
using MediaBrowser.Model.Plugins;
using MediaBrowser.Model.Serialization;

namespace Jellyfin.Plugin.DiscoJelly;

/// <summary>
/// DiscoJelly plugin entry point. Jellyfin discovers this type via <see cref="IPlugin"/>.
/// The Id below is the plugin's permanent identity — never change it once released.
/// </summary>
public class Plugin : BasePlugin<PluginConfiguration>, IHasWebPages
{
    /// <summary>
    /// Gets the singleton instance of the plugin.
    /// </summary>
    public static Plugin? Instance { get; private set; }

    /// <summary>
    /// Initializes a new instance of the <see cref="Plugin"/> class.
    /// </summary>
    /// <param name="applicationPaths">The application paths.</param>
    /// <param name="xmlSerializer">The XML serializer used for configuration persistence.</param>
    public Plugin(IApplicationPaths applicationPaths, IXmlSerializer xmlSerializer)
        : base(applicationPaths, xmlSerializer)
    {
        Instance = this;
    }

    /// <inheritdoc />
    public override string Name => "DiscoJelly";

    /// <inheritdoc />
    public override string Description =>
        "Unified Discord integration: music, rich presence, SSO, gamification.";

    /// <inheritdoc />
    public override Guid Id => Guid.Parse("08c29809-f890-463d-8f6b-bcfc6a8216b3");

    /// <inheritdoc />
    public IEnumerable<PluginPageInfo> GetPages()
    {
        // Order matters: findBestConfigurationPage falls back to the first
        // candidate, so the HTML page must come before the JS resource page.
        yield return new PluginPageInfo
        {
            Name = Name,
            EmbeddedResourcePath = GetType().Namespace + ".Web.configPage.html"
        };

        yield return new PluginPageInfo
        {
            Name = Name + ".js",
            EmbeddedResourcePath = GetType().Namespace + ".Web.config.js"
        };

        // User-facing presence link page (M3.7/#37) — served by
        // GET /web/ConfigurationPage?name=DiscoJellyPresenceLink.
        yield return new PluginPageInfo
        {
            Name = "DiscoJellyPresenceLink",
            EmbeddedResourcePath = GetType().Namespace + ".Web.presenceLinkPage.html"
        };

        // Custom-achievement validator. config.js imports this through the
        // same ConfigurationPage route (a plain relative import would 404 —
        // only registered pages are served) which killed the controller
        // module graph entirely.
        yield return new PluginPageInfo
        {
            Name = Name + ".validate.js",
            EmbeddedResourcePath = GetType().Namespace + ".Web.validateAchievements.js"
        };
    }
}
