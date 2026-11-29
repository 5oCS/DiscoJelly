namespace Jellyfin.Plugin.DiscoJelly.Presence;

/// <summary>
/// Last line of defense for privacy (M3.4/#34): an explicit allowlist of
/// activity payload keys. Whatever the mapper produced, only these keys
/// ever reach Discord — tags, ratings, server names, library names, or any
/// future field that leaks by accident are dropped before the wire.
/// </summary>
public static class PrivacyFilter
{
    /// <summary>
    /// Keys Discord's activity payload may contain for our use case.
    /// </summary>
    public static readonly string[] AllowedKeys =
    {
        "details",
        "state",
        "type",
        "timestamps",
        "assets",
        "status_display_type",
    };

    /// <summary>
    /// Returns a new dictionary containing only allowlisted keys (input is
    /// never mutated; order is preserved).
    /// </summary>
    /// <param name="activity">Mapper output.</param>
    /// <returns>Filtered payload.</returns>
    public static IReadOnlyDictionary<string, object?> Apply(
        IReadOnlyDictionary<string, object?> activity)
    {
        var filtered = new Dictionary<string, object?>(StringComparer.Ordinal);
        foreach (var pair in activity)
        {
            if (Array.IndexOf(AllowedKeys, pair.Key) >= 0)
            {
                filtered[pair.Key] = pair.Value;
            }
        }

        return filtered;
    }
}
