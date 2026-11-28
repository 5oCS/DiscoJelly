using System.Security.Claims;
using System.Text.RegularExpressions;
using Jellyfin.Database.Implementations.Entities;
using Jellyfin.Plugin.DiscoJelly.Authentication;
using Jellyfin.Plugin.DiscoJelly.Configuration;
using Jellyfin.Plugin.DiscoJelly.Sso;
using MediaBrowser.Controller.Authentication;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.Session;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;

namespace DiscoJelly.Tests;

/// <summary>SSO browser flow endpoints (M2, issue #26 + #30 link endpoint).</summary>
public sealed class DiscordAuthControllerTests
{
    private const string DiscordUserId = "424242424242424242";

    private sealed class Harness
    {
        public FakeConfigProvider Config { get; } = new();
        public FakeSecretStore Secrets { get; } = new();
        public OAuthStateStore States { get; } = new(NullLogger<OAuthStateStore>.Instance);
        public SsoHandoffStore Handoffs { get; } = new();
        public LinkCodeStore LinkCodes { get; } = new(NullLogger<LinkCodeStore>.Instance);
        public ILinkStore Links { get; } = Substitute.For<ILinkStore>();
        public IDiscordOAuthService Discord { get; } = Substitute.For<IDiscordOAuthService>();
        public ISessionManager Sessions { get; } = Substitute.For<ISessionManager>();
        public IUserManager Users { get; } = Substitute.For<IUserManager>();
        public IRoleSyncService RoleSync { get; } = Substitute.For<IRoleSyncService>();
        public DiscordAuthController Controller { get; }

        public Harness()
        {
            Controller = new DiscordAuthController(
                States, Discord, Handoffs, Links, LinkCodes, Secrets, Config,
                Sessions, Users, RoleSync,
                NullLogger<DiscordAuthController>.Instance)
            {
                ControllerContext = new ControllerContext
                {
                    HttpContext = new DefaultHttpContext()
                }
            };
            Controller.HttpContext.Request.Scheme = "https";
            Controller.HttpContext.Request.Host = new HostString("jellyfin.example");
        }

        /// <summary>Configures a fully working happy-path Discord side.</summary>
        public void ConfigureHappyDiscord(
            string? email = "user@example.com",
            bool verified = true,
            string username = "alice",
            IReadOnlyList<string>? roles = null)
        {
            Config.Config.ApplicationId = "111222333444555666";
            Discord.BuildAuthorizeUrl(
                    Arg.Any<string>(), Arg.Any<string>(), Arg.Any<string>(), Arg.Any<IReadOnlyList<string>>())
                .Returns(callInfo => "https://discord.com/oauth2/authorize"
                    + "?state=" + callInfo.ArgAt<string>(0)
                    + "&code_challenge=" + callInfo.ArgAt<string>(1)
                    + "&code_challenge_method=S256"
                    + "&redirect_uri=" + Uri.EscapeDataString(callInfo.ArgAt<string>(2)));
            Discord.ExchangeCodeAsync(
                    Arg.Any<string>(), Arg.Any<string>(), Arg.Any<string>(), Arg.Any<CancellationToken>())
                .Returns(new DiscordTokenResponse { AccessToken = "oauth-token" });
            Discord.GetUserAsync(Arg.Any<string>(), Arg.Any<CancellationToken>())
                .Returns(new DiscordUser
                {
                    Id = DiscordUserId,
                    Username = username,
                    Email = email,
                    Verified = verified
                });
            if (roles is not null)
            {
                Discord.GetMemberRolesAsync(
                        Arg.Any<string>(), Arg.Any<string>(), Arg.Any<string>(), Arg.Any<CancellationToken>())
                    .Returns(roles);
            }

            Sessions.AuthenticateDirect(Arg.Any<AuthenticationRequest>())
                .Returns(new AuthenticationResult
                {
                    AccessToken = "jellyfin-token",
                    ServerId = "server-1"
                });
        }

        public PendingSsoState BeginFlow()
        {
            Config.Config.SsoEnabled = true;
            return States.Create(new SsoDeviceInfo("Jellyfin Web", "12.0.0.0", "dev-1", "Browser"));
        }
    }

    private static string HtmlOf(IActionResult result)
    {
        var content = Assert.IsType<ContentResult>(result);
        Assert.Equal("text/html; charset=utf-8", content.ContentType);
        return content.Content ?? string.Empty;
    }

    // --- Start -----------------------------------------------------------

