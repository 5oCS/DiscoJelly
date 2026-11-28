using System.IO.Compression;
using System.Text;
using Jellyfin.Plugin.DiscoJelly.Configuration;
using Jellyfin.Plugin.DiscoJelly.Middleware;
using Microsoft.AspNetCore.Http;

namespace DiscoJelly.Tests;

/// <summary>Script injection into /web/ pages (M2, issue #29).</summary>
public sealed class LoginButtonMiddlewareTests
{
    private const string SampleHtml = "<!DOCTYPE html><html><head><title>Jellyfin</title></head><body><div id=\"app\"></div></body></html>";
    private const string ExpectedTag = "<script src=\"/DiscordAuth/login.js\" defer></script>";

    private static FakeConfigProvider Config(bool ssoEnabled)
    {
        var config = new FakeConfigProvider();
        config.Config.SsoEnabled = ssoEnabled;
        return config;
    }

    private static DefaultHttpContext Context(string path = "/web/index.html", string method = "GET")
    {
        var context = new DefaultHttpContext();
        context.Request.Path = path;
        context.Request.Method = method;
        context.Response.Body = new MemoryStream();
        return context;
    }

    private static async Task<string> RunAsync(
        DefaultHttpContext context,
        FakeConfigProvider config,
        Func<HttpContext, Task>? next = null)
    {
        var middleware = new LoginButtonMiddleware(
            async _ =>
            {
                if (next is not null)
                {
                    await next(context);
                }
                else if (context.Response.Body is MemoryStream ms && ms.Length == 0)
                {
                    // default next: write the sample page
                    context.Response.ContentType = "text/html; charset=utf-8";
                    var bytes = Encoding.UTF8.GetBytes(SampleHtml);
                    await context.Response.Body.WriteAsync(bytes);
                }
            },
            config);

        await middleware.InvokeAsync(context);

        context.Response.Body.Seek(0, SeekOrigin.Begin);
        using var reader = new StreamReader(context.Response.Body, Encoding.UTF8);
        return await reader.ReadToEndAsync();
    }

    [Fact]
    public async Task InjectsScript_BeforeBodyClose()
    {
        var body = await RunAsync(Context(), Config(ssoEnabled: true));

        var tagIndex = body.IndexOf(ExpectedTag, StringComparison.Ordinal);
        Assert.True(tagIndex >= 0, "script tag missing");
        Assert.True(tagIndex < body.IndexOf("</body>", StringComparison.Ordinal), "BODY=[" + body + "]");
        Assert.Equal(tagIndex + ExpectedTag.Length, body.IndexOf("</body>", StringComparison.Ordinal));
    }

    [Fact]
    public async Task DisabledSso_LeavesPageUntouched()
    {
        var body = await RunAsync(Context(), Config(ssoEnabled: false));

        Assert.DoesNotContain(ExpectedTag, body, StringComparison.Ordinal);
        Assert.Equal(SampleHtml, body);
    }

    [Fact]
    public async Task NonWebPath_LeavesPageUntouched()
    {
        var body = await RunAsync(Context("/DiscordAuth/Health"), Config(ssoEnabled: true));

        Assert.DoesNotContain(ExpectedTag, body, StringComparison.Ordinal);
    }

    [Fact]
    public async Task NonGetMethod_LeavesPageUntouched()
    {
        var body = await RunAsync(Context(method: "POST"), Config(ssoEnabled: true));

        Assert.DoesNotContain(ExpectedTag, body, StringComparison.Ordinal);
    }

    [Fact]
    public async Task NonHtmlContentType_Untouched()
    {
        var context = Context();
        var body = await RunAsync(context, Config(ssoEnabled: true), next: async _ =>
        {
            context.Response.ContentType = "application/json";
            await context.Response.Body.WriteAsync(Encoding.UTF8.GetBytes("{}"));
        });

        Assert.DoesNotContain(ExpectedTag, body, StringComparison.Ordinal);
        Assert.Equal("{}", body);
    }

    [Fact]
    public async Task Non200Status_Untouched()
    {
        var context = Context();
        var body = await RunAsync(context, Config(ssoEnabled: true), next: async _ =>
        {
            context.Response.StatusCode = StatusCodes.Status404NotFound;
            context.Response.ContentType = "text/html";
            await context.Response.Body.WriteAsync(Encoding.UTF8.GetBytes("<html>nope</html>"));
        });

        Assert.DoesNotContain(ExpectedTag, body, StringComparison.Ordinal);
        Assert.Equal("<html>nope</html>", body);
    }

    [Fact]
    public async Task GzipResponse_IsDecompressed_Injected_AndReencoded()
    {
        var context = Context();
        var body = await RunAsync(context, Config(ssoEnabled: true), next: async _ =>
        {
            context.Response.ContentType = "text/html; charset=utf-8";
            context.Response.Headers.ContentEncoding = "gzip";
            await using var gzip = new GZipStream(context.Response.Body, CompressionLevel.Fastest, leaveOpen: true);
            var bytes = Encoding.UTF8.GetBytes(SampleHtml);
            await gzip.WriteAsync(bytes);
            await gzip.FlushAsync();
        });

        Assert.Contains(ExpectedTag, body, StringComparison.Ordinal);
        Assert.Contains("</body>", body, StringComparison.Ordinal);
        Assert.DoesNotContain(
            "gzip",
            context.Response.Headers.ContentEncoding.ToString(),
            StringComparison.OrdinalIgnoreCase);
        Assert.Equal(
            (long)Encoding.UTF8.GetByteCount(body),
            context.Response.ContentLength);
    }

    [Fact]
    public async Task HtmlWithoutBodyClose_AppendsTag()
    {
        var context = Context();
        var body = await RunAsync(context, Config(ssoEnabled: true), next: async _ =>
        {
            context.Response.ContentType = "text/html";
            await context.Response.Body.WriteAsync(Encoding.UTF8.GetBytes("<html><p>partial"));
        });

        Assert.EndsWith(ExpectedTag, body, StringComparison.Ordinal);
    }

    [Fact]
    public void Inject_IsIdempotentPerCall_AndKeepsSurroundings()
    {
        var html = Encoding.UTF8.GetBytes(SampleHtml);

        var once = LoginButtonMiddleware.Inject(html);
        var decoded = Encoding.UTF8.GetString(once);

        Assert.Contains("<div id=\"app\"></div>", decoded, StringComparison.Ordinal);
        Assert.Equal(1, CountOccurrences(decoded, ExpectedTag));
    }

    private static int CountOccurrences(string haystack, string needle)
    {
        var count = 0;
        var index = haystack.IndexOf(needle, StringComparison.Ordinal);
        while (index >= 0)
        {
            count++;
            index = haystack.IndexOf(needle, index + needle.Length, StringComparison.Ordinal);
        }

        return count;
    }
}
