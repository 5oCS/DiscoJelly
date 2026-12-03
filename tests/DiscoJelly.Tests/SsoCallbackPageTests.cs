using Jellyfin.Plugin.DiscoJelly.Sso;

namespace DiscoJelly.Tests;

/// <summary>
/// Issue #106 (SSO): the callback page must resolve every URL against the
/// origin the browser actually loaded (no server-computed base — reverse
/// proxies rewriting scheme/host produced "Failed to fetch"), retry
/// connection-level failures, and surface the server's error body.
/// </summary>
public sealed class SsoCallbackPageTests
{
    [Fact]
    public void Render_DerivesUrlsFromLocation_NotServerBase()
    {
        var html = SsoCallbackPage.Render("nonce-abc");

        Assert.Contains("location.pathname.replace(/\\/DiscordAuth\\/Callback\\/?$/", html, StringComparison.Ordinal);
        Assert.Contains("var handoffUrl = prefix + '/DiscordAuth/Handoff';", html, StringComparison.Ordinal);
        Assert.Contains("var webUrl = prefix + '/web/index.html';", html, StringComparison.Ordinal);
        Assert.DoesNotContain("var BASE =", html, StringComparison.Ordinal);
        Assert.DoesNotContain("BASE + '/DiscordAuth/Handoff'", html, StringComparison.Ordinal);
    }

    [Fact]
    public void Render_RetriesNetworkFailures_AndExplainsFinalError()
    {
        var html = SsoCallbackPage.Render("nonce-abc");

        Assert.Contains("err instanceof TypeError", html, StringComparison.Ordinal);
        Assert.Contains("attempt < 2", html, StringComparison.Ordinal);
        Assert.Contains("could not reach ", html, StringComparison.Ordinal);
        Assert.Contains("reverse proxy", html, StringComparison.Ordinal);
    }

    [Fact]
    public void Render_SurfacesHttpErrorBody()
    {
        var html = SsoCallbackPage.Render("nonce-abc");

        // Non-OK responses must carry the response body into the message,
        // not just the status number.
        Assert.Contains("handoff status ' + r.status + (body", html, StringComparison.Ordinal);
    }

    [Fact]
    public void RenderError_EncodesMarkup()
    {
        var html = SsoCallbackPage.RenderError("<script>alert(1)</script>");

        Assert.DoesNotContain("<script>alert(1)</script>", html, StringComparison.Ordinal);
        Assert.Contains("&lt;script&gt;", html, StringComparison.Ordinal);
    }
}
