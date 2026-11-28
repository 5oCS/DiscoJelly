using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.DiscoJelly.Sso;

/// <summary>
/// One Jellyfin ↔ Discord account link (M2, issues #26/#27/#28).
/// </summary>
public sealed class LinkEntry
{
    /// <summary>Jellyfin user GUID.</summary>
    public Guid JellyfinUserId { get; set; }

    /// <summary>Discord user snowflake (string: exceeds 2^53).</summary>
    public string DiscordId { get; set; } = string.Empty;

    /// <summary>Discord username at link time (display aid only).</summary>
    public string DiscordUsername { get; set; } = string.Empty;

    /// <summary>
    /// The user's <c>AuthenticationProviderId</c> before DiscoJelly took
    /// over password auth, so turning SSO-only off can restore it
    /// (M2, issue #27). Null when the provider was never changed.
    /// </summary>
    public string? OriginalProviderId { get; set; }

    /// <summary>When the link was created (UTC).</summary>
    public DateTimeOffset LinkedAt { get; set; }
}

/// <summary>
/// Durable Jellyfin ↔ Discord link storage (M2, issues #26/#27/#28).
/// A JSON file inside the plugin data directory — a temporary home until
/// M6 introduces the shared schema (per issue #26). Writes are serialized
/// through a lock; reads take a snapshot under the same lock so callers
/// never observe a torn file.
/// </summary>
public interface ILinkStore
{
    /// <summary>Creates or updates a link (idempotent per Jellyfin user).</summary>
    Task<LinkEntry> LinkAsync(
        Guid jellyfinUserId,
        string discordId,
        string discordUsername,
        string? originalProviderId,
        CancellationToken cancellationToken = default);

    /// <summary>Finds the link for a Jellyfin user; null when unlinked.</summary>
    Task<LinkEntry?> FindByJellyfinUserAsync(Guid jellyfinUserId, CancellationToken cancellationToken = default);

    /// <summary>Finds the link for a Discord user; null when unlinked.</summary>
    Task<LinkEntry?> FindByDiscordUserAsync(string discordId, CancellationToken cancellationToken = default);

    /// <summary>Removes the link for a Jellyfin user (no-op when absent).</summary>
    Task UnlinkAsync(Guid jellyfinUserId, CancellationToken cancellationToken = default);

    /// <summary>Returns all stored links (used by the periodic role reconciler).</summary>
    Task<IReadOnlyList<LinkEntry>> GetAllAsync(CancellationToken cancellationToken = default);
}

/// <inheritdoc />
public sealed class LinkStore : ILinkStore
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
    };

    private readonly object _gate = new();
    private readonly Func<string> _dataDirectory;
    private readonly ILogger<LinkStore> _logger;
    private List<LinkEntry> _entries = new();
    private string? _path;
    private bool _loaded;

    /// <summary>
    /// Initializes a new instance of the <see cref="LinkStore"/> class.
    /// </summary>
    /// <param name="logger">Logger.</param>
    /// <param name="dataDirectory">
    /// Resolves the plugin data directory lazily (the plugin instance is
    /// owned by the plugin loader, not by DI — same posture as the
    /// SecretStore).
    /// </param>
    public LinkStore(ILogger<LinkStore> logger, Func<string> dataDirectory)
    {
        ArgumentNullException.ThrowIfNull(logger);
        ArgumentNullException.ThrowIfNull(dataDirectory);
        _logger = logger;
        _dataDirectory = dataDirectory;
        // No disk I/O here: the authentication provider chain resolves this
        // singleton while the server builds UserManager — BEFORE the plugin
        // loader has created Plugin.Instance (M2 container-test lesson).
        // The path is resolved on first use instead.
    }

    private string Path
    {
        get
        {
            if (_path is null)
            {
                var dataPath = _dataDirectory();
                ArgumentException.ThrowIfNullOrEmpty(dataPath);
                Directory.CreateDirectory(dataPath);
                _path = System.IO.Path.Combine(dataPath, "sso-links.json");
            }

            return _path;
        }
    }

    private void EnsureLoaded()
    {
        lock (_gate)
        {
            if (_loaded)
            {
                return;
            }

            _loaded = true;
            Load();
        }
    }

    /// <inheritdoc />
    public Task<LinkEntry> LinkAsync(
        Guid jellyfinUserId,
        string discordId,
        string discordUsername,
        string? originalProviderId,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrEmpty(discordId);
        cancellationToken.ThrowIfCancellationRequested();
        EnsureLoaded();

        lock (_gate)
        {
            var entry = _entries.Find(e => e.JellyfinUserId == jellyfinUserId);
            if (entry is null)
            {
                entry = new LinkEntry { JellyfinUserId = jellyfinUserId };
                _entries.Add(entry);
            }

            entry.DiscordId = discordId;
            entry.DiscordUsername = discordUsername;
            entry.OriginalProviderId ??= originalProviderId;
            entry.LinkedAt = DateTimeOffset.UtcNow;
            Save();
            return Task.FromResult(entry);
        }
    }

    /// <inheritdoc />
    public Task<LinkEntry?> FindByJellyfinUserAsync(Guid jellyfinUserId, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        EnsureLoaded();
        lock (_gate)
        {
            return Task.FromResult(_entries.Find(e => e.JellyfinUserId == jellyfinUserId));
        }
    }

    /// <inheritdoc />
    public Task<LinkEntry?> FindByDiscordUserAsync(string discordId, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrEmpty(discordId);
        cancellationToken.ThrowIfCancellationRequested();
        EnsureLoaded();
        lock (_gate)
        {
            return Task.FromResult(_entries.Find(e => e.DiscordId == discordId));
        }
    }

    /// <inheritdoc />
    public Task UnlinkAsync(Guid jellyfinUserId, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        EnsureLoaded();
        lock (_gate)
        {
            if (_entries.RemoveAll(e => e.JellyfinUserId == jellyfinUserId) > 0)
            {
                Save();
            }

            return Task.CompletedTask;
        }
    }

    /// <inheritdoc />
    public Task<IReadOnlyList<LinkEntry>> GetAllAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        EnsureLoaded();
        lock (_gate)
        {
            IReadOnlyList<LinkEntry> snapshot = _entries.ToList();
            return Task.FromResult(snapshot);
        }
    }

    private void Load()
    {
        lock (_gate)
        {
            try
            {
                if (File.Exists(Path))
                {
                    var json = File.ReadAllText(Path);
                    _entries = JsonSerializer.Deserialize<List<LinkEntry>>(json, JsonOptions) ?? new List<LinkEntry>();
                }
            }
            catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException)
            {
                // Fail-safe, mirroring the SecretStore posture: a corrupt
                // link file must never block login — but losing links is
                // visible, so log loudly.
                _logger.LogError(ex, "Corrupt SSO link store at {Path}; starting empty.", Path);
                _entries = new List<LinkEntry>();
            }
        }
    }

    private void Save()
    {
        var tmp = Path + ".tmp";
        File.WriteAllText(tmp, JsonSerializer.Serialize(_entries, JsonOptions));
        File.Move(tmp, Path, overwrite: true);
    }
}
