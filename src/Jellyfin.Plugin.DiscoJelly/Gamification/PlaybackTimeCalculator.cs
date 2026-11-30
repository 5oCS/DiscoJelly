namespace Jellyfin.Plugin.DiscoJelly.Gamification;

/// <summary>
/// One ordered playback position sample (issue #48).
/// </summary>
/// <param name="PositionTicks">Media position in ticks (1 tick = 100 ns).</param>
/// <param name="WallClock">When the sample was taken.</param>
/// <param name="Speed">Playback speed multiplier (1.0 = normal).</param>
/// <param name="IsPaused">Whether playback was paused at sample time.</param>
public readonly record struct TickSample(
    long PositionTicks,
    DateTimeOffset WallClock,
    double Speed,
    bool IsPaused);

/// <summary>
/// Result of a <see cref="PlaybackTimeCalculator.Calculate"/> pass.
/// </summary>
/// <param name="CountedTicks">Honest counted media time (speed-independent).</param>
/// <param name="Segments">1 + resume-window boundaries crossed.</param>
/// <param name="ClampedSamples">Samples rejected by the wall-clock guard.</param>
public sealed record CalcResult(long CountedTicks, int Segments, long ClampedSamples);

/// <summary>
/// Pure, deterministic watch-time math (issue #48): ordered tick samples in,
/// honest counted media time out. No DB, no clock, no events.
///
/// Rules (each one is covered by a hand-computed test scenario):
///   * paused samples give no credit;
///   * a backward seek (delta &lt; 0) resets the baseline — no credit, no segment;
///   * a wall gap &gt; resumeWindow closes the segment (no credit for the gap);
///   * a zero-progress gap &gt; stallWindow resets the wall baseline so the
///     dead air never inflates or deflates the next credit (stall ≠ segment);
///   * credit is the media-tick delta itself — speed-independent (5 min of
///     wall clock at 2× = 10 min of counted media ticks);
///   * wall-clock guard: a sample implying more than 2× the media advance the
///     current speed allows for its wall gap is "suspicious"; 3 consecutive
///     suspicious samples trip the clamp (no credit, ClampedSamples++). The
///     guard needs 3-sample evidence before intervening, so inflation from
///     impossible jumps is bounded to the first two samples of a burst —
///     documented, tested, and the reason wall time can never inflate the
///     counted total beyond that bound.
/// </summary>
public static class PlaybackTimeCalculator
{
    public static CalcResult Calculate(
        IReadOnlyList<TickSample> samples,
        TimeSpan stallWindow,
        TimeSpan resumeWindow)
    {
        ArgumentNullException.ThrowIfNull(samples);
        if (samples.Count == 0)
        {
            return new CalcResult(0, 0, 0);
        }

        if (stallWindow < TimeSpan.Zero || resumeWindow < TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(stallWindow), "windows must be non-negative");
        }

        var first = samples[0];
        var counted = 0L;
        var clamped = 0L;
        var segments = 1;
        var lastProgressWall = first.WallClock;
        var suspiciousStreak = 0;

        for (var i = 1; i < samples.Count; i++)
        {
            var previous = samples[i - 1];
            var current = samples[i];
            var wallGap = current.WallClock - previous.WallClock;
            var delta = current.PositionTicks - previous.PositionTicks;

            // Rule: gap beyond the resume window starts a new segment and
            // gives no credit for the gap itself.
            if (wallGap > resumeWindow)
            {
                segments++;
                suspiciousStreak = 0;
                lastProgressWall = current.WallClock;
                continue;
            }

            // Rule: paused samples give no credit; the baseline stays so the
            // position delta across the pause remains correct.
            if (current.IsPaused)
            {
                suspiciousStreak = 0;
                continue;
            }

            // Rule: backward seek resets the baseline without credit.
            if (delta < 0)
            {
                suspiciousStreak = 0;
                lastProgressWall = current.WallClock;
                continue;
            }

            // Rule: zero progress for longer than the stall window means dead
            // air — reset the wall baseline so it neither credits nor poisons
            // the next sample's guard. (Counted time is unaffected: zero
            // progress credits zero ticks by construction.)
            if (delta == 0)
            {
                if (current.WallClock - lastProgressWall > stallWindow)
                {
                    lastProgressWall = current.WallClock;
                }

                suspiciousStreak = 0;
                continue;
            }

            lastProgressWall = current.WallClock;

            // Rule: wall-clock guard. expectedWall = how long this media
            // delta should take at the current speed; if it claims more than
            // 2× that in actual wall time, count it as suspicious. Three
            // consecutive suspicious samples trip the clamp.
            var speed = current.Speed > 0 ? current.Speed : 1.0;
            var expectedWallTicks = delta / speed;
            var plausible = wallGap > TimeSpan.Zero
                && expectedWallTicks <= wallGap.Ticks * 2;
            if (!plausible)
            {
                suspiciousStreak++;
                if (suspiciousStreak >= 3)
                {
                    clamped++;
                    continue;
                }
            }
            else
            {
                suspiciousStreak = 0;
            }

            counted += delta;
        }

        return new CalcResult(counted, segments, clamped);
    }
}
