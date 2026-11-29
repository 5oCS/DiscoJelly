using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Jellyfin.Plugin.DiscoJelly.Music;

/// <summary>
/// Named per-guild playlists (M4.6/#44), JSON-file persistence.
///
/// <b>M5 note:</b> when the SQLite milestone lands, this adapter is the swap
/// point — the issue specifies a <c>saved_queues</c> table; the interface
/// surface here (Save/Load/List per guild) maps 1:1 onto that schema and no
/// caller changes. The JSON file lives under Jellyfin's data path
/// (<c>DiscoJelly/playlists.json</c>) and is written atomically
/// (temp file + rename) so a crash mid-save can't truncate the store.
/// </summary>
public sealed class PlaylistStore
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
    };

    private readonly string _path;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly ILogger<PlaylistStore> _log;

    /// <summary>Initializes a new instance of the <see cref="PlaylistStore"/> class.</summary>
    /// <param name="path">JSON file path (tests point at temp files).</param>
    /// <param name="logger">Logger.</param>
    public PlaylistStore(string path, ILogger<PlaylistStore>? logger = null)
    {
        _path = path;
        _log = logger ?? NullLogger<PlaylistStore>.Instance;
    }

    /// <summary>Playlist names for the guild, sorted.</summary>
    /// <param name="guildId">Guild.</param>
    /// <param name="ct">Cancellation.</param>
    /// <returns>Names.</returns>
    public async Task<IReadOnlyList<string>> ListAsync(ulong guildId, CancellationToken ct = default)
    {
        var all = await ReadAsync(ct).ConfigureAwait(false);
        return all.TryGetValue(GuildKey(guildId), out var maps)
            ? maps.Keys.OrderBy(n => n, StringComparer.Ordinal).ToList()
            : new List<string>();
    }

    /// <summary>Save (create or overwrite) a named playlist.</summary>
    /// <param name="guildId">Guild.</param>
    /// <param name="name">Playlist name.</param>
    /// <param name="tracks">Tracks to store.</param>
    /// <param name="ct">Cancellation.</param>
    /// <returns>Task.</returns>
    public async Task SaveAsync(
        ulong guildId,
        string name,
        IReadOnlyList<QueueTrack> tracks,
        CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var all = await ReadAsync(ct).ConfigureAwait(false);
            if (!all.TryGetValue(GuildKey(guildId), out var maps))
            {
                maps = new Dictionary<string, List<QueueTrack>>(StringComparer.OrdinalIgnoreCase);
                all[GuildKey(guildId)] = maps;
            }

            maps[name] = tracks.ToList();
            await WriteAsync(all, ct).ConfigureAwait(false);
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>Load a named playlist; null when it does not exist.</summary>
    /// <param name="guildId">Guild.</param>
    /// <param name="name">Playlist name.</param>
    /// <param name="ct">Cancellation.</param>
    /// <returns>Tracks or null.</returns>
    public async Task<IReadOnlyList<QueueTrack>?> LoadAsync(
        ulong guildId,
        string name,
        CancellationToken ct = default)
    {
        var all = await ReadAsync(ct).ConfigureAwait(false);
        if (all.TryGetValue(GuildKey(guildId), out var maps)
            && maps.TryGetValue(name, out var tracks))
        {
            return tracks;
        }

        return null;
    }

    private static string GuildKey(ulong guildId)
        => guildId.ToString(System.Globalization.CultureInfo.InvariantCulture);

    private async Task<Dictionary<string, Dictionary<string, List<QueueTrack>>>> ReadAsync(CancellationToken ct)
    {
        try
        {
            if (!File.Exists(_path))
            {
                return new(StringComparer.Ordinal);
            }

            await using var stream = File.OpenRead(_path);
            var data = await JsonSerializer
                .DeserializeAsync<Dictionary<string, Dictionary<string, List<QueueTrack>>>>(
                    stream, JsonOptions, ct)
                .ConfigureAwait(false);
            return data ?? new(StringComparer.Ordinal);
        }
        catch (Exception ex) when (ex is JsonException or IOException)
        {
            _log.LogWarning(ex, "Playlist store unreadable at {Path} — starting empty", _path);
            return new(StringComparer.Ordinal);
        }
    }

    private async Task WriteAsync(
        Dictionary<string, Dictionary<string, List<QueueTrack>>> all,
        CancellationToken ct)
    {
        var directory = Path.GetDirectoryName(_path);
        if (!string.IsNullOrEmpty(directory))
        {
            Directory.CreateDirectory(directory);
        }

        var tmp = _path + ".tmp";
        await using (var stream = File.Create(tmp))
        {
            await JsonSerializer.SerializeAsync(stream, all, JsonOptions, ct).ConfigureAwait(false);
        }

        File.Move(tmp, _path, overwrite: true);
    }
}
