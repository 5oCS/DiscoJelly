using System.Net;
using Jellyfin.Plugin.DiscoJelly.Security;
using MediaBrowser.Model.Cryptography;
using Jellyfin.Plugin.DiscoJelly.Sso;

namespace DiscoJelly.Tests;

/// <summary>In-memory ISecretStore for M2 tests (no disk, no crypto).</summary>
internal sealed class FakeSecretStore : ISecretStore
{
    private readonly Dictionary<string, string> _secrets = new(StringComparer.Ordinal);

    public Task SetAsync(string name, string value, CancellationToken ct = default)
    {
        _secrets[name] = value;
        return Task.CompletedTask;
    }

    public Task<string?> GetAsync(string name, CancellationToken ct = default)
    {
        _secrets.TryGetValue(name, out var value);
        return Task.FromResult(value);
    }

    public Task<(bool Found, string? Value)> TryGetAsync(string name, CancellationToken ct = default)
    {
        var found = _secrets.TryGetValue(name, out var value);
        return Task.FromResult((found, value));
    }

    public Task DeleteAsync(string name, CancellationToken ct = default)
    {
        _secrets.Remove(name);
        return Task.CompletedTask;
    }

    public Task<bool> ExistsAsync(string name, CancellationToken ct = default)
        => Task.FromResult(_secrets.ContainsKey(name));
}

/// <summary>
/// Scriptable HttpMessageHandler: queues responses, records requests
/// (method, URL, headers, body) for assertions.
/// </summary>
internal sealed class FakeHttpHandler : HttpMessageHandler
{
    private readonly Queue<Func<HttpRequestMessage, HttpResponseMessage>> _responses = new();

    public List<HttpRequestMessage> Requests { get; } = new();

    /// <summary>Body captured at send time — request content is disposed by HttpClient.</summary>
    public List<string> RequestBodies { get; } = new();

    public void Enqueue(HttpStatusCode status, string json)
        => _responses.Enqueue(_ => new HttpResponseMessage(status)
        {
            Content = new StringContent(json, System.Text.Encoding.UTF8, "application/json")
        });

    public void Enqueue(Func<HttpRequestMessage, HttpResponseMessage> factory)
        => _responses.Enqueue(factory);

    protected override async Task<HttpResponseMessage> SendAsync(
        HttpRequestMessage request,
        CancellationToken cancellationToken)
    {
        Requests.Add(request);

        // Capture the body now: HttpClient disposes the request content
        // after send, so tests must not re-read request.Content later.
        if (request.Content is not null)
        {
            RequestBodies.Add(await request.Content.ReadAsStringAsync(cancellationToken));
        }
        else
        {
            RequestBodies.Add(string.Empty);
        }

        if (_responses.Count == 0)
        {
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("{}", System.Text.Encoding.UTF8, "application/json")
            };
        }

        return _responses.Dequeue()(request);
    }
}

/// <summary>Builds a DiscordOAuthService over a FakeHttpHandler.</summary>
internal static class SsoTestFactory
{
    public static DiscordOAuthService CreateOAuthService(
        FakeHttpHandler handler,
        FakeConfigProvider config,
        FakeSecretStore secrets)
    {
        var client = new HttpClient(handler, disposeHandler: false);
        return new DiscordOAuthService(
            client,
            config,
            secrets,
            Microsoft.Extensions.Logging.Abstractions.NullLogger<DiscordOAuthService>.Instance);
    }
}

/// <summary>
/// Hand-written ICryptoProvider: NSubstitute cannot proxy ReadOnlySpan
/// parameters (InvalidProgramException in the Castle proxy).
/// </summary>
internal sealed class FakeCrypto : ICryptoProvider
{
    public string DefaultHashMethod => "PBKDF2";

    /// <summary>Passwords this fake accepts as correct.</summary>
    public HashSet<string> Accepted { get; } = new(StringComparer.Ordinal);

    public int VerifyCalls { get; private set; }

    public PasswordHash CreatePasswordHash(ReadOnlySpan<char> password)
        => PasswordHash.Parse("$fake$" + Convert.ToHexString(System.Text.Encoding.UTF8.GetBytes(password.ToString())));

    public bool Verify(PasswordHash hash, ReadOnlySpan<char> password)
    {
        VerifyCalls++;
        return Accepted.Contains(password.ToString());
    }

    public byte[] GenerateSalt() => new byte[16];

    public byte[] GenerateSalt(int length) => new byte[length];
}
