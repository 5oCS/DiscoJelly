namespace Jellyfin.Plugin.DiscoJelly.Presence;

/// <summary>
/// Decision reasons (M3.4/#34). <see cref="Ok"/> publishes; everything else
/// skips. The admin status line surfaces the most recent reason per user so
/// "why is nothing showing" is answerable without a debugger.
/// </summary>
public enum PresenceAction
{
    /// <summary>Publish the activity.</summary>
    Ok,

    /// <summary>Feature switch off in config.</summary>
    Disabled,

    /// <summary>User's Jellyfin account is not linked to Discord presence.</summary>
    NotLinked,

    /// <summary>User appears in the opt-out list.</summary>
    UserOptOut,

    /// <summary>Media kind not in the configured allowlist.</summary>
    KindFiltered,

    /// <summary>Item kind is unrecognized (deny-by-default).</summary>
    UnknownKind,

    /// <summary>Item lives in a hidden/private library.</summary>
    PrivateLibrary,

    /// <summary>Item carries a configured private tag (e.g. "hidden").</summary>
    PrivateTag,

    /// <summary>Item is hidden from resume / virtual — never advertised.</summary>
    HiddenItem,

    /// <summary>Paused and the config says hide while paused.</summary>
    PausedHidden,

    /// <summary>Clear the activity (stopped, or a gate flipped after publish).</summary>
    Clear,
}
