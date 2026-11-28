using System.Net;
using System.Text;
using Jellyfin.Plugin.DiscoJelly.Sso;
using Microsoft.Extensions.Logging.Abstractions;

namespace DiscoJelly.Tests;

/// <summary>Discord OAuth2 client behavior (M2, issue #25).</summary>
public sealed class DiscordOAuthServiceTests
{
    private const string ClientId = "111222333444555666";

    private static FakeConfigProvider Configured()
    {
        var config = new FakeConfigProvider();
        config.Config.ApplicationId = ClientId;
        config.Config.SsoGuildId = "999888777666555444";
        return config;
    }

    private static async Task<FakeSecretStore> SecretsAsync(bool withSecret = true)
    {
        var secrets = new FakeSecretStore();
        if (withSecret)
        {
            await secrets.SetAsync(DiscordOAuthService.SecretName, "oauth-secret-value");
        }

        return secrets;
    }

    // --- BuildAuthorizeUrl ----------------------------------------------

    [Fact]
    public void AuthorizeUrl_ContainsPkceChallenge_AndAllRequiredParams()
    {
        var handler = new FakeHttpHandler();
        var service = SsoTestFactory.CreateOAuthService(handler, Configured(), new FakeSecretStore());

        var url = service.BuildAuthorizeUrl(
            "state-abc",
            "challenge-xyz",
            "https://jellyfin.example/DiscordAuth/Callback",
            new[] { "identify", "email", "guilds" });

        Assert.StartsWith("https://discord.com/oauth2/authorize", url, StringComparison.Ordinal);
        Assert.Contains("response_type=code", url, StringComparison.Ordinal);
        Assert.Contains("client_id=" + ClientId, url, StringComparison.Ordinal);
        Assert.Contains("state=state-abc", url, StringComparison.Ordinal);
        Assert.Contains("code_challenge=challenge-xyz", url, StringComparison.Ordinal);
        Assert.Contains("code_challenge_method=S256", url, StringComparison.Ordinal);
        Assert.Contains("redirect_uri=https%3A%2F%2Fjellyfin.example%2FDiscordAuth%2FCallback", url, StringComparison.Ordinal);
        Assert.Contains("scope=identify%20email%20guilds", url, StringComparison.Ordinal);
        Assert.DoesNotContain("prompt=", url, StringComparison.Ordinal); // consent screen stays first-time-only
    }

    [Fact]
    public void AuthorizeUrl_MissingClientId_Throws()
    {
        var handler = new FakeHttpHandler();
        var service = SsoTestFactory.CreateOAuthService(handler, new FakeConfigProvider(), new FakeSecretStore());

        Assert.Throws<InvalidOperationException>(() => service.BuildAuthorizeUrl(
            "s", "c", "https://x/DiscordAuth/Callback", new[] { "identify" }));
    }

    // --- ExchangeCodeAsync ----------------------------------------------

