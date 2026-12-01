using System.Collections.Concurrent;
using Jellyfin.Plugin.DiscoJelly.Configuration;

namespace Jellyfin.Plugin.DiscoJelly.RateLimiting;

/// <summary>
/// Sliding-window rate limiter keyed by (operation, subject) (M6.5,
/// issue #58). In-memory by design — DiscoJelly runs on a single Jellyfin
/// node, so distributed coordination is out of scope (documented
/// limitation for HA deployments).
///
/// Defaults: onboarding_request 5/h per Discord user, link_claim 3/10 min
/// per Discord user, password_issue 5/h per Jellyfin user; every operation
/// is overridable through config with bounds validation. A separate
/// concurrency gate (<see cref="TryEnterApi"/>/<see cref="ExitApi"/>)
/// bounds in-flight Discord REST fan-out.
/// </summary>
public sealed class OperationRateLimiter
{
    private static readonly IReadOnlyDictionary<string, (int Limit, TimeSpan Window)>
        Defaults = new Dictionary<string, (int, TimeSpan)>
        {
            ["onboarding_request"] = (5, TimeSpan.FromHours(1)),
            ["link_claim"] = (3, TimeSpan.FromMinutes(10)),
            ["password_issue"] = (5, TimeSpan.FromHours(1)),
            ["personal_command"] = (1, TimeSpan.FromSeconds(5)),
            ["discord_api"] = (30, TimeSpan.FromSeconds(10))
        };

    private readonly IPluginConfigProvider? _config;
    private readonly TimeProvider _clock;
    private readonly ConcurrentDictionary<string, List<long>> _hits = new();
    private readonly SemaphoreSlim _apiSlots;

    /// <summary>Initializes a new instance of the <see cref="OperationRateLimiter"/> class.</summary>
    public OperationRateLimiter(
        IPluginConfigProvider? config = null,
        TimeProvider? clock = null)
    {
        _config = config;
        _clock = clock ?? TimeProvider.System;
        _apiSlots = new SemaphoreSlim(
            config?.Current.DiscordApiMaxConcurrency ?? 4,
            config?.Current.DiscordApiMaxConcurrency ?? 4);
    }

    /// <summary>
    /// Attempts to consume one slot for the (operation, subject) pair.
    /// Returns whether it is allowed and, when blocked, how long until
    /// the oldest hit expires.
    /// </summary>
    /// <param name="operation">Operation name (see defaults).</param>
    /// <param name="subject">Whom the limit applies to (user id).</param>
    /// <returns>Allowed flag and retry-after hint.</returns>
    public (bool Allowed, TimeSpan RetryAfter) TryAcquire(
        string operation, string subject)
    {
        ArgumentException.ThrowIfNullOrEmpty(operation);
        ArgumentException.ThrowIfNullOrEmpty(subject);

        var (limit, window) = Resolve(operation);
        var key = operation + ":" + subject;
        var now = _clock.GetUtcNow().ToUnixTimeSeconds();
        var windowSeconds = (long)window.TotalSeconds;

        var hits = _hits.GetOrAdd(key, _ => new List<long>());
        lock (hits)
        {
            hits.RemoveAll(t => t <= now - windowSeconds);
            if (hits.Count >= limit)
            {
                var retryAfter = hits.Count > 0
                    ? TimeSpan.FromSeconds(Math.Max(1, hits[0] + windowSeconds - now))
                    : window;
                return (false, retryAfter);
            }

            hits.Add(now);
            return (true, TimeSpan.Zero);
        }
    }

    /// <summary>
    /// Global in-flight guard for Discord REST fan-out: acquires a slot
    /// without waiting (false = at capacity, caller backs off).
    /// </summary>
    /// <returns>Whether a slot was taken.</returns>
    public bool TryEnterApi() => _apiSlots.Wait(0);

    /// <summary>
    /// Bounded-wait variant for callers that may queue briefly behind a
    /// fan-out (false = still no slot after the timeout).
    /// </summary>
    /// <param name="millisecondsTimeout">How long to wait.</param>
    /// <returns>Whether a slot was taken.</returns>
    public bool TryEnterApi(int millisecondsTimeout) =>
        _apiSlots.Wait(millisecondsTimeout);

    /// <summary>
    /// Releases a slot taken by <see cref="TryEnterApi"/>. Safe to call
    /// when nothing was taken would overflow the semaphore, so callers
    /// must pair it 1:1 with a successful TryEnterApi.
    /// </summary>
    public void ExitApi() => _apiSlots.Release();

    private (int Limit, TimeSpan Window) Resolve(string operation)
    {
        var overrides = _config?.Current.RateLimits;
        if (overrides is not null)
        {
            foreach (var entry in overrides)
            {
                if (string.Equals(
                        entry.Operation, operation, StringComparison.OrdinalIgnoreCase))
                {
                    return (entry.Limit, TimeSpan.FromSeconds(entry.WindowSeconds));
                }
            }
        }

        return Defaults.TryGetValue(operation, out var fallback)
            ? fallback
            : (10, TimeSpan.FromSeconds(10));
    }
}
