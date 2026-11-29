namespace Jellyfin.Plugin.DiscoJelly.Presence;

/// <summary>
/// No-op sink selected when presence is disabled or no real sink is
/// available (M3.2/#32). Never talks to Discord — it exists so the pipeline
/// can always resolve a sink and tests can assert the disabled path.
/// </summary>
public sealed class NullSink : IPresenceSink
{
    /// <summary>Shared instance.</summary>
    public static readonly NullSink Instance = new();

    /// <inheritdoc />
    public string Name => "null";

    /// <inheritdoc />
    public bool IsAvailable => true;

    /// <inheritdoc />
    public Task StartAsync(PresenceContext ctx, CancellationToken ct = default)
        => Task.CompletedTask;

    /// <inheritdoc />
    public Task UpdateAsync(PresenceState state, CancellationToken ct = default)
        => Task.CompletedTask;

    /// <inheritdoc />
    public Task StopAsync(PresenceContext ctx, bool immediate = false, CancellationToken ct = default)
        => Task.CompletedTask;
}
