namespace Jellyfin.Plugin.DiscoJelly.Configuration;

/// <summary>
/// Per-operation rate-limit override (M6, issue #58). Applied over the
/// limiter's built-in defaults when Operation matches; bounds are
/// validated on save.
/// </summary>
public sealed class RateLimitOverride
{
    /// <summary>Operation name (onboarding_request, link_claim,
    /// password_issue, personal_command, discord_api).</summary>
    public string Operation { get; set; } = string.Empty;

    /// <summary>Max hits per window (1–1000).</summary>
    public int Limit { get; set; }

    /// <summary>Window length in seconds (1–86400).</summary>
    public int WindowSeconds { get; set; }
}
