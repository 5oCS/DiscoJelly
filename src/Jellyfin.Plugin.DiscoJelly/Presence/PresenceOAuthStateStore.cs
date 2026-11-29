using System.Collections.Concurrent;

namespace Jellyfin.Plugin.DiscoJelly.Presence;

/// <summary>
/// Single-use OAuth state for the presence link flow (M3.7/#37): binds the
/// Discord callback to the Jellyfin user who started it, holds the PKCE
/// verifier, and expires after five minutes. Same single-use/TTL
/// discipline as the M2 <c>OAuthStateStore</c> (rfc6749 §4.1.1 CSRF).
/// </summary>
public sealed class PresenceOAuthStateStore
{
    /// <summary>State lifetime.</summary>
    public static readonly TimeSpan Ttl = TimeSpan.FromMinutes(5);

    private readonly ConcurrentDictionary<string, Entry> _states = new();
    private readonly Func<DateTimeOffset> _now;

    /// <summary>Initializes a new instance of the <see cref="PresenceOAuthStateStore"/> class.</summary>
    public PresenceOAuthStateStore()
        : this(() => DateTimeOffset.UtcNow)
    {
    }

    /// <summary>Test seam: injected clock.</summary>
    internal PresenceOAuthStateStore(Func<DateTimeOffset> now)
    {
        _now = now;
    }

    /// <summary>Create a pending state for a user.</summary>
    /// <param name="state">Opaque state value.</param>
    /// <param name="jellyfinUserId">Owning Jellyfin user.</param>
    /// <param name="codeVerifier">PKCE verifier.</param>
    public void Create(string state, Guid jellyfinUserId, string codeVerifier)
    {
        _states[state] = new Entry(jellyfinUserId, codeVerifier, _now());
    }

    /// <summary>Consume a state exactly once; null when missing, expired or already used.</summary>
    /// <param name="state">State value from the callback query.</param>
    /// <returns>The entry, or null.</returns>
    public (Guid JellyfinUserId, string CodeVerifier)? Consume(string? state)
    {
        if (string.IsNullOrEmpty(state))
        {
            return null;
        }

        if (!_states.TryRemove(state, out var entry))
        {
            return null;
        }

        if (_now() - entry.CreatedAt > Ttl)
        {
            return null;
        }

        return (entry.JellyfinUserId, entry.CodeVerifier);
    }

    private sealed record Entry(Guid JellyfinUserId, string CodeVerifier, DateTimeOffset CreatedAt);
}
