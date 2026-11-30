using Jellyfin.Plugin.DiscoJelly.Gamification;

namespace Jellyfin.Plugin.DiscoJelly.Tests;

/// <summary>
/// M5.2 (#48) — PlaybackTimeCalculator: 10 hand-computed scenarios plus the
/// wall-clock inflation guard. Every expectation below is derived by hand
/// from the rule table in the calculator's doc comment.
/// </summary>
public sealed class PlaybackTimeCalculatorTests
{
    private static readonly TimeSpan StallWindow = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan ResumeWindow = TimeSpan.FromMinutes(5);

    private static long Sec(double seconds) => (long)(seconds * 10_000_000);

    private static TickSample S(double wallSec, double posSec, double speed = 1.0, bool paused = false)
        => new(Sec(posSec), DateTimeOffset.UnixEpoch.AddSeconds(wallSec), speed, paused);

    private static CalcResult Run(params TickSample[] samples)
        => PlaybackTimeCalculator.Calculate(samples, StallWindow, ResumeWindow);

    [Fact]
    public void Scenario1_SimplePlayback_SumsDeltas()
    {
        // 0s→0, 1s→1s, 2s→2s @1x: credits 1s + 1s.
        var result = Run(S(0, 0), S(1, 1), S(2, 2));
        Assert.Equal(Sec(2), result.CountedTicks);
        Assert.Equal(1, result.Segments);
        Assert.Equal(0, result.ClampedSamples);
    }

    [Fact]
    public void Scenario2_PauseGap_NoCreditForPausedWallTime()
    {
        // Plays 1s, pauses 2s (position frozen), resumes, plays 1s more.
        // Credits: 1s (before pause) + 0 (during) + 1s (after) = 2s.
        var result = Run(
            S(0, 0), S(1, 1),
            S(2, 1, paused: true), S(3, 1, paused: true),
            S(4, 1), S(5, 2));
        Assert.Equal(Sec(2), result.CountedTicks);
        Assert.Equal(1, result.Segments);
        Assert.Equal(0, result.ClampedSamples);
    }

    [Fact]
    public void Scenario3_SeekBack_ResetsBaseline_NoCreditForTheJump()
    {
        // 0→1s credited, seek back to 0.5s (no credit), then +1s credited.
        var result = Run(S(0, 0), S(1, 1), S(2, 0.5), S(3, 1.5));
        Assert.Equal(Sec(2), result.CountedTicks);
        Assert.Equal(1, result.Segments);
    }

    [Fact]
    public void Scenario4_Stall_DeadAirEarnsNothing_ButIsNotASegment()
    {
        // 1s credited, then 65 s of zero progress (stall window 30 s), then
        // 1s more. Stall is NOT a resume boundary: segments stay 1.
        var samples = new List<TickSample> { S(0, 0), S(1, 1) };
        for (var wall = 16; wall <= 61; wall += 15)
        {
            samples.Add(S(wall, 1)); // frozen position
        }

        samples.Add(S(67, 2)); // progress resumes
        var result = Run(samples.ToArray());
        Assert.Equal(Sec(2), result.CountedTicks);
        Assert.Equal(1, result.Segments);
        Assert.Equal(0, result.ClampedSamples);
    }

    [Fact]
    public void Scenario5_DoubleSpeed_CountsMediaTicks_NotWallTime()
    {
        // 5 s wall at 2× → 10 s of media counted (speed-independent credit).
        var result = Run(S(0, 0, speed: 2.0), S(5, 10, speed: 2.0));
        Assert.Equal(Sec(10), result.CountedTicks);
        Assert.Equal(0, result.ClampedSamples);
    }

    [Fact]
    public void Scenario6_HalfSpeed_CountsMediaTicks()
    {
        // 10 s wall at 0.5× → 5 s of media counted.
        var result = Run(S(0, 0, speed: 0.5), S(10, 5, speed: 0.5));
        Assert.Equal(Sec(5), result.CountedTicks);
        Assert.Equal(0, result.ClampedSamples);
    }

    [Fact]
    public void Scenario7_ResumeWindowBoundary_StartsNewSegment_NoGapCredit()
    {
        // 1s played, then a 610s gap (past the 5-minute resume window),
        // then 60s of playback: counted 1 + 60 = 61s across 2 segments.
        var result = Run(S(0, 0), S(1, 1), S(611, 1), S(671, 61));
        Assert.Equal(Sec(61), result.CountedTicks);
        Assert.Equal(2, result.Segments);
    }

    [Fact]
    public void Scenario8_JumpClamp_ImpossibleJumpsStopCreditingAfterThree()
    {
        // Four +10s jumps over 1s wall gaps at 1×: expected wall for 10s of
        // media at 1× is 10s > 2×1s → suspicious each time. Streak reaches 3
        // on the third jump → first two credited (bounded inflation, 20s),
        // third and fourth clamped.
        var result = Run(
            S(0, 0), S(1, 10), S(2, 20), S(3, 30), S(4, 40));
        Assert.Equal(Sec(20), result.CountedTicks);
        Assert.Equal(2, result.ClampedSamples);
        Assert.Equal(1, result.Segments);
    }

    [Fact]
    public void Scenario9_IdlePausedTail_TrimsToLastRealProgress()
    {
        // 1s played, then 88s of paused tail (position frozen): counted 1s.
        var samples = new List<TickSample> { S(0, 0), S(1, 1) };
        for (var wall = 16; wall <= 89; wall += 15)
        {
            samples.Add(S(wall, 1, paused: true));
        }

        var result = Run(samples.ToArray());
        Assert.Equal(Sec(1), result.CountedTicks);
        Assert.Equal(1, result.Segments);
    }

    [Fact]
    public void Scenario10_StopMidTrack_CountsExactlyWhatPlayed()
    {
        // Playback stops mid-track at 2s: counted is the exact sum, no
        // finalization rounding or loss.
        var result = Run(S(0, 0), S(1, 1), S(2, 2));
        Assert.Equal(Sec(2), result.CountedTicks);
    }

    [Fact]
    public void WallTimeOnly_NoProgress_NeverInflatesCountedTime()
    {
        // Position never moves while wall time races: counted stays 0 no
        // matter how much wall time passes (within the resume window; past
        // it, segments increase but counted still stays 0).
        var result = Run(S(0, 0), S(1, 0), S(2, 0), S(4, 0), S(10, 0));
        Assert.Equal(0, result.CountedTicks);
        Assert.Equal(1, result.Segments);
    }

    [Fact]
    public void EmptyInput_ReturnsZeroResult()
    {
        var result = Run();
        Assert.Equal(new CalcResult(0, 0, 0), result);
    }

    [Fact]
    public void NegativeWindow_Throws()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            PlaybackTimeCalculator.Calculate(
                new[] { S(0, 0) }, TimeSpan.FromSeconds(-1), ResumeWindow));
    }
}
