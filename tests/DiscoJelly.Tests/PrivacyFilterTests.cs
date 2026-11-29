using System.Text.Json;
using Jellyfin.Plugin.DiscoJelly.Presence;

namespace DiscoJelly.Tests;

/// <summary>
/// Last-line privacy guarantee: the emitted payload contains exactly the
/// allowlisted Discord activity keys and nothing else (#34).
/// </summary>
public sealed class PrivacyFilterTests
{
    [Fact]
    public void AllowedKeys_MatchDiscordActivityShape()
    {
        Assert.Equal(
            new[] { "details", "state", "type", "timestamps", "assets", "status_display_type" },
            PrivacyFilter.AllowedKeys);
    }

    [Fact]
    public void Apply_DropsUnlistedKeys()
    {
        var payload = new Dictionary<string, object?>(StringComparer.Ordinal)
        {
            ["details"] = "Movie",
            ["server_name"] = "my jellyfin",
            ["tags"] = new[] { "hidden" },
            ["buttons"] = new { label = "x", url = "y" },
            ["user"] = new { id = "u", email = "a@b.c" },
        };

        var filtered = PrivacyFilter.Apply(payload);

        Assert.Equal(new[] { "details" }, filtered.Keys.ToArray());
        Assert.Equal("Movie", filtered["details"]);
    }

    [Fact]
    public void Apply_KeepsTheFullAllowlist()
    {
        var payload = new Dictionary<string, object?>(StringComparer.Ordinal)
        {
            ["details"] = "d",
            ["state"] = "s",
            ["type"] = 3,
            ["timestamps"] = new Dictionary<string, object?> { ["start"] = 1L },
            ["assets"] = new Dictionary<string, object?> { ["large_image"] = "u" },
            ["status_display_type"] = 2,
        };

        var filtered = PrivacyFilter.Apply(payload);

        Assert.Equal(PrivacyFilter.AllowedKeys.OrderBy(k => k, StringComparer.Ordinal),
            filtered.Keys.OrderBy(k => k, StringComparer.Ordinal));
    }

    [Fact]
    public void Apply_DoesNotMutateInput()
    {
        var payload = new Dictionary<string, object?>(StringComparer.Ordinal)
        {
            ["details"] = "d",
            ["leak"] = "x",
        };

        _ = PrivacyFilter.Apply(payload);

        Assert.True(payload.ContainsKey("leak"));
    }

    [Fact]
    public void Serialize_ProducesJsonWithoutLeakKeys()
    {
        var payload = new Dictionary<string, object?>(StringComparer.Ordinal)
        {
            ["details"] = "d",
            ["library"] = "secret-library",
        };

        var json = PresenceMapper.Serialize(PrivacyFilter.Apply(payload));

        using var doc = JsonDocument.Parse(json);
        var keys = doc.RootElement.EnumerateObject().Select(p => p.Name).ToArray();
        Assert.Equal(new[] { "details" }, keys);
        Assert.DoesNotContain("secret-library", json, StringComparison.Ordinal);
    }
}
