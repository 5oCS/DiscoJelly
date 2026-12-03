using Jellyfin.Database.Implementations.Entities;
using Jellyfin.Database.Implementations.Enums;
using Jellyfin.Data;
using Jellyfin.Plugin.DiscoJelly.Bot;
using Jellyfin.Plugin.DiscoJelly.Configuration;
using Jellyfin.Plugin.DiscoJelly.Security;
using Jellyfin.Plugin.DiscoJelly.Sso;
using MediaBrowser.Controller.Library;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;

namespace DiscoJelly.Tests;

/// <summary>Role → permission reconciliation (M2, issue #28).</summary>
public sealed class RoleSyncTests
{
    private const string AdminRole = "100";
    private const string MediaRole = "200";
    private const string LibraryA = "aaaaaaaa-aaaa-aaaa-aaaa-aaaaaaaaaaaa";
    private const string LibraryB = "bbbbbbbb-bbbb-bbbb-bbbb-bbbbbbbbbbbb";

    private static User NewUser(string name = "alice") => new(
        name,
        "Jellyfin.Server.Implementations.Users.DefaultAuthenticationProvider",
        "Jellyfin.Server.Implementations.Users.DefaultPasswordResetProvider");

    private static FakeConfigProvider GatedConfig()
    {
        var config = new FakeConfigProvider();
        config.Config.SsoGuildId = "999888777666555444";
        config.Config.RoleAdminIds.Add(AdminRole);
        config.Config.RoleLibraryMap.Add(new RoleLibraryMapping
        {
            RoleId = MediaRole,
            LibraryIds = { LibraryA, LibraryB }
        });
        return config;
    }

    private static (RoleSyncService Service, IUserManager Users, FakeConfigProvider Config) Create(
        FakeConfigProvider? config = null,
        IReadOnlyList<string>? fetchRoles = null)
    {
        config ??= GatedConfig();
        var discord = Substitute.For<IDiscordOAuthService>();
        if (fetchRoles is not null)
        {
            discord.GetMemberRolesAsync(
                Arg.Any<string>(), Arg.Any<string>(), Arg.Any<string>(), Arg.Any<CancellationToken>())
                .Returns(fetchRoles);
        }

        var secrets = new FakeSecretStore();
        secrets.SetAsync(DiscordBotService.BotTokenSecretName, "bot-token")
            .GetAwaiter().GetResult();
        var users = Substitute.For<IUserManager>();
        var service = new RoleSyncService(
            config, discord, secrets, users, NullLogger<RoleSyncService>.Instance);
        return (service, users, config);
    }

    [Fact]
    public async Task NothingConfigured_ReturnsNull_AndTouchesNothing()
    {
        var config = new FakeConfigProvider(); // no admin, no map, no defaults
        var (service, users, _) = Create(config);

        var result = await service.SyncAsync(NewUser(), "1", knownRoles: new[] { AdminRole });

        Assert.Null(result);
        await users.DidNotReceive().UpdateUserAsync(Arg.Any<User>());
    }

    [Fact]
    public async Task MatchingAdminRole_GrantsAdministrator()
    {
        var (service, users, _) = Create(fetchRoles: new[] { AdminRole });
        var user = NewUser();

        var roles = await service.SyncAsync(user, "1");

        Assert.NotNull(roles);
        Assert.True(user.HasPermission(PermissionKind.IsAdministrator));
        await users.Received(1).UpdateUserAsync(user);
    }

    [Fact]
    public async Task RoleLoss_RevokesAdministrator_WhenRevokeOnRoleLoss()
    {
        var (service, _, _) = Create(fetchRoles: new[] { AdminRole });
        var user = NewUser();
        await service.SyncAsync(user, "1");
        Assert.True(user.HasPermission(PermissionKind.IsAdministrator));

        // Same store/config, but the member no longer holds the role.
        await service.SyncAsync(user, "1", knownRoles: Array.Empty<string>());

        Assert.False(user.HasPermission(PermissionKind.IsAdministrator));
    }

    [Fact]
    public async Task RoleLoss_KeepsAdministrator_WhenRevokeDisabled()
    {
        var (service, _, config) = Create(fetchRoles: new[] { AdminRole });
        config.Config.RevokeOnRoleLoss = false;
        var user = NewUser();
        await service.SyncAsync(user, "1", knownRoles: new[] { AdminRole });

        await service.SyncAsync(user, "1", knownRoles: Array.Empty<string>());

        Assert.True(user.HasPermission(PermissionKind.IsAdministrator));
    }