    [Fact]
    public async Task Exchange_SendsFormEncoded_Post_WithVerifierAndSecret()
    {
        var handler = new FakeHttpHandler();
        handler.Enqueue(HttpStatusCode.OK,
            """{"access_token":"tok123","token_type":"Bearer","expires_in":604800,"refresh_token":"ref","scope":"identify email guilds"}""");
        var service = SsoTestFactory.CreateOAuthService(handler, Configured(), await SecretsAsync());

        var token = await service.ExchangeCodeAsync(
            "code-from-discord",
            "verifier-1",
            "https://jellyfin.example/DiscordAuth/Callback");

        Assert.Equal("tok123", token.AccessToken);
        Assert.Equal(604800, token.ExpiresIn);

        var request = Assert.Single(handler.Requests);
        Assert.Equal(HttpMethod.Post, request.Method);
        Assert.Equal("https://discord.com/api/oauth2/token", request.RequestUri!.ToString());
        Assert.Equal("application/x-www-form-urlencoded", request.Content!.Headers.ContentType!.MediaType);

        var body = Assert.Single(handler.RequestBodies);
        Assert.Contains("grant_type=authorization_code", body, StringComparison.Ordinal);
        Assert.Contains("code=code-from-discord", body, StringComparison.Ordinal);
        Assert.Contains("code_verifier=verifier-1", body, StringComparison.Ordinal);
        Assert.Contains("client_id=" + ClientId, body, StringComparison.Ordinal);
        Assert.Contains("client_secret=oauth-secret-value", body, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Exchange_HttpError_ThrowsDiscordOAuthException()
    {
        var handler = new FakeHttpHandler();
        handler.Enqueue(HttpStatusCode.BadRequest,
            """{"error":"invalid_grant","error_description":"wrong code"}""");
        var service = SsoTestFactory.CreateOAuthService(handler, Configured(), await SecretsAsync());

        var ex = await Assert.ThrowsAsync<DiscordOAuthException>(() =>
            service.ExchangeCodeAsync("bad", "v", "https://jellyfin.example/DiscordAuth/Callback"));

        Assert.Equal((int)HttpStatusCode.BadRequest, ex.StatusCode);
    }

    [Fact]
    public async Task Exchange_MissingSecret_Throws()
    {
        var handler = new FakeHttpHandler();
        var service = SsoTestFactory.CreateOAuthService(handler, Configured(), await SecretsAsync(withSecret: false));

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            service.ExchangeCodeAsync("code", "v", "https://jellyfin.example/DiscordAuth/Callback"));
        Assert.Empty(handler.Requests); // never reaches Discord
    }

    [Fact]
    public async Task Exchange_MalformedJson_ThrowsDiscordOAuthException()
    {
        var handler = new FakeHttpHandler();
        handler.Enqueue(HttpStatusCode.OK, "not-json");
        var service = SsoTestFactory.CreateOAuthService(handler, Configured(), await SecretsAsync());

        await Assert.ThrowsAsync<DiscordOAuthException>(() =>
            service.ExchangeCodeAsync("c", "v", "https://jellyfin.example/DiscordAuth/Callback"));
    }

    // --- GetUserAsync ----------------------------------------------------

    [Fact]
    public async Task GetUser_ParsesDiscordProfile()
    {
        var handler = new FakeHttpHandler();
        handler.Enqueue(HttpStatusCode.OK,
            """{"id":"424242424242424242","username":"malachi","global_name":"Malachi","email":"m@example.com","verified":true}""");
        var service = SsoTestFactory.CreateOAuthService(handler, Configured(), new FakeSecretStore());

        var user = await service.GetUserAsync("user-token");

        Assert.Equal("424242424242424242", user.Id);
        Assert.Equal("malachi", user.Username);
        Assert.Equal("m@example.com", user.Email);
        Assert.True(user.Verified);

        var request = Assert.Single(handler.Requests);
        Assert.Equal("Bearer", request.Headers.Authorization!.Scheme);
        Assert.Equal("user-token", request.Headers.Authorization.Parameter);
    }

    // --- GetMemberRolesAsync --------------------------------------------

    [Fact]
    public async Task MemberRoles_UsesBotScheme_AndParsesRoles()
    {
        var handler = new FakeHttpHandler();
        handler.Enqueue(HttpStatusCode.OK, """{"roles":["100","200","300"]}""");
        var service = SsoTestFactory.CreateOAuthService(handler, Configured(), new FakeSecretStore());

        var roles = await service.GetMemberRolesAsync(
            "bot-token", "999888777666555444", "424242424242424242");

        Assert.Equal(new[] { "100", "200", "300" }, roles);

        var request = Assert.Single(handler.Requests);
        Assert.Equal("Bot", request.Headers.Authorization!.Scheme);
        Assert.EndsWith(
            "/guilds/999888777666555444/members/424242424242424242",
            request.RequestUri!.ToString(),
            StringComparison.Ordinal);
    }

    [Fact]
    public async Task MemberRoles_NotInGuild_ThrowsWith404()
    {
        var handler = new FakeHttpHandler();
        handler.Enqueue(HttpStatusCode.NotFound, """{"message":"Unknown Member","code":10007}""");
        var service = SsoTestFactory.CreateOAuthService(handler, Configured(), new FakeSecretStore());

        var ex = await Assert.ThrowsAsync<DiscordOAuthException>(() =>
            service.GetMemberRolesAsync("bot-token", "1", "2"));

        Assert.Equal((int)HttpStatusCode.NotFound, ex.StatusCode);
    }

    // --- PingBotAsync / IsBotInGuildAsync --------------------------------

    [Fact]
    public async Task PingBot_LiveToken_ReturnsNullError()
    {
        var handler = new FakeHttpHandler();
        handler.Enqueue(HttpStatusCode.OK,
            """{"id":"1","username":"discojelly-bot","verified":true}""");
        var service = SsoTestFactory.CreateOAuthService(handler, Configured(), new FakeSecretStore());

        Assert.Null(await service.PingBotAsync("bot-token"));
    }

    [Fact]
    public async Task PingBot_RejectedToken_ReturnsErrorText_NoThrow()
    {
        var handler = new FakeHttpHandler();
        handler.Enqueue(HttpStatusCode.Unauthorized, """{"message":"401: Unauthorized"}""");
        var service = SsoTestFactory.CreateOAuthService(handler, Configured(), new FakeSecretStore());

        var error = await service.PingBotAsync("bad-token");

        Assert.NotNull(error);
        Assert.Contains("401", error, StringComparison.Ordinal);
    }

    [Fact]
    public async Task IsBotInGuild_True_On200_False_On404()
    {
        var handler = new FakeHttpHandler();
        handler.Enqueue(HttpStatusCode.OK, """{"id":"9"}""");
        handler.Enqueue(HttpStatusCode.NotFound, """{"message":"404: Not Found"}""");
        var service = SsoTestFactory.CreateOAuthService(handler, Configured(), new FakeSecretStore());

        Assert.True(await service.IsBotInGuildAsync("bot", "9"));
        Assert.False(await service.IsBotInGuildAsync("bot", "8"));
        Assert.Equal(2, handler.Requests.Count);
    }

    // --- Secrets posture -------------------------------------------------

    [Fact]
    public async Task SecretName_IsStable_ContractWithSecretStoreApi()
    {
        // The config page + SsoApiController + docs all use this key.
        Assert.Equal("discord-oauth-client-secret", DiscordOAuthService.SecretName);
        var secrets = await SecretsAsync();
        Assert.True(await secrets.ExistsAsync(DiscordOAuthService.SecretName));
    }
}
