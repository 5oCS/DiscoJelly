using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.DiscoJelly.Security;

/// <summary>
/// AES-256-GCM secret store (M1.1). Design:
/// <list type="bullet">
/// <item>Key: 32 random bytes in a 0600 keyfile, created on first use inside
/// the plugin data directory — self-contained, no ASP.NET Data Protection.</item>
/// <item>Blob: one <c>secrets.json.enc</c> file holding per-entry encrypted
/// values. The AAD of each entry is its secret name, so an attacker who
/// swaps two ciphertexts between names fails authentication.</item>
/// <item>Concurrency: a single <see cref="SemaphoreSlim"/> guards every
/// file operation; writes are atomic (tmp + rename).</item>
/// <item>Fail-safe: a corrupt or undecryptable store is wiped with a
/// structured error log and reads return null — the plugin never crashes
/// on bad secret state.</item>
/// <item>Redaction: <see cref="ToString"/> returns <c>[REDACTED]</c> so an
/// accidental log interpolation cannot leak contents.</item>
/// </list>
/// </summary>
public sealed class AesGcmSecretStore : ISecretStore
{
    /// <summary>Key file name inside the data directory.</summary>
    internal const string KeyFileName = ".secrets.key";

    /// <summary>Encrypted blob file name inside the data directory.</summary>
    internal const string BlobFileName = "secrets.json.enc";

    private const int KeySizeBytes = 32; // AES-256
    private const int NonceSizeBytes = 12; // GCM standard nonce
    private const int TagSizeBytes = 16; // GCM authentication tag
    private const int FormatVersion = 1;

    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly ILogger<AesGcmSecretStore> _logger;
    private readonly Func<string> _dataDirectory;

    /// <summary>
    /// Initializes a new instance of the <see cref="AesGcmSecretStore"/> class.
    /// </summary>
    /// <param name="logger">Logger; never receives secret values.</param>
    /// <param name="dataDirectory">
    /// Resolves the directory holding the keyfile and blob. Deferred to a
    /// delegate because the plugin data folder is only known once the plugin
    /// instance exists (M1.1 registers this before plugin instantiation).
    /// </param>
    public AesGcmSecretStore(ILogger<AesGcmSecretStore> logger, Func<string> dataDirectory)
    {
        _logger = logger;
        _dataDirectory = dataDirectory;
    }

    /// <summary>
    /// Never prints contents — an interpolated log line must stay safe.
    /// </summary>
    /// <returns>Literal <c>[REDACTED]</c>.</returns>
    public override string ToString() => "[REDACTED]";

