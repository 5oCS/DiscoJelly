using Jellyfin.Database.Implementations.Entities;
using Jellyfin.Database.Implementations.Enums;
using Jellyfin.Data;
using Jellyfin.Data.Enums;
using Jellyfin.Plugin.DiscoJelly.Bot;
using Jellyfin.Plugin.DiscoJelly.Configuration;
using Jellyfin.Plugin.DiscoJelly.Security;
using MediaBrowser.Controller.Library;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.DiscoJelly.Sso;

/// <summary>
/// Role → permission reconciliation (M2, issue #28).
///
/// Semantics (documented behavior contract, docs/research/sso-behavior.md):
/// <list type="bullet">
/// <item>Grants are a pure function of the roles the member holds NOW, so
/// role loss automatically shrinks grants when RevokeOnRoleLoss is true;
/// when false, new grants are unioned with what the user already has.</item>
/// <item>Library access in Jellyfin 12 = <c>EnableAllFolders</c> plus
/// <c>PreferenceKind.EnabledFolders</c>; blocked-list semantics would take
/// priority over enabled-list, so BlockedMediaFolders is always cleared.</item>
/// <item>When no role config exists at all, DefaultLibraryIds still applies
/// (static grant for every SSO user); with role config active and no match,
/// the user gets no libraries — deny by default.</item>
/// <item>Administrator is only managed when RoleAdminIds is configured, so a
/// server that never uses role-based admin is never touched by sync.</item>
/// </list>
/// </summary>
public sealed class RoleSyncService : IRoleSyncService
{
    private readonly IPluginConfigProvider _config;
    private readonly IDiscordOAuthService _discord;
    private readonly ISecretStore _secrets;
    private readonly IUserManager _users;
    private readonly ILogger<RoleSyncService> _logger;

    /// <summary>Initializes a new instance of the <see cref="RoleSyncService"/> class.</summary>
    public RoleSyncService(
        IPluginConfigProvider config,
        IDiscordOAuthService discord,
        ISecretStore secrets,
        IUserManager users,
        ILogger<RoleSyncService> logger)
    {
        ArgumentNullException.ThrowIfNull(config);
        ArgumentNullException.ThrowIfNull(discord);
        ArgumentNullException.ThrowIfNull(secrets);
        ArgumentNullException.ThrowIfNull(users);
        ArgumentNullException.ThrowIfNull(logger);
        _config = config;
        _discord = discord;
        _secrets = secrets;
        _users = users;
        _logger = logger;
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<string>?> SyncAsync(
        User user,
        string discordId,
        IReadOnlyList<string>? knownRoles = null,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(user);
        ArgumentException.ThrowIfNullOrEmpty(discordId);

        var configuration = _config.Current;
        var adminRoles = configuration.RoleAdminIds;
        var libraryMap = configuration.RoleLibraryMap;
        var defaults = configuration.DefaultLibraryIds;

        var gatingConfigured = adminRoles.Count > 0 || libraryMap.Count > 0 ||
                               configuration.GrantAllLibraries;
        if (!gatingConfigured && defaults.Count == 0)
        {
            // Nothing to manage: leave the account exactly as it is.
            return null;
        }

        var roles = knownRoles ?? await FetchRolesAsync(discordId, ct).ConfigureAwait(false);

        var changed = false;

        // --- Administrator ------------------------------------------------
        if (adminRoles.Count > 0)
        {
            var shouldAdmin = roles.Any(r => adminRoles.Contains(r));
            if (!configuration.RevokeOnRoleLoss && !shouldAdmin)
            {
                // RevokeOnRoleLoss=false: losing the role must not strip a
                // grant the user already holds — only add, never remove.
                shouldAdmin = user.HasPermission(PermissionKind.IsAdministrator);
            }

            if (user.HasPermission(PermissionKind.IsAdministrator) != shouldAdmin)
            {
                user.SetPermission(PermissionKind.IsAdministrator, shouldAdmin);
                changed = true;
                _logger.LogInformation(
                    "Role sync: user {User} administrator -> {Value}.",
                    user.Username,
                    shouldAdmin);
            }
        }

        // --- Libraries -----------------------------------------------------
        if (configuration.GrantAllLibraries)
        {
            // Gate-level grant (issue #101): everyone in scope sees every
            // library; role→library matching is bypassed entirely.
            if (ApplyAllLibraries(user))
            {
                changed = true;
            }
        }
        else
        {
            var grantedLibraries = ComputeLibraries(configuration, roles);

            if (configuration.RevokeOnRoleLoss)
            {
                // Pure function of current roles: losing a role drops its grant.
                if (ApplyLibraries(user, grantedLibraries))
                {
                    changed = true;
                }
            }
            else
            {
                // Keep what the user already has; only add.
                var union = new HashSet<string>(grantedLibraries, StringComparer.OrdinalIgnoreCase);
                foreach (var existing in user.GetPreferenceValues<string>(PreferenceKind.EnabledFolders))
                {
                    union.Add(existing);
                }

                if (user.HasPermission(PermissionKind.EnableAllFolders))
                {
                    // Already has everything — nothing to add.
                }
                else if (ApplyLibraries(user, union.ToList()))
                {
                    changed = true;
                }
            }
        }

        if (changed)
        {
            await _users.UpdateUserAsync(user).ConfigureAwait(false);
        }

        return roles;
    }

    /// <summary>Computes the library ID set for a set of roles.</summary>
    internal static List<string> ComputeLibraries(PluginConfiguration configuration, IReadOnlyList<string> roles)
    {
        var granted = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var mapping in configuration.RoleLibraryMap)
        {
            if (roles.Contains(mapping.RoleId))
            {
                foreach (var libraryId in mapping.LibraryIds)
                {
                    granted.Add(libraryId);
                }
            }
        }

        if (granted.Count == 0)
        {
            // No mapped role matched: fall back to the static default list
            // (which may itself be empty = no libraries).
            foreach (var libraryId in configuration.DefaultLibraryIds)
            {
                granted.Add(libraryId);
            }
        }

        return granted.ToList();
    }

