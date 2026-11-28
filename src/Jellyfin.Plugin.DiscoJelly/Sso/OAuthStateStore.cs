using System.Collections.Concurrent;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.DiscoJelly.Sso;

/// <summary>
/// Device context captured when the login page starts an SSO flow, so the
/// callback can attribute the Jellyfin session to the browser that began
/// it (M2, issue #24).
/// </summary>
public sealed record SsoDeviceInfo(
    string App,
    string AppVersion,
    string DeviceId,
    string DeviceName);

/// <summary>
/// One in-flight authorization request (M2, issue #24).
/// </summary>
public sealed record PendingSsoState
{
    public required string State { get; init; }

    public required string CodeVerifier { get; init; }

    public required SsoDeviceInfo Device { get; init; }

    public required DateTimeOffset CreatedAt { get; init; }
}

/// <summary>
/// In-memory, single-use store for SSO <c>state</c> values (M2, issue #24).
/// Entries expire after <see cref="Ttl"/> and are consumed on first
/// validation attempt — an unknown, expired, or replayed state is always
/// rejected. Not persisted: an in-flight flow is worthless across a
/// process restart, and state must never outlive the server that minted it.
/// </summary>
public sealed class OAuthStateStore
{
    /// <summary>How long an unconsumed state remains valid.</summary>
    public static readonly TimeSpan Ttl = TimeSpan.FromMinutes(10);

    private readonly ConcurrentDictionary<string, PendingSsoState> _pending = new();
    private readonly ILogger<OAuthStateStore> _logger;
    private readonly TimeProvider _clock;
    private readonly int _maxEntries;

    /// <summary>
    /// Initializes a new instance of the <see cref="OAuthStateStore"/> class.
    /// </summary>
    public OAuthStateStore(ILogger<OAuthStateStore> logger, TimeProvider? clock = null, int maxEntries = 128)
    {
        ArgumentNullException.ThrowIfNull(logger);
        ArgumentOutOfRangeException.ThrowIfLessThan(maxEntries, 1);
        _logger = logger;
        _clock = clock ?? TimeProvider.System;
        _maxEntries = maxEntries;
    }

    /// <summary>Number of states currently held (test/diagnostic aid).</summary>
    public int Count => _pending.Count;

    /// <summary>
    /// Registers a new state with its PKCE verifier and device context.
    /// Returns the full entry (the caller needs the verifier to build the
    /// challenge; the state is consumed only when the callback arrives).
    /// </summary>
    public PendingSsoState Create(SsoDeviceInfo device)
    {
        ArgumentNullException.ThrowIfNull(device);
        Prune();

        var state = PkceUtils.GenerateState();
        var entry = new PendingSsoState
        {
            State = state,
            CodeVerifier = PkceUtils.GenerateCodeVerifier(),
            Device = device,
            CreatedAt = _clock.GetUtcNow()
        };

        // The dictionary is tiny and pruned constantly; a collision on 256
        // bits of randomness is not worth a retry loop, but a bounded one
        // costs nothing either.
        while (!_pending.TryAdd(state, entry))
        {
            entry = entry with { State = PkceUtils.GenerateState() };
            state = entry.State;
        }

        if (_pending.Count > _maxEntries)
        {
            // Defensive: an attacker could otherwise exhaust memory by
            // opening flows without completing them.
            _logger.LogWarning("SSO state store exceeded {Max} entries; evicting oldest.", _maxEntries);
            foreach (var key in _pending.OrderBy(kv => kv.Value.CreatedAt)
                         .Take(_pending.Count - _maxEntries)
                         .Select(kv => kv.Key)
                         .ToList())
            {
                _pending.TryRemove(key, out _);
            }
        }

        return entry;
    }

    /// <summary>
    /// Validates <paramref name="state"/> and consumes it in one atomic
    /// step. Returns the entry only when the state exists, has not
    /// expired, and has not been used before; otherwise <c>null</c>.
    /// </summary>
    public PendingSsoState? Consume(string? state)
    {
        if (string.IsNullOrEmpty(state))
        {
            return null;
        }

        // TryGetValue first so a wrong-but-present value still burns the
        // entry: whichever of validate/consume wins, the state dies here.
        if (!_pending.TryGetValue(state, out var entry))
        {
            return null;
        }

        if (!_pending.TryRemove(state, out entry))
        {
            // Raced with another request — the other caller owns it.
            return null;
        }

        if (_clock.GetUtcNow() - entry.CreatedAt > Ttl)
        {
            _logger.LogWarning("Expired SSO state presented; rejected.");
            return null;
        }

        return entry;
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
