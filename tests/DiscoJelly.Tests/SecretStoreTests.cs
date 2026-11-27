using System.Text.Json;
using System.Text.Json.Nodes;
using Jellyfin.Plugin.DiscoJelly.Security;

namespace DiscoJelly.Tests;

/// <summary>
/// Issue #17: AES-256-GCM secret store — round-trip, fail-safe on wrong key
/// and corruption, AAD binding, concurrency, 0600 keyfile, redaction.
/// </summary>
public sealed class SecretStoreTests : IDisposable
{
    private readonly string _dir;
    private readonly CapturingLogger<AesGcmSecretStore> _log = new();

    public SecretStoreTests()
    {
        _dir = Path.Combine(
            Path.GetTempPath(),
            "discojelly-secretstore-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_dir);
    }

    public void Dispose()
    {
        try
        {
            Directory.Delete(_dir, recursive: true);
        }
        catch (IOException)
        {
            // best effort
        }
    }

    private AesGcmSecretStore Create() => new(_log, () => _dir);

    [Fact]
    public async Task RoundTrip_ReturnsStoredValue()
    {
        var store = Create();
        await store.SetAsync("bot-token", "MTIzNDU2Nzg5MA");

        Assert.Equal("MTIzNDU2Nzg5MA", await store.GetAsync("bot-token"));
        Assert.True(await store.ExistsAsync("bot-token"));

        var (found, value) = await store.TryGetAsync("bot-token");
        Assert.True(found);
        Assert.Equal("MTIzNDU2Nzg5MA", value);
    }

    [Fact]
    public async Task MissingSecret_ReturnsNullAndNotExists()
    {
        var store = Create();

        Assert.Null(await store.GetAsync("does-not-exist"));
        Assert.False(await store.ExistsAsync("does-not-exist"));

        var (found, value) = await store.TryGetAsync("does-not-exist");
        Assert.False(found);
        Assert.Null(value);
    }

    [Fact]
    public async Task KeyFile_CreatedWith0600Permissions()
    {
        if (OperatingSystem.IsWindows())
        {
            return; // Unix modes do not apply on Windows
        }

        var store = Create();
        await store.SetAsync("s", "v");

        var keyPath = Path.Combine(_dir, AesGcmSecretStore.KeyFileName);
        Assert.True(File.Exists(keyPath));
        Assert.Equal(
            UnixFileMode.UserRead | UnixFileMode.UserWrite,
            File.GetUnixFileMode(keyPath));
    }

    [Fact]
    public async Task WrongKey_FailsSafe_WipesStore_ThenUsable()
    {
        var store = Create();
        await store.SetAsync("bot-token", "original-secret");

        // Replace the keyfile with a different 32-byte key.
        await File.WriteAllBytesAsync(
            Path.Combine(_dir, AesGcmSecretStore.KeyFileName),
            new byte[32]);

        Assert.Null(await store.GetAsync("bot-token"));
        Assert.False(await store.ExistsAsync("bot-token"));
        Assert.True(_log.Contains("failed authentication"));

        // Fail-safe must leave a usable store behind.
        await store.SetAsync("bot-token", "second-secret");
        Assert.Equal("second-secret", await store.GetAsync("bot-token"));
    }

    [Fact]
    public async Task CorruptBlob_WipesAndRecovers()
    {
        var store = Create();
        await store.SetAsync("alpha", "1");
        await File.WriteAllTextAsync(
            Path.Combine(_dir, AesGcmSecretStore.BlobFileName),
            "{{{ not json at all");

        Assert.Null(await store.GetAsync("alpha"));
        Assert.True(_log.Contains("unreadable"));

        await store.SetAsync("alpha", "2");
        Assert.Equal("2", await store.GetAsync("alpha"));
    }

    [Fact]
    public async Task AadBinding_SwappedCiphertextsFailAuthentication()
    {
        var store = Create();
        await store.SetAsync("alpha", "value-a");
        await store.SetAsync("beta", "value-b");

        // Swap ciphertexts between entries: the per-entry AAD (the secret
        // name) must make decryption fail — this is the swap-attack test.
        var path = Path.Combine(_dir, AesGcmSecretStore.BlobFileName);
        var node = (JsonObject)JsonNode.Parse(await File.ReadAllTextAsync(path))!;
        var entries = (JsonObject)node["entries"]!;
        var alpha = (JsonObject)entries["alpha"]!;
        var beta = (JsonObject)entries["beta"]!;
        (alpha["c"], beta["c"]) = (beta["c"]!.DeepClone(), alpha["c"]!.DeepClone());
        await File.WriteAllTextAsync(path, node.ToJsonString());

        Assert.Null(await store.GetAsync("alpha"));

        // First failure wipes the whole blob (fail-safe).
        Assert.False(await store.ExistsAsync("beta"));
    }

    [Fact]
    public async Task ConcurrentWrites_AllVisibleAfterwards()
    {
        var store = Create();

        await Task.WhenAll(
            Enumerable.Range(0, 12)
                .Select(i => store.SetAsync($"secret-{i}", $"value-{i}")));

        for (var i = 0; i < 12; i++)
        {
            Assert.Equal($"value-{i}", await store.GetAsync($"secret-{i}"));
        }
    }

    [Fact]
    public async Task Delete_RemovesOnlyThatEntry_AndIsIdempotent()
    {
        var store = Create();
        await store.SetAsync("one", "1");
        await store.SetAsync("two", "2");

        await store.DeleteAsync("one");
        await store.DeleteAsync("one"); // second delete is a no-op

        Assert.Null(await store.GetAsync("one"));
        Assert.Equal("2", await store.GetAsync("two"));
    }

    [Fact]
    public async Task ToString_IsRedacted_AndNoSecretEverLogged()
    {
        const string secret = "super-secret-token-value-XYZ";
        var store = Create();

        await store.SetAsync("bot-token", secret);
        _ = await store.GetAsync("bot-token");
        await store.DeleteAsync("bot-token");

        Assert.Equal("[REDACTED]", store.ToString());

        // Grep-style assertion: the secret value never appears in any log line.
        Assert.DoesNotContain(
            _log.Entries,
            entry => entry.Message.Contains(secret, StringComparison.Ordinal));
        Assert.DoesNotContain(
            _log.Entries,
            entry => entry.Message.Contains(secret, StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task SecretsAreNotStoredInPlaintext()
    {
        const string secret = "plaintext-check-12345";
        var store = Create();
        await store.SetAsync("bot-token", secret);

        var blob = await File.ReadAllTextAsync(
            Path.Combine(_dir, AesGcmSecretStore.BlobFileName));
        Assert.DoesNotContain(secret, blob);

        var key = await File.ReadAllBytesAsync(
            Path.Combine(_dir, AesGcmSecretStore.KeyFileName));
        Assert.DoesNotContain(secret, System.Text.Encoding.UTF8.GetString(key));
    }
}
