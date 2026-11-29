namespace Jellyfin.Plugin.DiscoJelly.Presence;

/// <summary>
/// Picks the first available sink from an ordered preference list
/// (M3.2/#32): headless first when the M3.1 spike says GO, then the
/// degraded bot-embed fallback, then <see cref="NullSink"/>. The list is
/// injected so tests can assert preference and fallback order.
/// </summary>
public sealed class SinkSelector
{
    private readonly IReadOnlyList<IPresenceSink> _order;

    /// <summary>
    /// Initializes a new instance of the <see cref="SinkSelector"/> class.
    /// </summary>
    /// <param name="sinks">Sinks in preference order (highest first).</param>
    public SinkSelector(params IPresenceSink[] sinks)
    {
        _order = sinks;
    }

    /// <summary>Ordered names for the admin status line.</summary>
    public IReadOnlyList<string> SinkOrder => _order.Select(s => s.Name).ToList();

    /// <summary>
    /// First available sink, or null when the list is empty. Never returns
    /// NullSink-preferred paths: NullSink.IsAvailable is always true, so an
    /// all-unavailable list still ends at it when it is present.
    /// </summary>
    /// <param name="ctx">User context (reserved for per-user selection).</param>
    /// <returns>The selected sink, or null if none.</returns>
    public IPresenceSink? Select(PresenceContext ctx)
    {
        _ = ctx;
        return _order.FirstOrDefault(s => s.IsAvailable);
    }
}
