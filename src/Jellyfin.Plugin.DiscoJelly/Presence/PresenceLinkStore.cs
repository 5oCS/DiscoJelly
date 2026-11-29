using System.Text.Json;
using Jellyfin.Plugin.DiscoJelly.Security;

namespace Jellyfin.Plugin.DiscoJelly.Presence;

/// <summary>
/// SecretStore-backed presence link store (M3.7/#37). Values never appear
/// in logs; grants are stored under the same AES-256-GCM protection as the
/// Discord client secret. The <c>presence:index</c> key makes the store
/// enumerable without adding API surface to <see cref="ISecretStore"/>.
/// </summary>
public sealed class PresenceLinkStore : IPresenceLinkStore
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = true
    };

    private readonly ISecretStore _secrets;
    private readonly SemaphoreSlim _gate = new(1, 1);

    /// <summary>
    /// Initializes a new instance of the <see cref="PresenceLinkStore"/> class.
    /// </summary>
    /// <param name="secrets">Secret store.</param>
    public PresenceLinkStore(ISecretStore secrets)
    {
        _secrets = secrets;
    }

    /// <inheritdoc />
    public event Action<Guid>? Unlinked;

    /// <inheritdoc />
    public event Action<Guid>? Linked;

    private static string KeyFor(Guid jellyfinUserId)
        => $"presence:{jellyfinUserId:N}";

    private static string DiscordKeyFor(string discordUserId)
        => $"presence:discord:{discordUserId}";

    private const string IndexKey = "presence:index";

    /// <inheritdoc />
    public async Task<PresenceLink?> GetAsync(Guid jellyfinUserId, CancellationToken ct = default)
    {
        var json = await _secrets.GetAsync(KeyFor(jellyfinUserId), ct).ConfigureAwait(false);
        if (string.IsNullOrEmpty(json))
        {
            return null;
        }

        try
        {
            return JsonSerializer.Deserialize<PresenceLink>(json, JsonOptions);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    /// <inheritdoc />
    public async Task<PresenceLink?> GetByDiscordAsync(string discordUserId, CancellationToken ct = default)
    {
        if (string.IsNullOrEmpty(discordUserId))
        {
            return null;
        }

        var jfId = await _secrets.GetAsync(DiscordKeyFor(discordUserId), ct).ConfigureAwait(false);
        if (!Guid.TryParse(jfId, out var id))
        {
            return null;
        }

        return await GetAsync(id, ct).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async Task SetAsync(PresenceLink link, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(link);
        PresenceLink? displaced = null;
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            // Uniqueness: one Discord account, one Jellyfin user. When the
            // Discord id is already linked elsewhere the older link is
            // replaced (that user's presence clears via the Unlinked event).
            var existingByDiscord = await GetByDiscordAsync(link.DiscordUserId, ct).ConfigureAwait(false);
            if (existingByDiscord is not null &&
                existingByDiscord.JellyfinUserId != link.JellyfinUserId)
            {
                displaced = existingByDiscord;
                await RemoveLockedAsync(existingByDiscord, ct).ConfigureAwait(false);
            }

            var own = await GetAsync(link.JellyfinUserId, ct).ConfigureAwait(false);
            if (own is not null && own.DiscordUserId != link.DiscordUserId)
            {
                await _secrets.DeleteAsync(DiscordKeyFor(own.DiscordUserId), ct).ConfigureAwait(false);
            }

            var json = JsonSerializer.Serialize(link, JsonOptions);
            await _secrets.SetAsync(KeyFor(link.JellyfinUserId), json, ct).ConfigureAwait(false);
            await _secrets.SetAsync(DiscordKeyFor(link.DiscordUserId), link.JellyfinUserId.ToString("N"), ct).ConfigureAwait(false);
            await AddToIndexAsync(link.JellyfinUserId, ct).ConfigureAwait(false);
        }
        finally
        {
            _gate.Release();
        }

        // The displaced user's presence must clear immediately too — same
        // contract as an explicit unlink.
        if (displaced is not null)
        {
            Unlinked?.Invoke(displaced.JellyfinUserId);
        }

        Linked?.Invoke(link.JellyfinUserId);
    }

    /// <inheritdoc />
    public async Task<bool> DeleteAsync(Guid jellyfinUserId, CancellationToken ct = default)
    {
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        bool removed;
        try
        {
            var link = await GetAsync(jellyfinUserId, ct).ConfigureAwait(false);
            if (link is null)
            {
                removed = false;
            }
            else
            {
                await RemoveLockedAsync(link, ct).ConfigureAwait(false);
                removed = true;
            }
        }
        finally
        {
            _gate.Release();
        }

        if (removed)
        {
            Unlinked?.Invoke(jellyfinUserId);
        }

        return removed;
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<PresenceLink>> ListAsync(CancellationToken ct = default)
    {
        var json = await _secrets.GetAsync(IndexKey, ct).ConfigureAwait(false);
        List<Guid>? ids;
        try
        {
            ids = string.IsNullOrEmpty(json)
                ? null
                : JsonSerializer.Deserialize<List<Guid>>(json, JsonOptions);
        }
        catch (JsonException)
        {
            ids = null;
        }

        if (ids is null || ids.Count == 0)
        {
            return Array.Empty<PresenceLink>();
        }

        var links = new List<PresenceLink>(ids.Count);
        foreach (var id in ids)
        {
            var link = await GetAsync(id, ct).ConfigureAwait(false);
            if (link is not null)
            {
                // Admin/status surface: identities only — grants never ride
                // along (secrets-only-by-design, same as M2's secret API).
                links.Add(link with
                {
                    AccessToken = null,
                    RefreshToken = null,
                    GrantedAt = null,
                    ExpiresAt = null,
                });
            }
        }

        return links;
    }

    private async Task RemoveLockedAsync(PresenceLink link, CancellationToken ct)
    {
        await _secrets.DeleteAsync(KeyFor(link.JellyfinUserId), ct).ConfigureAwait(false);
        await _secrets.DeleteAsync(DiscordKeyFor(link.DiscordUserId), ct).ConfigureAwait(false);
        await RemoveFromIndexAsync(link.JellyfinUserId, ct).ConfigureAwait(false);
    }

    private async Task AddToIndexAsync(Guid id, CancellationToken ct)
    {
        var ids = await ReadIndexAsync(ct).ConfigureAwait(false);
        if (!ids.Contains(id))
        {
            ids.Add(id);
            await WriteIndexAsync(ids, ct).ConfigureAwait(false);
        }
    }

    private async Task RemoveFromIndexAsync(Guid id, CancellationToken ct)
    {
        var ids = await ReadIndexAsync(ct).ConfigureAwait(false);
        if (ids.Remove(id))
        {
            await WriteIndexAsync(ids, ct).ConfigureAwait(false);
        }
    }

    private async Task<List<Guid>> ReadIndexAsync(CancellationToken ct)
    {
        var json = await _secrets.GetAsync(IndexKey, ct).ConfigureAwait(false);
        if (string.IsNullOrEmpty(json))
        {
            return new List<Guid>();
        }

        try
        {
            return JsonSerializer.Deserialize<List<Guid>>(json, JsonOptions) ?? new List<Guid>();
        }
        catch (JsonException)
        {
            return new List<Guid>();
        }
    }

    private Task WriteIndexAsync(List<Guid> ids, CancellationToken ct)
        => _secrets.SetAsync(IndexKey, JsonSerializer.Serialize(ids, JsonOptions), ct);
}
