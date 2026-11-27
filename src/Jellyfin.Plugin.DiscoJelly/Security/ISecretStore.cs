namespace Jellyfin.Plugin.DiscoJelly.Security;

/// <summary>
/// Encrypted at-rest storage for secrets (bot token, OAuth client secrets).
/// Values never round-trip through plugin configuration JSON/XML and are
/// never written to logs.
/// </summary>
public interface ISecretStore
{
    /// <summary>
    /// Stores (or replaces) a secret under the given name.
    /// </summary>
    /// <param name="name">Secret name — becomes the AES-GCM AAD.</param>
    /// <param name="value">Plaintext value; encrypted before touching disk.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>Task.</returns>
    Task SetAsync(string name, string value, CancellationToken ct = default);

    /// <summary>
    /// Reads a secret. Returns <c>null</c> when the secret does not exist or
    /// the store could not be read (fail-safe: corrupt stores are wiped, never
    /// thrown at the caller).
    /// </summary>
    /// <param name="name">Secret name.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>Plaintext value or <c>null</c>.</returns>
    Task<string?> GetAsync(string name, CancellationToken ct = default);

    /// <summary>
    /// Reads a secret, reporting existence separately from value so callers
    /// can distinguish "missing" from "present". Note: an <c>out</c> parameter
    /// is impossible on an async method (C# language rule), hence the tuple.
    /// </summary>
    /// <param name="name">Secret name.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns><c>(found, value)</c>; <c>value</c> is null when not found.</returns>
    Task<(bool Found, string? Value)> TryGetAsync(string name, CancellationToken ct = default);

    /// <summary>
    /// Deletes a secret. No-op when the name is absent.
    /// </summary>
    /// <param name="name">Secret name.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>Task.</returns>
    Task DeleteAsync(string name, CancellationToken ct = default);

    /// <summary>
    /// Checks whether a secret exists without decrypting its value.
    /// </summary>
    /// <param name="name">Secret name.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns><c>true</c> when present.</returns>
    Task<bool> ExistsAsync(string name, CancellationToken ct = default);
}
