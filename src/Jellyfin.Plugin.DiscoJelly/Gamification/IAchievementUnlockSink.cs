namespace Jellyfin.Plugin.DiscoJelly.Gamification;

/// <summary>
/// One user's aggregate stats after a write (the payload the achievement
/// evaluator consumes — issue #49's "achievement evaluation hook").
/// </summary>
/// <param name="UserId">Jellyfin user.</param>
/// <param name="TotalTicks">Lifetime counted media ticks.</param>
/// <param name="TotalSessions">Lifetime finished sessions.</param>
public sealed record StatsTotals(Guid UserId, long TotalTicks, long TotalSessions);

/// <summary>
/// Achievement evaluation fires after every playback_stats write
/// (PlaybackTrackingService → AchievementService, M5.4/#50).
/// Implementations must never throw into the tracking pipeline — the
/// service catches and logs.
/// </summary>
public interface IAchievementUnlockSink
{
    /// <summary>Evaluate achievements for a user whose stats just changed.</summary>
    /// <param name="totals">Post-write aggregates.</param>
    /// <returns>Awaitable evaluation task.</returns>
    Task OnStatsUpdatedAsync(StatsTotals totals);
}
