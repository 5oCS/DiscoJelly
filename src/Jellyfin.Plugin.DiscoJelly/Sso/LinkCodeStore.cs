using System.Collections.Concurrent;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.DiscoJelly.Sso;

/// <summary>
/// A one-time code minted by the Discord <c>/admin-link</c> command and
/// redeemed in the Jellyfin config page (M2, issues #26/#30).
/// </summary>
public sealed record LinkCode(
    string Code,
    string DiscordId,
    string DiscordUsername,
    DateTimeOffset CreatedAt);

/// <summary>
/// Short-lived, single-use store for account-link codes (M2, #26). In
/// memory by design: codes are worthless without the Discord command that
/// minted them, and they must die with the process that issued them.
/// </summary>
public sealed class LinkCodeStore
{
    /// <summary>Codes are valid for five minutes.</summary>
    public static readonly TimeSpan Ttl = TimeSpan.FromMinutes(5);

    private readonly ConcurrentDictionary<string, LinkCode> _codes = new(StringComparer.Ordinal);
    private readonly TimeProvider _clock;
    private readonly ILogger<LinkCodeStore> _logger;

    /// <summary>Initializes a new instance of the <see cref="LinkCodeStore"/> class.</summary>
    public LinkCodeStore(ILogger<LinkCodeStore> logger, TimeProvider? clock = null)
    {
        ArgumentNullException.ThrowIfNull(logger);
        _logger = logger;
        _clock = clock ?? TimeProvider.System;
    }

    /// <summary>Number of live codes (diagnostic aid).</summary>
    public int Count => _codes.Count;

    /// <summary>Mints a code for a Discord user; returns it.</summary>
    public LinkCode Issue(string discordId, string discordUsername)
    {
        ArgumentException.ThrowIfNullOrEmpty(discordId);
        Prune();

        var code = GenerateCode();
        var entry = new LinkCode(code, discordId, discordUsername, _clock.GetUtcNow());
        while (!_codes.TryAdd(code, entry))
        {
            code = GenerateCode();
            entry = entry with { Code = code };
        }

        return entry;
    }

    /// <summary>
    /// Redeems a code: removes it atomically and returns it, or null when
    /// unknown or expired.
    /// </summary>
    public LinkCode? Redeem(string? code)
    {
        if (string.IsNullOrEmpty(code))
        {
            return null;
        }

        if (!_codes.TryRemove(code, out var entry))
        {
            return null;
        }

        if (_clock.GetUtcNow() - entry.CreatedAt > Ttl)
        {
            _logger.LogWarning("Expired link code presented; rejected.");
            return null;
        }

        return entry;
    }

    private static string GenerateCode()
    {
        // 6 digits: short enough to type, 1e6 space, rate-limited by the
        // Discord command itself (Manage Server required to mint).
        var value = Random.Shared.Next(0, 1_000_000);
        return value.ToString("D6", System.Globalization.CultureInfo.InvariantCulture);
    }

    private void Prune()
    {
        var cutoff = _clock.GetUtcNow() - Ttl;
        foreach (var kv in _codes)
        {
            if (kv.Value.CreatedAt < cutoff)
            {
                _codes.TryRemove(kv.Key, out _);
            }
        }
    }
}