    [Fact]
    public async Task AdminOnlyManaged_WhenAdminRolesConfigured()
    {
        var config = GatedConfig();
        config.Config.RoleAdminIds.Clear(); // libraries only
        var (service, _, _) = Create(config);
        var user = NewUser();
        user.SetPermission(PermissionKind.IsAdministrator, true); // pre-existing admin

        await service.SyncAsync(user, "1", knownRoles: Array.Empty<string>());

        Assert.True(user.HasPermission(PermissionKind.IsAdministrator)); // untouched
    }

    [Fact]
    public async Task MappedRole_GrantsExactlyTheMappedLibraries()
    {
        var (service, _, _) = Create();
        var user = NewUser();

        await service.SyncAsync(user, "1", knownRoles: new[] { MediaRole });

        Assert.False(user.HasPermission(PermissionKind.EnableAllFolders));
        var granted = user.GetPreferenceValues<string>(PreferenceKind.EnabledFolders)
            .OrderBy(x => x, StringComparer.Ordinal)
            .ToArray();
        Assert.Equal(new[] { LibraryA, LibraryB }, granted);
    }

    [Fact]
    public async Task NoRoleMatch_FallsBackToDefaultLibraryIds()
    {
        var (service, _, config) = Create();
        config.Config.DefaultLibraryIds.Add(LibraryB);
        var user = NewUser();

        await service.SyncAsync(user, "1", knownRoles: new[] { "999999" });

        Assert.Equal(
            new[] { LibraryB },
            user.GetPreferenceValues<string>(PreferenceKind.EnabledFolders));
    }

    [Fact]
    public async Task RoleGatingActive_NoMatch_NoDefaults_DeniesAllLibraries()
    {
        var (service, _, _) = Create();
        var user = NewUser();

        await service.SyncAsync(user, "1", knownRoles: new[] { "999999" });

        Assert.False(user.HasPermission(PermissionKind.EnableAllFolders));
        Assert.Empty(user.GetPreferenceValues<string>(PreferenceKind.EnabledFolders));
    }

    [Fact]
    public async Task BlockedMediaFolders_IsAlwaysCleared()
    {
        var (service, _, _) = Create();
        var user = NewUser();
        user.SetPreference(PreferenceKind.BlockedMediaFolders, new[] { LibraryA });

        await service.SyncAsync(user, "1", knownRoles: new[] { MediaRole });

        Assert.Empty(user.GetPreferenceValues<string>(PreferenceKind.BlockedMediaFolders));
    }

    [Fact]
    public async Task RevokeDisabled_UnionKeepsPreviouslyGrantedLibraries()
    {
        var (service, _, config) = Create(fetchRoles: new[] { MediaRole });
        config.Config.RevokeOnRoleLoss = false;
        var user = NewUser();
        await service.SyncAsync(user, "1", knownRoles: new[] { MediaRole });

        // Role lost: grants must be KEPT (union with current).
        await service.SyncAsync(user, "1", knownRoles: Array.Empty<string>());

        var granted = user.GetPreferenceValues<string>(PreferenceKind.EnabledFolders)
            .OrderBy(x => x, StringComparer.Ordinal)
            .ToArray();
        Assert.Equal(new[] { LibraryA, LibraryB }, granted);
    }

    [Fact]
    public async Task KnownRoles_SkipTheDiscordRoundTrip()
    {
        var config = GatedConfig();
        var discord = Substitute.For<IDiscordOAuthService>();
        var service = new RoleSyncService(
            config,
            discord,
            new FakeSecretStore(),
            Substitute.For<IUserManager>(),
            NullLogger<RoleSyncService>.Instance);

        await service.SyncAsync(NewUser(), "1", knownRoles: new[] { AdminRole });

        await discord.DidNotReceiveWithAnyArgs()
            .GetMemberRolesAsync(default!, default!, default!, default);
    }

    [Fact]
    public async Task MissingBotToken_FailsClosed_ToNoRoles()
    {
        var config = GatedConfig();
        var discord = Substitute.For<IDiscordOAuthService>();
        var service = new RoleSyncService(
            config,
            discord,
            new FakeSecretStore(), // no bot token stored
            Substitute.For<IUserManager>(),
            NullLogger<RoleSyncService>.Instance);
        var user = NewUser();

        var roles = await service.SyncAsync(user, "1"); // no knownRoles -> fetch path

        Assert.NotNull(roles);
        Assert.Empty(roles); // fail closed: no roles, no grants
        Assert.False(user.HasPermission(PermissionKind.IsAdministrator));
        await discord.DidNotReceiveWithAnyArgs()
            .GetMemberRolesAsync(default!, default!, default!, default);
    }