    [Fact]
    public void Start_Disabled_Returns403()
    {
        var h = new Harness();

        var result = h.Controller.Start(
            new DiscordAuthController.StartRequest("a", "1", "d", "n"), CancellationToken.None);

        var obj = Assert.IsType<ObjectResult>(result.Result);
        Assert.Equal(StatusCodes.Status403Forbidden, obj.StatusCode);
    }

    [Fact]
    public void Start_MissingClientId_Returns503()
    {
        var h = new Harness();
        h.Config.Config.SsoEnabled = true;

        var result = h.Controller.Start(
            new DiscordAuthController.StartRequest("a", "1", "d", "n"), CancellationToken.None);

        var obj = Assert.IsType<ObjectResult>(result.Result);
        Assert.Equal(StatusCodes.Status503ServiceUnavailable, obj.StatusCode);
    }

    [Fact]
    public void Start_HappyPath_ReturnsAuthorizeUrl_AndStoresState()
    {
        var h = new Harness();
        h.ConfigureHappyDiscord();
        h.Config.Config.SsoEnabled = true;

        var result = h.Controller.Start(
            new DiscordAuthController.StartRequest("Jellyfin Web", "12.0.0.0", "dev-1", "Browser"),
            CancellationToken.None);

        var payload = Assert.IsType<DiscordAuthController.StartResponse>(result.Value);
        Assert.StartsWith("https://discord.com/oauth2/authorize", payload.AuthorizeUrl, StringComparison.Ordinal);
        Assert.Contains("code_challenge_method=S256", payload.AuthorizeUrl, StringComparison.Ordinal);
        Assert.Contains("redirect_uri=https%3A%2F%2Fjellyfin.example%2FDiscordAuth%2FCallback", payload.AuthorizeUrl, StringComparison.Ordinal);
        Assert.Equal(1, h.States.Count);
    }

    // --- Callback --------------------------------------------------------

    [Fact]
    public async Task Callback_UnknownState_Returns400Html_NoEcho()
    {
        var h = new Harness();
        h.ConfigureHappyDiscord();
        h.Config.Config.SsoEnabled = true;

        var result = await h.Controller.Callback(
            "code", "attacker-state-value", null, CancellationToken.None);

        var content = Assert.IsType<ContentResult>(result);
        Assert.Equal(400, content.StatusCode);
        var html = content.Content ?? string.Empty;
        Assert.Contains("invalid or has expired", html, StringComparison.Ordinal);
        Assert.DoesNotContain("attacker-state-value", html, StringComparison.Ordinal);
        await h.Discord.DidNotReceiveWithAnyArgs()
            .ExchangeCodeAsync(default!, default!, default!, default);
    }

