using System.Collections.Concurrent;
using Jellyfin.Plugin.DiscoJelly.Configuration;

namespace Jellyfin.Plugin.DiscoJelly.Presence;

/// <summary>
/// Resolves poster artwork for a presence activity (M3.5/#35):
/// 1. <c>{PresencePublicUrl}/Items/{id}/Images/Primary</c> — Jellyfin's
///    ImageController.Primary carries no [Authorize], so a public server
///    URL yields a tokenless image Discord can fetch (cited in
///    docs/research/headless-sessions.md);
/// 2. the configured fallback image, when set;
/// 3. null — activities ship without assets rather than a placeholder.
/// Results are cached for 10 minutes per item; loopback/invalid public URLs
/// are rejected at config save (PluginConfiguration.Validate) and again
/// here as defense in depth.
/// </summary>
public sealed class ArtworkResolver
{
    private readonly IPluginConfigProvider _config;
    private readonly ConcurrentDictionary<Guid, (Uri Uri, DateTimeOffset ExpiresAt)> _cache = new();
    private readonly TimeSpan _ttl = TimeSpan.FromMinutes(10);

    /// <summary>
    /// Initializes a new instance of the <see cref="ArtworkResolver"/> class.
    /// </summary>
    /// <param name="config">Config provider.</param>
    public ArtworkResolver(IPluginConfigProvider config)
    {
        _config = config;
    }

    /// <summary>
    /// Resolve artwork for an item id.
    /// </summary>
    /// <param name="itemId">Jellyfin item id.</param>
    /// <param name="now">Current time (injected for tests).</param>
    /// <returns>Poster URL, fallback URL, or null.</returns>
    public Uri? Resolve(Guid itemId, DateTimeOffset now)
    {
        if (itemId == Guid.Empty)
        {
            return null;
        }

        if (_cache.TryGetValue(itemId, out var entry) && entry.ExpiresAt > now)
        {
            return entry.Uri;
        }

        var resolved = ResolveUncached(_config.Current, itemId);
        if (resolved is null)
        {
            return null;
        }

        _cache[itemId] = (resolved, now + _ttl);
        return resolved;
    }

    /// <summary>Drop cached artwork (config changed — URLs may be stale).</summary>
    public void Invalidate() => _cache.Clear();

    /// <summary>
    /// True when <paramref name="url"/> is an absolute http(s) URL that is
    /// not loopback/localhost (M3.5/#35 "cannot fetch artwork from it" gate;
    /// also surfaced by the Status API).
    /// </summary>
    /// <param name="url">Candidate URL (null/empty → false).</param>
    /// <returns>Whether the URL is publicly valid.</returns>
    public static bool IsValidPublicUrl(string? url)
    {
        if (string.IsNullOrWhiteSpace(url) ||
            !Uri.TryCreate(url, UriKind.Absolute, out var uri) ||
            (uri.Scheme != Uri.UriSchemeHttps && uri.Scheme != Uri.UriSchemeHttp))
        {
            return false;
        }

        return !uri.IsLoopback && !IsLoopbackHost(uri.Host);
    }

    private static Uri? ResolveUncached(PluginConfiguration cfg, Guid itemId)
    {
        if (!string.IsNullOrWhiteSpace(cfg.PresencePublicUrl) &&
            Uri.TryCreate(cfg.PresencePublicUrl, UriKind.Absolute, out var baseUri) &&
            !baseUri.IsLoopback &&
            !IsLoopbackHost(baseUri.Host) &&
            (baseUri.Scheme == Uri.UriSchemeHttp || baseUri.Scheme == Uri.UriSchemeHttps))
        {
            var builder = new UriBuilder(baseUri)
            {
                Path = baseUri.AbsolutePath.TrimEnd('/') +
                       $"/Items/{itemId}/Images/Primary",
                Query = "fillHeight=512&quality=90",
            };
            return builder.Uri;
        }

        if (!string.IsNullOrWhiteSpace(cfg.PresenceFallbackImage) &&
            Uri.TryCreate(cfg.PresenceFallbackImage, UriKind.Absolute, out var fallback) &&
            (fallback.Scheme == Uri.UriSchemeHttp || fallback.Scheme == Uri.UriSchemeHttps))
        {
            return fallback;
        }

        return null;
    }

    private static bool IsLoopbackHost(string host)
    {
        return host.Equals("localhost", StringComparison.OrdinalIgnoreCase) ||
               host.Equals("127.0.0.1", StringComparison.OrdinalIgnoreCase) ||
               host.Equals("[::1]", StringComparison.OrdinalIgnoreCase) ||
               host.Equals("::1", StringComparison.OrdinalIgnoreCase);
    }
}