    [Fact]
    public async Task DiscordFailure_FailsClosed_ToNoRoles()
    {
        var config = GatedConfig();
        var discord = Substitute.For<IDiscordOAuthService>();
        discord.GetMemberRolesAsync(
                Arg.Any<string>(), Arg.Any<string>(), Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns<Task<IReadOnlyList<string>>>(_ =>
                throw new DiscordOAuthException("boom"));
        var secrets = new FakeSecretStore();
        await secrets.SetAsync(DiscordBotService.BotTokenSecretName, "bot-token");
        var service = new RoleSyncService(
            config, discord, secrets, Substitute.For<IUserManager>(),
            NullLogger<RoleSyncService>.Instance);

        var roles = await service.SyncAsync(NewUser(), "1");

        Assert.NotNull(roles);
        Assert.Empty(roles);
    }

    // --- GrantAllLibraries (issue #101, C) ---------------------------------

    [Fact]
    public async Task GrantAllLibraries_NoMatchingRoles_SeesEveryLibrary()
    {
        var config = GatedConfig();
        config.Config.GrantAllLibraries = true;
        // Roles match neither the admin role nor the library map row.
        var (service, users, _) = Create(config, fetchRoles: new[] { "555555" });
        var user = NewUser();

        var roles = await service.SyncAsync(user, "1");

        Assert.NotNull(roles);
        Assert.True(user.HasPermission(PermissionKind.EnableAllFolders));
        Assert.Empty(user.GetPreferenceValues<string>(PreferenceKind.BlockedMediaFolders));
        await users.Received(1).UpdateUserAsync(user);
    }

    [Fact]
    public async Task GrantAllLibraries_WithNoOtherConfig_AloneConfiguresGating()
    {
        // The flag by itself must defeat the "nothing to manage" early-out.
        var config = new FakeConfigProvider();
        config.Config.GrantAllLibraries = true;
        var (service, _, _) = Create(config, fetchRoles: Array.Empty<string>());
        var user = NewUser();

        var roles = await service.SyncAsync(user, "1");

        Assert.NotNull(roles);
        Assert.True(user.HasPermission(PermissionKind.EnableAllFolders));
    }

    [Fact]
    public async Task GrantAllLibraries_TurnedOff_RestoresRoleMapBehaviour()
    {
        var config = GatedConfig();
        config.Config.GrantAllLibraries = true;
        var (service, users, _) = Create(config, fetchRoles: new[] { "555555" });
        var user = NewUser();
        await service.SyncAsync(user, "1");
        Assert.True(user.HasPermission(PermissionKind.EnableAllFolders));

        // Flag off + no matching roles: the all-folders grant is revoked
        // (RevokeOnRoleLoss defaults to true).
        config.Config.GrantAllLibraries = false;
        await service.SyncAsync(user, "1", knownRoles: Array.Empty<string>());

        Assert.False(user.HasPermission(PermissionKind.EnableAllFolders));
        await users.Received(2).UpdateUserAsync(user);
    }

    [Fact]
    public async Task RoleMap_LibraryGrant_IsPersisted()
    {
        // Regression: ApplyLibraries returns "entity changed" — the call
        // sites used to invert it, so grants were mutated on the entity
        // but never written back with UpdateUserAsync.
        var (service, users, _) = Create(fetchRoles: new[] { MediaRole });
        var user = NewUser();

        await service.SyncAsync(user, "1");

        Assert.Equal(
            new[] { LibraryA, LibraryB },
            user.GetPreferenceValues<string>(PreferenceKind.EnabledFolders)
                .OrderBy(x => x, StringComparer.OrdinalIgnoreCase));
        await users.Received(1).UpdateUserAsync(user);
    }

    [Fact]
    public async Task RoleLoss_LibraryRevoke_IsPersisted()
    {
        var (service, users, _) = Create(fetchRoles: new[] { MediaRole });
        var user = NewUser();
        await service.SyncAsync(user, "1");

        await service.SyncAsync(user, "1", knownRoles: Array.Empty<string>());

        Assert.Empty(user.GetPreferenceValues<string>(PreferenceKind.EnabledFolders));
        await users.Received(2).UpdateUserAsync(user);
    }
}