    [Fact]
    public async Task Callback_WrongIssuer_ReturnsError()
    {
        var h = new Harness();
        h.ConfigureHappyDiscord();
        h.BeginFlow();

        var result = await h.Controller.Callback(
            "code", "anything", "https://evil.example", CancellationToken.None);

        Assert.Contains("validation", HtmlOf(result), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Callback_Disabled_ReturnsErrorPage()
    {
        var h = new Harness();

        var result = await h.Controller.Callback("c", "s", null, CancellationToken.None);

        Assert.Contains("disabled", HtmlOf(result), StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task Callback_UnverifiedEmail_Denied_BeforeAnySession()
    {
        var h = new Harness();
        h.ConfigureHappyDiscord(email: "user@example.com", verified: false);
        var entry = h.BeginFlow();

        var result = await h.Controller.Callback("code", entry.State, null, CancellationToken.None);

        Assert.Contains("not verified", HtmlOf(result), StringComparison.Ordinal);
        await h.Sessions.DidNotReceiveWithAnyArgs().AuthenticateDirect(default!);
        Assert.Equal(0, h.Handoffs.Count);
    }

    [Fact]
    public async Task Callback_LinkOnly_UnlinkedUser_Denied()
    {
        var h = new Harness();
        h.ConfigureHappyDiscord();
        h.Config.Config.SsoUserPolicy = SsoUserPolicy.LinkOnly;
        h.Links.FindByDiscordUserAsync(DiscordUserId, Arg.Any<CancellationToken>())
            .Returns((LinkEntry?)null);
        var entry = h.BeginFlow();

        var result = await h.Controller.Callback("code", entry.State, null, CancellationToken.None);

        Assert.Contains("not linked", HtmlOf(result), StringComparison.OrdinalIgnoreCase);
        await h.Users.DidNotReceiveWithAnyArgs().CreateUserAsync(default!);
    }

    [Fact]
    public async Task Callback_AutoCreate_CreatesUser_SetsUpSession_AndStoresHandoff()
    {
        var h = new Harness();
        h.ConfigureHappyDiscord(username: "alice");
        h.Config.Config.SsoUserPolicy = SsoUserPolicy.AutoCreate;
        h.Links.FindByDiscordUserAsync(DiscordUserId, Arg.Any<CancellationToken>())
            .Returns((LinkEntry?)null);
        var created = new User(
            "alice",
            "Jellyfin.Server.Implementations.Users.DefaultAuthenticationProvider",
            "Jellyfin.Server.Implementations.Users.DefaultPasswordResetProvider");
        h.Users.CreateUserAsync("alice").Returns(created);
        h.Users.GetUserByName("alice").Returns((User?)null);
        var entry = h.BeginFlow();

        var result = await h.Controller.Callback("code", entry.State, null, CancellationToken.None);

        var html = HtmlOf(result);
        Assert.Contains("/DiscordAuth/Handoff", html, StringComparison.Ordinal);
        Assert.Contains("/web/index.html", html, StringComparison.Ordinal);
        await h.Users.Received(1).CreateUserAsync("alice");
        await h.Links.Received(1).LinkAsync(
            created.Id, DiscordUserId, "alice", Arg.Any<string?>(), Arg.Any<CancellationToken>());
        await h.Sessions.Received(1).AuthenticateDirect(Arg.Any<AuthenticationRequest>());
        Assert.Equal(1, h.Handoffs.Count);
    }

    [Fact]
    public async Task Callback_AutoCreate_UsernameCollision_Denies_NeverHijacks()
    {
        var h = new Harness();
        h.ConfigureHappyDiscord(username: "alice");
        h.Config.Config.SsoUserPolicy = SsoUserPolicy.AutoCreate;
        h.Links.FindByDiscordUserAsync(DiscordUserId, Arg.Any<CancellationToken>())
            .Returns((LinkEntry?)null);
        var existing = new User(
            "alice",
            "Some.Other.Provider",
            "Some.Reset.Provider");
        h.Users.GetUserByName("alice").Returns(existing);
        var entry = h.BeginFlow();

        var result = await h.Controller.Callback("code", entry.State, null, CancellationToken.None);

        Assert.Contains("already exists", HtmlOf(result), StringComparison.Ordinal);
        await h.Users.DidNotReceiveWithAnyArgs().CreateUserAsync(default!);
        await h.Sessions.DidNotReceiveWithAnyArgs().AuthenticateDirect(default!);
    }

    [Fact]
    public async Task Callback_LinkedUser_SsoOnly_TakesOverProvider_AndRecordsBaseline()
    {
        var h = new Harness();
        h.ConfigureHappyDiscord();
        var jellyfinId = Guid.NewGuid();
        var user = new User(
            "alice",
            "Jellyfin.Server.Implementations.Users.DefaultAuthenticationProvider",
            "Jellyfin.Server.Implementations.Users.DefaultPasswordResetProvider");
        h.Links.FindByDiscordUserAsync(DiscordUserId, Arg.Any<CancellationToken>())
            .Returns(new LinkEntry
            {
                JellyfinUserId = jellyfinId,
                DiscordId = DiscordUserId,
                DiscordUsername = "alice",
                OriginalProviderId = null,
                LinkedAt = DateTimeOffset.UtcNow
            });
        h.Users.GetUserById(jellyfinId).Returns(user);
        h.Config.Config.SsoOnlyForLinked = true;
        var entry = h.BeginFlow();

        var result = await h.Controller.Callback("code", entry.State, null, CancellationToken.None);

        HtmlOf(result); // 200 flow completes
        Assert.Equal(DiscoJellyAuthenticationProvider.ProviderId, user.AuthenticationProviderId);
        await h.Users.Received(1).UpdateUserAsync(user);
        await h.Links.Received().LinkAsync(
            user.Id, DiscordUserId, "alice",
            Arg.Is<string?>(s => s == "Jellyfin.Server.Implementations.Users.DefaultAuthenticationProvider"),
            Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Callback_GuildGate_NonMember_Denied()
    {
        var h = new Harness();
        h.ConfigureHappyDiscord();
        h.Config.Config.SsoGuildId = "999888777666555444";
        await h.Secrets.SetAsync("bot-token", "bot-token");
        h.Discord.GetMemberRolesAsync(
                Arg.Any<string>(), Arg.Any<string>(), Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns<Task<IReadOnlyList<string>>>(_ => throw new DiscordOAuthException("nope")
            {
                StatusCode = 404
            });
        var entry = h.BeginFlow();

        var result = await h.Controller.Callback("code", entry.State, null, CancellationToken.None);

        Assert.Contains("not a member", HtmlOf(result), StringComparison.Ordinal);
        await h.Sessions.DidNotReceiveWithAnyArgs().AuthenticateDirect(default!);
    }

    [Fact]
    public async Task Callback_RoleGate_NoMatch_NoDefaults_Denied()
    {
        var h = new Harness();
        h.ConfigureHappyDiscord(roles: new[] { "555555" });
        h.Config.Config.SsoGuildId = "999888777666555444";
        h.Config.Config.RoleAdminIds.Add("100");
        await h.Secrets.SetAsync("bot-token", "bot-token");
        var entry = h.BeginFlow();

        var result = await h.Controller.Callback("code", entry.State, null, CancellationToken.None);

        Assert.Contains("do not grant access", HtmlOf(result), StringComparison.Ordinal);
        await h.Sessions.DidNotReceiveWithAnyArgs().AuthenticateDirect(default!);
    }

    [Fact]
    public async Task Callback_GuildGate_NoBotToken_Misconfiguration_Denied()
    {
        var h = new Harness();
        h.ConfigureHappyDiscord();
        h.Config.Config.SsoGuildId = "999888777666555444";
        var entry = h.BeginFlow();

        var result = await h.Controller.Callback("code", entry.State, null, CancellationToken.None);

        Assert.Contains("bot token", HtmlOf(result), StringComparison.OrdinalIgnoreCase);
        await h.Sessions.DidNotReceiveWithAnyArgs().AuthenticateDirect(default!);
    }

    [Fact]
    public async Task Callback_ReplayedState_SecondAttemptFails()
    {
        var h = new Harness();
        h.ConfigureHappyDiscord();
        h.Config.Config.SsoUserPolicy = SsoUserPolicy.AutoCreate;
        h.Links.FindByDiscordUserAsync(DiscordUserId, Arg.Any<CancellationToken>())
            .Returns((LinkEntry?)null);
        h.Users.CreateUserAsync("alice").Returns(new User(
            "alice", "P", "R"));
        h.Users.GetUserByName("alice").Returns((User?)null);
        var entry = h.BeginFlow();

        var first = await h.Controller.Callback("code", entry.State, null, CancellationToken.None);
        var second = await h.Controller.Callback("code", entry.State, null, CancellationToken.None);

        Assert.Contains("/DiscordAuth/Handoff", HtmlOf(first), StringComparison.Ordinal);
        Assert.Contains("invalid or has expired", HtmlOf(second), StringComparison.Ordinal);
        await h.Users.Received(1).CreateUserAsync("alice"); // replay created nothing
    }

    // --- Handoff ---------------------------------------------------------

    [Fact]
    public void Handoff_UnknownNonce_Returns410()
    {
        var h = new Harness();

        var result = h.Controller.Handoff(
            new DiscordAuthController.HandoffRequest("nope", "a", "1", "d", "n"),
            CancellationToken.None);

        var obj = Assert.IsType<ObjectResult>(result.Result);
        Assert.Equal(StatusCodes.Status410Gone, obj.StatusCode);
    }

    [Fact]
    public void Handoff_ValidNonce_ReturnsToken_Once()
    {
        var h = new Harness();
        var userId = Guid.NewGuid();
        var nonce = h.Handoffs.Put(new PendingHandoff
        {
            Nonce = "n1",
            AccessToken = "tok",
            UserId = userId,
            Username = "alice",
            ServerId = "s1",
            CreatedAt = DateTimeOffset.UtcNow
        });

        var first = h.Controller.Handoff(
            new DiscordAuthController.HandoffRequest(nonce, "Jellyfin Web", "12", "d", "n"),
            CancellationToken.None);
        var second = h.Controller.Handoff(
            new DiscordAuthController.HandoffRequest(nonce, "Jellyfin Web", "12", "d", "n"),
            CancellationToken.None);

        var payload = Assert.IsType<DiscordAuthController.HandoffResponse>(first.Value);
        Assert.Equal("tok", payload.AccessToken);
        Assert.Equal(userId, payload.UserId);
        Assert.Equal(StatusCodes.Status410Gone, Assert.IsType<ObjectResult>(second.Result).StatusCode);
    }

    // --- Link (config page) ---------------------------------------------

    [Fact]
    public async Task Link_NoUserIdClaim_Returns401()
    {
        var h = new Harness();

        var result = await h.Controller.Link(
            new DiscordAuthController.LinkRequest("123456"), CancellationToken.None);

        Assert.IsType<UnauthorizedResult>(result.Result);
    }

    [Fact]
    public async Task Link_UnknownCode_Returns400()
    {
        var h = new Harness();
        h.Controller.ControllerContext.HttpContext.User = Principal(Guid.NewGuid());

        var result = await h.Controller.Link(
            new DiscordAuthController.LinkRequest("000000"), CancellationToken.None);

        Assert.IsType<BadRequestObjectResult>(result.Result);
    }

    [Fact]
    public async Task Link_HappyPath_BindsCaller_AndReturnsUsername()
    {
        var h = new Harness();
        var callerId = Guid.NewGuid();
        h.Controller.ControllerContext.HttpContext.User = Principal(callerId);
        var caller = new User(
            "malachi",
            "Jellyfin.Server.Implementations.Users.DefaultAuthenticationProvider",
            "Jellyfin.Server.Implementations.Users.DefaultPasswordResetProvider");
        h.Users.GetUserById(callerId).Returns(caller);
        h.Links.FindByDiscordUserAsync(DiscordUserId, Arg.Any<CancellationToken>())
            .Returns((LinkEntry?)null);
        var code = h.LinkCodes.Issue(DiscordUserId, "malachi");

        var result = await h.Controller.Link(
            new DiscordAuthController.LinkRequest(code.Code), CancellationToken.None);

        var payload = Assert.IsType<DiscordAuthController.LinkResponse>(result.Value);
        Assert.True(payload.Linked);
        Assert.Equal("malachi", payload.DiscordUsername);
        await h.Links.Received(1).LinkAsync(
            callerId, DiscordUserId, "malachi",
            Arg.Any<string?>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Link_DiscordAlreadyBoundElsewhere_Returns409()
    {
        var h = new Harness();
        var callerId = Guid.NewGuid();
        h.Controller.ControllerContext.HttpContext.User = Principal(callerId);
        var caller = new User("malachi", "P", "R");
        h.Users.GetUserById(callerId).Returns(caller);
        h.Links.FindByDiscordUserAsync(DiscordUserId, Arg.Any<CancellationToken>())
            .Returns(new LinkEntry
            {
                JellyfinUserId = Guid.NewGuid(), // someone else
                DiscordId = DiscordUserId,
                DiscordUsername = "other",
                OriginalProviderId = null,
                LinkedAt = DateTimeOffset.UtcNow
            });
        var code = h.LinkCodes.Issue(DiscordUserId, "malachi");

        var result = await h.Controller.Link(
            new DiscordAuthController.LinkRequest(code.Code), CancellationToken.None);

        Assert.IsType<ConflictObjectResult>(result.Result);
        await h.Links.DidNotReceiveWithAnyArgs()
            .LinkAsync(default, default!, default!, default, default);
    }

    // --- static endpoints ------------------------------------------------

    [Fact]
    public void LoginJs_ServesJavaScript_WithButtonLogic()
    {
        var h = new Harness();

        var result = h.Controller.LoginJs();

        Assert.Equal("application/javascript; charset=utf-8", result.ContentType);
        Assert.Contains("/DiscordAuth/Start", result.Content, StringComparison.Ordinal);
    }

    [Fact]
    public void Health_IsOk()
    {
        var h = new Harness();

        Assert.IsType<OkObjectResult>(h.Controller.Health());
    }

    [Fact]
    public void SanitizeUsername_DropsStructuralCharacters()
    {
        Assert.Equal("alice", DiscordAuthController.SanitizeUsername(" alice "));
        Assert.Equal("evilname", DiscordAuthController.SanitizeUsername("evil/name\\"));
        Assert.Equal(string.Empty, DiscordAuthController.SanitizeUsername("   "));
        Assert.Equal(64, DiscordAuthController.SanitizeUsername(new string('x', 100)).Length);
    }

    private static ClaimsPrincipal Principal(Guid userId) =>
        new(new ClaimsIdentity(new[]
        {
            new Claim("Jellyfin-UserId", userId.ToString())
        }, "TestAuth"));
}