    /// <summary>
    /// Grants every library (<c>EnableAllFolders</c>) and clears the
    /// blocked list, which would otherwise take priority over everything
    /// in <c>BaseItem.IsVisible</c>. The explicit enabled-list is left
    /// untouched so turning GrantAllLibraries off restores the previous
    /// per-role state. Returns true when the entity changed.
    /// </summary>
    internal static bool ApplyAllLibraries(User user)
    {
        var changed = false;

        if (!user.HasPermission(PermissionKind.EnableAllFolders))
        {
            user.SetPermission(PermissionKind.EnableAllFolders, true);
            changed = true;
        }

        if (user.GetPreferenceValues<string>(PreferenceKind.BlockedMediaFolders).Length > 0)
        {
            user.SetPreference(PreferenceKind.BlockedMediaFolders, Array.Empty<string>());
            changed = true;
        }

        return changed;
    }

    /// <summary>
    /// Writes the library set onto the user entity. Returns true when the
    /// entity changed.
    /// </summary>
    internal static bool ApplyLibraries(User user, IReadOnlyCollection<string> libraryIds)
    {
        var changed = false;

        // EnableAllFolders=false + explicit enabled list is the only
        // branch where Jellyfin filters by membership (BaseItem.IsVisible).
        if (user.HasPermission(PermissionKind.EnableAllFolders))
        {
            user.SetPermission(PermissionKind.EnableAllFolders, false);
            changed = true;
        }

        var current = user.GetPreferenceValues<string>(PreferenceKind.EnabledFolders)
            .OrderBy(x => x, StringComparer.OrdinalIgnoreCase)
            .ToList();
        var next = libraryIds
            .OrderBy(x => x, StringComparer.OrdinalIgnoreCase)
            .ToList();

        if (!current.SequenceEqual(next, StringComparer.OrdinalIgnoreCase))
        {
            user.SetPreference(PreferenceKind.EnabledFolders, next.ToArray());
            changed = true;
        }

        // Blocked-list takes priority over the enabled-list in
        // BaseItem.IsVisible; an empty list keeps semantics unambiguous.
        if (user.GetPreferenceValues<string>(PreferenceKind.BlockedMediaFolders).Length > 0)
        {
            user.SetPreference(PreferenceKind.BlockedMediaFolders, Array.Empty<string>());
            changed = true;
        }

        return changed;
    }

    private async Task<IReadOnlyList<string>> FetchRolesAsync(string discordId, CancellationToken ct)
    {
        var guildId = _config.Current.SsoGuildId;
        if (string.IsNullOrWhiteSpace(guildId))
        {
            return Array.Empty<string>();
        }

        var botToken = await _secrets.GetAsync(DiscordBotService.BotTokenSecretName, ct).ConfigureAwait(false);
        if (string.IsNullOrWhiteSpace(botToken))
        {
            _logger.LogWarning(
                "Role sync needs the bot token to read guild roles; denying (fail closed).");
            return Array.Empty<string>();
        }

        try
        {
            return await _discord.GetMemberRolesAsync(botToken, guildId, discordId, ct).ConfigureAwait(false);
        }
        catch (DiscordOAuthException ex)
        {
            _logger.LogWarning(ex, "Role sync could not read guild roles; denying (fail closed).");
            return Array.Empty<string>();
        }
    }
}
