using System.ComponentModel.DataAnnotations;
using System.Text.Json;
using Jellyfin.Plugin.DiscoJelly.Configuration;

namespace DiscoJelly.Tests;

/// <summary>
/// Issue #18: feature switches default off, JSON round-trip fidelity,
/// snowflake-safe guild IDs, and IValidatableObject rules.
/// </summary>
public sealed class ConfigurationTests
{
    [Fact]
    public void Defaults_AllFeaturesDisabled_NoSecrets()
    {
        var cfg = new PluginConfiguration();

        Assert.False(cfg.MusicEnabled);
        Assert.False(cfg.PresenceEnabled);
        Assert.False(cfg.SsoEnabled);
        Assert.False(cfg.GamificationEnabled);
        Assert.False(cfg.AccountsEnabled);
        Assert.False(cfg.BotTokenConfigured);
        Assert.Equal(string.Empty, cfg.ApplicationId);
        Assert.Empty(cfg.GuildAllowlist);
        Assert.Equal(CommandScope.GuildOnly, cfg.CommandScope);
        Assert.Equal(1, cfg.ConfigVersion);
    }

    [Fact]
    public void JsonRoundTrip_Defaults_DeepEqual()
    {
        var json = JsonSerializer.Serialize(new PluginConfiguration());
        var back = JsonSerializer.Deserialize<PluginConfiguration>(json);

        Assert.NotNull(back);
        Assert.False(back!.MusicEnabled);
        Assert.False(back.PresenceEnabled);
        Assert.False(back.SsoEnabled);
        Assert.False(back.GamificationEnabled);
        Assert.False(back.AccountsEnabled);
        Assert.False(back.BotTokenConfigured);
        Assert.Empty(back.GuildAllowlist);
        Assert.Equal(CommandScope.GuildOnly, back.CommandScope);
        Assert.Equal(string.Empty, back.ApplicationId);
    }

    [Fact]
    public void JsonRoundTrip_NonDefaults_DeepEqual()
    {
        var cfg = new PluginConfiguration
        {
            MusicEnabled = true,
            PresenceEnabled = true,
            SsoEnabled = true,
            GamificationEnabled = true,
            AccountsEnabled = true,
            BotTokenConfigured = true,
            ApplicationId = "123456789012345678",
            GuildAllowlist = new List<ulong> { 111, 222, 333 },
            CommandScope = CommandScope.Global
        };

        var back = JsonSerializer.Deserialize<PluginConfiguration>(
            JsonSerializer.Serialize(cfg));

        Assert.NotNull(back);
        Assert.True(back!.MusicEnabled);
        Assert.True(back.PresenceEnabled);
        Assert.True(back.SsoEnabled);
        Assert.True(back.GamificationEnabled);
        Assert.True(back.AccountsEnabled);
        Assert.True(back.BotTokenConfigured);
        Assert.Equal("123456789012345678", back.ApplicationId);
        Assert.Equal(new List<ulong> { 111, 222, 333 }, back.GuildAllowlist);
        Assert.Equal(CommandScope.Global, back.CommandScope);
    }

    [Fact]
    public void GuildIds_SerializeAsStrings_PreserveFullPrecision()
    {
        // Beyond 2^53: a numeric JSON round-trip through the browser would
        // corrupt this ID, so it must be a string on the wire.
        const ulong bigId = 12345678901234567890;
        var cfg = new PluginConfiguration
        {
            GuildAllowlist = new List<ulong> { bigId }
        };

        var json = JsonSerializer.Serialize(cfg);

        Assert.Contains("\"12345678901234567890\"", json);

        var back = JsonSerializer.Deserialize<PluginConfiguration>(json);
        Assert.Equal(bigId, back!.GuildAllowlist[0]);
    }

    [Fact]
    public void GuildIds_ReadAcceptsBareNumbersToo()
    {
        // Tolerance: hand-written config files may use numeric IDs.
        var back = JsonSerializer.Deserialize<PluginConfiguration>(
            "{\"GuildAllowlist\":[42,43]}");

        Assert.Equal(new List<ulong> { 42, 43 }, back!.GuildAllowlist);
    }

    [Fact]
    public void Validate_ZeroGuildId_ReportsError()
    {
        var cfg = new PluginConfiguration
        {
            GuildAllowlist = new List<ulong> { 0 }
        };

        var results = cfg.Validate(new ValidationContext(cfg));

        var result = Assert.Single(results);
        Assert.Contains("guild ID", result.ErrorMessage, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void Validate_DuplicateGuildIds_ReportsError()
    {
        var cfg = new PluginConfiguration
        {
            GuildAllowlist = new List<ulong> { 42, 42 }
        };

        var results = cfg.Validate(new ValidationContext(cfg));

        var result = Assert.Single(results);
        Assert.Contains("duplicate", result.ErrorMessage, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void Validate_MalformedApplicationId_ReportsError()
    {
        var cfg = new PluginConfiguration { ApplicationId = "not-a-number!" };

        var results = cfg.Validate(new ValidationContext(cfg));

        var result = Assert.Single(results);
        Assert.Contains("only digits", result.ErrorMessage, StringComparison.Ordinal);
    }

    [Fact]
    public void Validate_EmptyApplicationId_NoError()
    {
        var cfg = new PluginConfiguration { ApplicationId = string.Empty };

        Assert.Empty(cfg.Validate(new ValidationContext(cfg)));
    }

    [Fact]
    public void Validate_ValidConfiguration_NoErrors()
    {
        var cfg = new PluginConfiguration
        {
            ApplicationId = "123456789012345678",
            GuildAllowlist = new List<ulong> { 111, 222 }
        };

        Assert.Empty(cfg.Validate(new ValidationContext(cfg)));
    }
}
