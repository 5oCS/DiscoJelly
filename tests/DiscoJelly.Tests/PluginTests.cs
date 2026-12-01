using System.Reflection;
using Jellyfin.Plugin.DiscoJelly;
using Jellyfin.Plugin.DiscoJelly.Configuration;

namespace DiscoJelly.Tests;

/// <summary>
/// M0 identity + packaging tests. The GUID asserted here is the plugin's
/// permanent identity, recorded in GitHub issue #12 — changing it breaks
/// upgrades for every installed instance.
/// </summary>
public class PluginTests
{
    /// <summary>Permanent plugin identity — recorded in issue #12.</summary>
    private static readonly Guid ExpectedId = Guid.Parse("08c29809-f890-463d-8f6b-bcfc6a8216b3");

    private static Plugin CreatePlugin() => new(new FakeApplicationPaths(), new FakeXmlSerializer());

    [Fact]
    public void Plugin_ExposesExpectedIdentity()
    {
        var plugin = CreatePlugin();

        Assert.Equal(ExpectedId, plugin.Id);
        Assert.Equal("DiscoJelly", plugin.Name);
        Assert.False(string.IsNullOrWhiteSpace(plugin.Description));
    }

    [Fact]
    public void Plugin_GetPages_ReturnsHtmlThenJs()
    {
        var pages = CreatePlugin().GetPages().ToList();

        Assert.Equal(4, pages.Count);

        // Order matters: findBestConfigurationPage falls back to the first
        // candidate, so the HTML page must be registered first.
        Assert.Equal("DiscoJelly", pages[0].Name);
        Assert.EndsWith(".Web.configPage.html", pages[0].EmbeddedResourcePath);

        Assert.Equal("DiscoJelly.js", pages[1].Name);
        Assert.EndsWith(".Web.config.js", pages[1].EmbeddedResourcePath);

        // Issue #37 — user-facing presence link page.
        Assert.Equal("DiscoJellyPresenceLink", pages[2].Name);
        Assert.EndsWith(".Web.presenceLinkPage.html", pages[2].EmbeddedResourcePath);

        // config.js imports the validator through this route; without the
        // registration the import 404s and the controller never binds.
        Assert.Equal("DiscoJelly.validate.js", pages[3].Name);
        Assert.EndsWith(".Web.validateAchievements.js", pages[3].EmbeddedResourcePath);
    }

    [Fact]
    public void Plugin_WebResources_AreEmbedded()
    {
        var names = typeof(Plugin).Assembly.GetManifestResourceNames();

        Assert.Contains(names, n => n.EndsWith(".Web.configPage.html", StringComparison.Ordinal));
        Assert.Contains(names, n => n.EndsWith(".Web.config.js", StringComparison.Ordinal));
        Assert.Contains(names, n => n.EndsWith(".Web.validateAchievements.js", StringComparison.Ordinal));
    }

    [Fact]
    public void PluginServiceRegistrator_IsDiscoverableWithParameterlessCtor()
    {
        var registrator = Activator.CreateInstance<PluginServiceRegistrator>();

        Assert.NotNull(registrator);
        Assert.IsAssignableFrom<MediaBrowser.Controller.Plugins.IPluginServiceRegistrator>(registrator);
    }

    [Fact]
    public void Configuration_DefaultsAreSensibleAndSecretFree()
    {
        var config = new PluginConfiguration();

        Assert.Equal(1, config.ConfigVersion);
        Assert.Equal(string.Empty, config.ApplicationId);
        Assert.False(config.BotTokenConfigured);
        Assert.Empty(config.GuildAllowlist);

        // Every feature ships disabled until its milestone enables it.
        Assert.False(config.SsoEnabled);
        Assert.False(config.PresenceEnabled);
        Assert.False(config.MusicEnabled);
        Assert.False(config.GamificationEnabled);
        Assert.False(config.AccountsEnabled);
    }

    [Fact]
    public void Configuration_ContainsNoSecretValuedProperties()
    {
        // Design review (M0.4 exit criterion): no string property may be named
        // like a credential — tokens live in the SecretStore, never in config.
        var stringProps = typeof(PluginConfiguration)
            .GetProperties(BindingFlags.Public | BindingFlags.Instance)
            .Where(p => p.PropertyType == typeof(string));

        Assert.NotEmpty(stringProps);
        foreach (var prop in stringProps)
        {
            Assert.DoesNotContain(
                "token",
                prop.Name,
                StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain(
                "secret",
                prop.Name,
                StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain(
                "password",
                prop.Name,
                StringComparison.OrdinalIgnoreCase);
        }
    }

    [Fact]
    public void Assembly_CarriesProductMetadata()
    {
        var asm = typeof(Plugin).Assembly;

        // Jellyfin plugin convention: assembly stays Jellyfin.Plugin.<Name>
        // (matches Jellyfin.Plugin.Webhook, etc.) even though the display
        // name is the short "DiscoJelly".
        Assert.Equal("Jellyfin.Plugin.DiscoJelly", asm.GetName().Name);

        var product = asm.GetCustomAttribute<AssemblyProductAttribute>()?.Product;
        var description = asm.GetCustomAttribute<AssemblyDescriptionAttribute>()?.Description;

        Assert.Equal("DiscoJelly", product);
        Assert.False(string.IsNullOrWhiteSpace(description));
    }
}
