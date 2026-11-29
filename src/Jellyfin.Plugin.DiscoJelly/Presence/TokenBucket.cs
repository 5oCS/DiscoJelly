namespace Jellyfin.Plugin.DiscoJelly.Presence;

/// <summary>
/// Fixed-window token bucket (M3.6/#36): 5 sends per 20-second window per
/// user, per the Discord 429 backoff guidance in the Jellycord research
/// doc. Time is injected so tests advance it deterministically; excess
/// updates coalesce to the newest state and flush when the window refills.
/// </summary>
public sealed class TokenBucket
{
    private readonly int _capacity;
    private readonly TimeSpan _window;
    private readonly Func<DateTimeOffset> _now;

    private DateTimeOffset _windowStart;
    private int _used;

    /// <summary>
    /// Initializes a new instance of the <see cref="TokenBucket"/> class.
    /// </summary>
    /// <param name="capacity">Tokens per window.</param>
    /// <param name="window">Window length.</param>
    /// <param name="now">Time source (injected).</param>
    public TokenBucket(int capacity, TimeSpan window, Func<DateTimeOffset> now)
    {
        _capacity = capacity;
        _window = window;
        _now = now;
        _windowStart = now();
    }

    /// <summary>Try to consume one send slot.</summary>
    /// <returns>True when a slot was available.</returns>
    public bool TryTake()
    {
        var now = _now();
        if (now - _windowStart >= _window)
        {
            _windowStart = now;
            _used = 0;
        }

        if (_used >= _capacity)
        {
            return false;
        }

        _used++;
        return true;
    }
}
