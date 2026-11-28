namespace Jellyfin.Plugin.DiscoJelly.Configuration;

/// <summary>
/// What happens when a Discord user completes SSO but has no Jellyfin
/// account yet (M2, issue #26).
/// </summary>
public enum SsoUserPolicy
{
    /// <summary>Deny sign-in; an administrator must create or link the account.</summary>
    LinkOnly = 0,

    /// <summary>Create the Jellyfin account automatically from the Discord profile.</summary>
    AutoCreate = 1
}
