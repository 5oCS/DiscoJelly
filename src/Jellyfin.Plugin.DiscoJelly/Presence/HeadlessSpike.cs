namespace Jellyfin.Plugin.DiscoJelly.Presence;

/// <summary>
/// Spike outcome gate (M3.1/#31): the headless-sessions endpoint passed the
/// full failure-taxonomy probe on 2026-11-29 (8/8, see
/// tools/spike/headless_probe.py and docs/research/headless-sessions.md).
/// Flip this to false (or extend it with a live probe) if a re-run reports
/// the endpoint missing — the selector then falls back automatically.
/// </summary>
public static class HeadlessSpike
{
    /// <summary>Whether the Social SDK headless flow is a go.</summary>
    public const bool Go = true;
}