    /// <inheritdoc />
    public async Task SetAsync(string name, string value, CancellationToken ct = default)
    {
        ValidateName(name);
        ArgumentNullException.ThrowIfNull(value);

        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var dir = _dataDirectory();
            Directory.CreateDirectory(dir);

            var key = LoadOrCreateKey(dir);
            var container = LoadContainer(dir) ?? new SecretContainer();
            container.Entries[name] = EncryptEntry(key, name, value);
            SaveContainer(dir, container);

            // Name only — values never reach the logger.
            _logger.LogInformation("Secret '{SecretName}' stored", name);
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <inheritdoc />
    public async Task<string?> GetAsync(string name, CancellationToken ct = default)
    {
        ValidateName(name);

        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            return GetCore(_dataDirectory(), name);
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <inheritdoc />
    public async Task<(bool Found, string? Value)> TryGetAsync(string name, CancellationToken ct = default)
    {
        ValidateName(name);

        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var value = GetCore(_dataDirectory(), name);
            return (value is not null, value);
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <inheritdoc />
    public async Task DeleteAsync(string name, CancellationToken ct = default)
    {
        ValidateName(name);

        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var dir = _dataDirectory();
            var container = LoadContainer(dir);
            if (container is not null && container.Entries.Remove(name))
            {
                SaveContainer(dir, container);
                _logger.LogInformation("Secret '{SecretName}' deleted", name);
            }
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <inheritdoc />
    public async Task<bool> ExistsAsync(string name, CancellationToken ct = default)
    {
        ValidateName(name);

        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var container = LoadContainer(_dataDirectory());
            return container is not null && container.Entries.ContainsKey(name);
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>
    /// Read path shared by Get/TryGet; the caller must hold the gate.
    /// Synchronous by design: the gate is already held and making this async
    /// would add an await with nothing to await.
    /// </summary>
    private string? GetCore(string dir, string name)
    {
        var container = LoadContainer(dir);
        if (container is null || !container.Entries.TryGetValue(name, out var entry))
        {
            return null;
        }

        try
        {
            var key = LoadOrCreateKey(dir);
            return DecryptEntry(key, name, entry);
        }
        catch (Exception ex) when (ex is CryptographicException or FormatException)
        {
            // Wrong key or tampered ciphertext: fail safe. Wipe so a partial
            // corruption cannot poison future reads, and never propagate.
            _logger.LogError(
                ex,
                "Secret '{SecretName}' failed authentication; wiping secret store (wrong key or tampered blob)",
                name);
            WipeStore(dir);
            return null;
        }

    }

    private static void ValidateName(string name)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
    }

    private byte[] LoadOrCreateKey(string dir)
    {
        var path = Path.Combine(dir, KeyFileName);
        if (File.Exists(path))
        {
            var existing = File.ReadAllBytes(path);
            if (existing.Length == KeySizeBytes)
            {
                return existing;
            }

            // A truncated/oversized key can never decrypt the blob — wipe the
            // blob together with it instead of failing every read later.
            _logger.LogError(
                "Secret key file has unexpected length {Length}; regenerating key and wiping blob",
                existing.Length);
            WipeStore(dir);
        }

        var key = RandomNumberGenerator.GetBytes(KeySizeBytes);
        var tmp = path + ".tmp";
        File.WriteAllBytes(tmp, key);
        if (!OperatingSystem.IsWindows())
        {
            // 0600: owner read/write only (M1.1 exit criterion).
            File.SetUnixFileMode(tmp, UnixFileMode.UserRead | UnixFileMode.UserWrite);
        }

        File.Move(tmp, path, overwrite: true);
        _logger.LogInformation("Created new secret key file in plugin data directory");
        return key;
    }

    private SecretContainer? LoadContainer(string dir)
    {
        var path = Path.Combine(dir, BlobFileName);
        if (!File.Exists(path))
        {
            return null;
        }

        try
        {
            var container = JsonSerializer.Deserialize<SecretContainer>(File.ReadAllText(path));
            if (container is null || container.FormatVersion != FormatVersion)
            {
                throw new JsonException($"Unsupported secret store format (version {container?.FormatVersion}).");
            }

            return container;
        }
        catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException)
        {
            // Fail-safe: corrupt/unreadable blob → wipe + structured log,
            // never crash the plugin (M1.1 exit criterion).
            _logger.LogError(ex, "Secret store blob is unreadable; wiping '{BlobFile}'", BlobFileName);
            WipeStore(dir);
            return null;
        }
    }

    private void SaveContainer(string dir, SecretContainer container)
    {
        var path = Path.Combine(dir, BlobFileName);
        var tmp = path + ".tmp";
        File.WriteAllText(tmp, JsonSerializer.Serialize(container));
        File.Move(tmp, path, overwrite: true);
    }

    private void WipeStore(string dir)
    {
        try
        {
            foreach (var file in new[] { BlobFileName, KeyFileName })
            {
                var path = Path.Combine(dir, file);
                if (File.Exists(path))
                {
                    File.Delete(path);
                }
            }

            _logger.LogWarning("Secret store wiped; secrets must be re-entered");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Best effort: a failed wipe still must not crash the plugin.
            _logger.LogError(ex, "Failed to wipe secret store");
        }
    }

    private static SecretEntry EncryptEntry(byte[] key, string name, string value)
    {
        var nonce = RandomNumberGenerator.GetBytes(NonceSizeBytes);
        var plaintext = Encoding.UTF8.GetBytes(value);
        var ciphertext = new byte[plaintext.Length + TagSizeBytes];

        using var aes = new AesGcm(key, TagSizeBytes);
        aes.Encrypt(
            nonce,
            plaintext,
            ciphertext.AsSpan(0, plaintext.Length),
            ciphertext.AsSpan(plaintext.Length, TagSizeBytes),
            AssociatedData(name));

        return new SecretEntry
        {
            Nonce = Convert.ToBase64String(nonce),
            Ciphertext = Convert.ToBase64String(ciphertext)
        };
    }

    private static string DecryptEntry(byte[] key, string name, SecretEntry entry)
    {
        var nonce = Convert.FromBase64String(entry.Nonce);
        var ciphertext = Convert.FromBase64String(entry.Ciphertext);
        if (nonce.Length != NonceSizeBytes || ciphertext.Length < TagSizeBytes)
        {
            throw new CryptographicException("Malformed secret entry.");
        }

        var plaintextLength = ciphertext.Length - TagSizeBytes;
        var plaintext = new byte[plaintextLength];

        using var aes = new AesGcm(key, TagSizeBytes);
        aes.Decrypt(
            nonce,
            ciphertext.AsSpan(0, plaintextLength),
            ciphertext.AsSpan(plaintextLength, TagSizeBytes),
            plaintext,
            AssociatedData(name));

        return Encoding.UTF8.GetString(plaintext);
    }

    private static byte[] AssociatedData(string name) => Encoding.UTF8.GetBytes(name);

    /// <summary>
    /// On-disk container: structure in the clear, values encrypted per entry.
    /// </summary>
    private sealed class SecretContainer
    {
        [JsonPropertyName("version")]
        public int FormatVersion { get; set; } = AesGcmSecretStore.FormatVersion;

        [JsonPropertyName("entries")]
        public Dictionary<string, SecretEntry> Entries { get; set; } = new();
    }

    private sealed class SecretEntry
    {
        [JsonPropertyName("n")]
        public string Nonce { get; set; } = string.Empty;

        [JsonPropertyName("c")]
        public string Ciphertext { get; set; } = string.Empty;
    }
}
