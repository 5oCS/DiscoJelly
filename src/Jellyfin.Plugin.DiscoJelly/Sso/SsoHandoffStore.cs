using System.Collections.Concurrent;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.DiscoJelly.Sso;

/// <summary>
/// A Jellyfin session established at the OAuth callback and waiting to be
/// handed to exactly one browser (M2, issue #26).
/// </summary>
public sealed record PendingHandoff
{
    /// <summary>One-time handoff nonce (what the page posts back).</summary>
    public required string Nonce { get; init; }

    /// <summary>Access token for the browser to store.</summary>
    public required string AccessToken { get; init; }

    /// <summary>Authenticated Jellyfin user ID.</summary>
    public required Guid UserId { get; init; }

    /// <summary>Display name for the credentials record.</summary>
    public required string Username { get; init; }

    /// <summary>Jellyfin server ID (goes into the credentials record).</summary>
    public required string ServerId { get; init; }

    /// <summary>When the handoff was created.</summary>
    public required DateTimeOffset CreatedAt { get; init; }
}

/// <summary>
/// Short-lived, single-use delivery box for the access token produced by
/// <c>ISessionManager.AuthenticateDirect</c> (M2, issue #26). The token
/// lives only in this server-side store — it is never placed in a
/// redirect URL, a cookie, or a query string; the callback page retrieves
/// it with the nonce and then it is gone.
/// </summary>
public sealed class SsoHandoffStore
{
    /// <summary>Handoffs are valid for two minutes — long enough for the
    /// page to load the web app, never long enough to be useful later.</summary>
    public static readonly TimeSpan Ttl = TimeSpan.FromMinutes(2);

    private readonly ConcurrentDictionary<string, PendingHandoff> _pending = new();
    private readonly TimeProvider _clock;

    /// <summary>Initializes a new instance of the <see cref="SsoHandoffStore"/> class.</summary>
    public SsoHandoffStore(TimeProvider? clock = null)
    {
        _clock = clock ?? TimeProvider.System;
    }

    /// <summary>Number of undelivered handoffs (test/diagnostic aid).</summary>
    public int Count => _pending.Count;

    /// <summary>Stores a handoff and returns its nonce.</summary>
    public string Put(PendingHandoff handoff)
    {
        ArgumentNullException.ThrowIfNull(handoff);
        Prune();
        while (!_pending.TryAdd(handoff.Nonce, handoff))
        {
            handoff = handoff with { Nonce = PkceUtils.GenerateState() };
        }

        return handoff.Nonce;
    }

    /// <summary>
    /// Consumes the handoff for a nonce: removes it atomically and
    /// returns it, or <c>null</c> when unknown, expired, or already taken.
    /// </summary>
    public PendingHandoff? Take(string? nonce)
    {
        if (string.IsNullOrEmpty(nonce))
        {
            return null;
        }

        if (!_pending.TryRemove(nonce, out var handoff))
        {
            return null;
        }

        if (_clock.GetUtcNow() - handoff.CreatedAt > Ttl)
        {
            return null;
        }

        return handoff;
    }

    private void Prune()
    {
        var cutoff = _clock.GetUtcNow() - Ttl;
        foreach (var kv in _pending)
        {
            if (kv.Value.CreatedAt < cutoff)
            {
                _pending.TryRemove(kv.Key, out _);
            }
        }
    }
}
