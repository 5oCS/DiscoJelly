using Jellyfin.Plugin.DiscoJelly.Configuration;

namespace Jellyfin.Plugin.DiscoJelly.Presence;

/// <summary>
/// Pure presence policy (M3.4/#34): one function, one truth. The tracker,
/// the sinks, and the tests all route through this — nothing else decides
/// whether an activity is published. Order matters and is asserted by the
/// full gate matrix test:
/// feature off → not linked → user opt-out → unknown kind → kind filter →
/// private library → private tag → hidden-from-resume → paused-and-hidden →
/// stopped → publish.
/// </summary>
public sealed class PresenceDecision
{
    private readonly IPluginConfigProvider _config;

    /// <summary>
    /// Initializes a new instance of the <see cref="PresenceDecision"/> class.
    /// </summary>
    /// <param name="config">Live config source.</param>
    public PresenceDecision(IPluginConfigProvider config)
    {
        _config = config;
    }

    /// <summary>Decide what to do with a state for a context.</summary>
    /// <param name="ctx">User + item privacy context.</param>
    /// <param name="state">Playback snapshot.</param>
    /// <param name="cfg">Configuration snapshot (caller passes it so the
    /// evaluation is a pure function and tests need no mocking).</param>
    /// <returns>Action and reason (both Ok/Publish on the happy path).</returns>
    public static (PresenceAction Action, PresenceAction Reason) Evaluate(
        PresenceContext ctx,
        PresenceState state,
        PluginConfiguration cfg)
    {
        if (!cfg.PresenceEnabled)
        {
            return (PresenceAction.Clear, PresenceAction.Disabled);
        }

        if (ctx.DiscordUserId is null)
        {
            return (PresenceAction.Clear, PresenceAction.NotLinked);
        }

        if (ctx.UserOptOut)
        {
            return (PresenceAction.Clear, PresenceAction.UserOptOut);
        }

        // Deny-by-default: an unrecognized kind never publishes, even if the
        // allowlist somehow contains it.
        if (state.Kind == MediaKind.Unknown)
        {
            return (PresenceAction.Clear, PresenceAction.UnknownKind);
        }

        if (!cfg.PresenceKinds.Contains(state.Kind.ToString(), StringComparer.Ordinal))
        {
            return (PresenceAction.Clear, PresenceAction.KindFiltered);
        }

        if (ctx.ItemIsPrivate)
        {
            return (PresenceAction.Clear, PresenceAction.PrivateLibrary);
        }

        if (ctx.HasPrivateTag)
        {
            return (PresenceAction.Clear, PresenceAction.PrivateTag);
        }

        if (ctx.HideFromResume)
        {
            return (PresenceAction.Clear, PresenceAction.HiddenItem);
        }

        if (state.Phase == PresencePhase.Paused && cfg.HideWhilePaused)
        {
            return (PresenceAction.Clear, PresenceAction.PausedHidden);
        }

        if (state.Phase == PresencePhase.Stopped)
        {
            return (PresenceAction.Clear, PresenceAction.Ok);
        }

        return (PresenceAction.Ok, PresenceAction.Ok);
    }

    /// <summary>Live evaluation against the current configuration.</summary>
    /// <param name="ctx">User + item privacy context.</param>
    /// <param name="state">Playback snapshot.</param>
    /// <returns>Action and reason.</returns>
    public (PresenceAction Action, PresenceAction Reason) Evaluate(
        PresenceContext ctx,
        PresenceState state)
    {
        return Evaluate(ctx, state, _config.Current);
    }
}
