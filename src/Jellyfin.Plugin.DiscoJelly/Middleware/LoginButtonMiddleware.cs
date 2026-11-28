using System.IO.Compression;
using Jellyfin.Plugin.DiscoJelly.Configuration;
using Microsoft.AspNetCore.Http;

namespace Jellyfin.Plugin.DiscoJelly.Middleware;

/// <summary>
/// Injects the Discord login script into Jellyfin web pages (M2, issue #29).
///
/// Scope: GET responses for <c>/web/</c> with <c>text/html</c> and status
/// 200 — nothing else. The response body is buffered so the injection
/// point is deterministic (before <c>&lt;/body&gt;</c>, appended when the
/// tag is missing); compressed responses are decompressed, re-buffered,
/// and re-marked by removing <c>Content-Encoding</c> and rewriting
/// <c>Content-Length</c> (decision documented in docs/research/
/// sso-behavior.md §8: decompress-and-serve beats skipping, because a
/// skipped injection would silently disable SSO on servers with
/// compression enabled).
/// </summary>
public sealed class LoginButtonMiddleware
{
    private const string ScriptTag =
        "<script src=\"/DiscordAuth/login.js\" defer></script>";

    private static readonly byte[] ScriptTagBytes = System.Text.Encoding.UTF8.GetBytes(ScriptTag);
    private static readonly byte[] BodyCloseBytes = System.Text.Encoding.UTF8.GetBytes("</body>");

    private readonly RequestDelegate _next;
    private readonly IPluginConfigProvider _config;

    /// <summary>Initializes a new instance of the <see cref="LoginButtonMiddleware"/> class.</summary>
    public LoginButtonMiddleware(RequestDelegate next, IPluginConfigProvider config)
    {
        ArgumentNullException.ThrowIfNull(next);
        ArgumentNullException.ThrowIfNull(config);
        _next = next;
        _config = config;
    }

    /// <summary>Request pipeline entry.</summary>
    /// <param name="context">HTTP context.</param>
    public async Task InvokeAsync(HttpContext context)
    {
        ArgumentNullException.ThrowIfNull(context);

        if (!_config.Current.SsoEnabled ||
            !HttpMethods.IsGet(context.Request.Method) ||
            !context.Request.Path.StartsWithSegments("/web"))
        {
            await _next(context).ConfigureAwait(false);
            return;
        }

        if (context.Response.HasStarted)
        {
            await _next(context).ConfigureAwait(false);
            return;
        }

        var originalBody = context.Response.Body;
        await using var buffer = new MemoryStream();
        context.Response.Body = buffer;

        await _next(context).ConfigureAwait(false);

        var injectable =
            context.Response.StatusCode == StatusCodes.Status200OK &&
            !string.IsNullOrEmpty(context.Response.ContentType) &&
            context.Response.ContentType.StartsWith("text/html", StringComparison.OrdinalIgnoreCase) &&
            buffer.Length > 0;

        if (!injectable)
        {
            buffer.Seek(0, SeekOrigin.Begin);
            context.Response.Body = originalBody;
            await buffer.CopyToAsync(originalBody, context.RequestAborted).ConfigureAwait(false);
            return;
        }

        // Decompress first when the handler compressed the body.
        // Rewind first: after _next wrote, the buffer position sits at the
        // end — reading from there would yield an empty document.
        buffer.Seek(0, SeekOrigin.Begin);
        var contentEncoding = context.Response.Headers.ContentEncoding.ToString();
        Stream readStream = buffer;
        Stream? decompressor = null;
        if (contentEncoding.Contains("gzip", StringComparison.OrdinalIgnoreCase))
        {
            buffer.Seek(0, SeekOrigin.Begin);
            decompressor = new GZipStream(buffer, CompressionMode.Decompress, leaveOpen: true);
            readStream = decompressor;
        }
        else if (contentEncoding.Contains("deflate", StringComparison.OrdinalIgnoreCase))
        {
            buffer.Seek(0, SeekOrigin.Begin);
            decompressor = new DeflateStream(buffer, CompressionMode.Decompress, leaveOpen: true);
            readStream = decompressor;
        }
        else if (contentEncoding.Contains("br", StringComparison.OrdinalIgnoreCase))
        {
            buffer.Seek(0, SeekOrigin.Begin);
            decompressor = new BrotliStream(buffer, CompressionMode.Decompress, leaveOpen: true);
            readStream = decompressor;
        }

        byte[] html;
        try
        {
            await using var plain = new MemoryStream();
            await readStream.CopyToAsync(plain, context.RequestAborted).ConfigureAwait(false);
            html = plain.ToArray();
        }
        finally
        {
            if (decompressor is not null)
            {
                await decompressor.DisposeAsync().ConfigureAwait(false);
            }
        }

        var injected = Inject(html);
        if (ReferenceEquals(injected, html))
        {
            // Injection impossible (no HTML at all): serve original bytes,
            // dropping encoding headers only if we decompressed above.
            context.Response.Body = originalBody;
            if (decompressor is not null)
            {
                context.Response.Headers.Remove("Content-Encoding");
                context.Response.ContentLength = html.Length;
            }

            await originalBody.WriteAsync(html, context.RequestAborted).ConfigureAwait(false);
            return;
        }

        context.Response.Headers.Remove("Content-Encoding");
        context.Response.Headers.Remove("Transfer-Encoding");
        context.Response.ContentLength = injected.Length;
        context.Response.Body = originalBody;
        await originalBody.WriteAsync(injected, context.RequestAborted).ConfigureAwait(false);
    }

    /// <summary>
    /// Inserts the script tag before <c>&lt;/body&gt;</c>; appends when the
    /// tag is absent. Returns the original array when nothing can be done.
    /// </summary>
    internal static byte[] Inject(byte[] html)
    {
        var index = LastIndexOf(html, BodyCloseBytes);
        if (index < 0)
        {
            // No </body>: append at the end — still valid HTML placement
            // for a deferred script.
            var withTag = new byte[html.Length + ScriptTagBytes.Length];
            System.Buffer.BlockCopy(html, 0, withTag, 0, html.Length);
            System.Buffer.BlockCopy(ScriptTagBytes, 0, withTag, html.Length, ScriptTagBytes.Length);
            return withTag;
        }

        var result = new byte[html.Length + ScriptTagBytes.Length];
        System.Buffer.BlockCopy(html, 0, result, 0, index);
        System.Buffer.BlockCopy(ScriptTagBytes, 0, result, index, ScriptTagBytes.Length);
        System.Buffer.BlockCopy(html, index, result, index + ScriptTagBytes.Length, html.Length - index);
        return result;
    }

    private static int LastIndexOf(byte[] haystack, byte[] needle)
    {
        for (var i = haystack.Length - needle.Length; i >= 0; i--)
        {
            var match = true;
            for (var j = 0; j < needle.Length; j++)
            {
                if (haystack[i + j] != needle[j])
                {
                    match = false;
                    break;
                }
            }

            if (match)
            {
                return i;
            }
        }

        return -1;
    }
}
