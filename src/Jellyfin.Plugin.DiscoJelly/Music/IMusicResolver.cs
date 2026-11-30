using Jellyfin.Data.Enums;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.Audio;
using MediaBrowser.Controller.Library;
using Jellyfin.Plugin.DiscoJelly.Music.Voice;

namespace Jellyfin.Plugin.DiscoJelly.Music;

/// <summary>A file ffmpeg can read, resolved from a Jellyfin item.</summary>
/// <param name="Path">Filesystem path of the media.</param>
/// <param name="Duration">Known duration (null = unknown).</param>
public sealed record PlayableItem(string Path, TimeSpan? Duration);

/// <summary>
/// Library search + item resolution (M4.5/#43). Implemented by
/// <see cref="JellyfinMusicResolver"/> over ILibraryManager; unit tests
/// fake this to drive commands without a server.
/// </summary>
public interface IMusicResolver
{
    /// <summary>Search audio items by free text.</summary>
    /// <param name="query">User query.</param>
    /// <param name="limit">Max results.</param>
    /// <param name="ct">Cancellation.</param>
    /// <returns>Matching tracks (metadata only).</returns>
    Task<IReadOnlyList<QueueTrack>> SearchAsync(string query, int limit, CancellationToken ct);

    /// <summary>Pick a random audio item from the library (/random).</summary>
    /// <param name="ct">Cancellation.</param>
    /// <returns>Random track, or null when the library has no audio.</returns>
    Task<QueueTrack?> RandomAsync(CancellationToken ct);

    /// <summary>The linked user's favorites (/playliked).</summary>
    /// <param name="jellyfinUserId">Jellyfin user id (from the SSO link).</param>
    /// <param name="limit">Max results.</param>
    /// <param name="ct">Cancellation.</param>
    /// <returns>Liked audio tracks (empty when none / user missing).</returns>
    Task<IReadOnlyList<QueueTrack>> LikedAsync(Guid jellyfinUserId, int limit, CancellationToken ct);

    /// <summary>Resolve an item id to a playable file.</summary>
    /// <param name="itemId">Jellyfin item id (GUID string).</param>
    /// <param name="ct">Cancellation.</param>
    /// <returns>Playable, or null (unplayable: no local file, unsupported
    /// type, missing item — the caller records <c>Failed</c>).</returns>
    Task<PlayableItem?> ResolveAsync(string itemId, CancellationToken ct);
}

/// <summary>
/// Real resolver over Jellyfin's ILibraryManager: search maps Audio items
/// to <see cref="QueueTrack"/>s; resolution returns the on-disk path that
/// the pipeline feeds to ffmpeg. Items without a local path (pure network
/// streams) are unplayable in M4 — documented in the README (#46) as
/// "local/transcode sources only" and returned as null here.
/// </summary>
public sealed class JellyfinMusicResolver : IMusicResolver
{
    private readonly ILibraryManager _library;

    /// <summary>Initializes a new instance of the <see cref="JellyfinMusicResolver"/> class.</summary>
    /// <param name="library">Library manager.</param>
    public JellyfinMusicResolver(ILibraryManager library)
        => _library = library;

    /// <inheritdoc />
    public Task<IReadOnlyList<QueueTrack>> SearchAsync(string query, int limit, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();

        var result = _library.GetItemsResult(new InternalItemsQuery
        {
            SearchTerm = query,
            IncludeItemTypes = new[] { BaseItemKind.Audio },
            MediaTypes = new[] { MediaType.Audio },
            Recursive = true,
            Limit = Math.Clamp(limit, 1, 25)
        });

        var tracks = new List<QueueTrack>(result.Items.Count);
        foreach (var item in result.Items)
        {
            tracks.Add(ToTrack(item, requestedBy: string.Empty));
        }

        return Task.FromResult<IReadOnlyList<QueueTrack>>(tracks);
    }

    /// <inheritdoc />
    public Task<QueueTrack?> RandomAsync(CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();

        var total = _library.GetItemsResult(new InternalItemsQuery
        {
            IncludeItemTypes = new[] { BaseItemKind.Audio },
            MediaTypes = new[] { MediaType.Audio },
            Recursive = true,
            EnableTotalRecordCount = true
        }).TotalRecordCount;

        if (total <= 0)
        {
            return Task.FromResult<QueueTrack?>(null);
        }

        var page = _library.GetItemsResult(new InternalItemsQuery
        {
            IncludeItemTypes = new[] { BaseItemKind.Audio },
            MediaTypes = new[] { MediaType.Audio },
            Recursive = true,
            StartIndex = Random.Shared.Next(total),
            Limit = 1
        });

        return Task.FromResult<QueueTrack?>(
            page.Items.Count > 0 ? ToTrack(page.Items[0], string.Empty) : null);
    }

    /// <inheritdoc />
    public Task<IReadOnlyList<QueueTrack>> LikedAsync(Guid jellyfinUserId, int limit, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();

        var result = _library.GetItemsResult(new InternalItemsQuery
        {
            IncludeItemTypes = new[] { BaseItemKind.Audio },
            MediaTypes = new[] { MediaType.Audio },
            Recursive = true,
            IsFavorite = true,
            User = new Jellyfin.Database.Implementations.Entities.User(
                string.Empty, "discojelly", string.Empty)
                {
                    Id = jellyfinUserId
                },
            Limit = Math.Clamp(limit, 1, 25)
        });

        var tracks = new List<QueueTrack>(result.Items.Count);
        foreach (var item in result.Items)
        {
            tracks.Add(ToTrack(item, string.Empty));
        }

        return Task.FromResult<IReadOnlyList<QueueTrack>>(tracks);
    }

    /// <inheritdoc />
    public Task<PlayableItem?> ResolveAsync(string itemId, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();

        if (!Guid.TryParse(itemId, out var guid))
        {
            return Task.FromResult<PlayableItem?>(null);
        }

        if (_library.GetItemById(guid) is not Audio audio || string.IsNullOrEmpty(audio.Path))
        {
            return Task.FromResult<PlayableItem?>(null);
        }

        var duration = audio.RunTimeTicks is > 0
            ? TimeSpan.FromTicks(audio.RunTimeTicks.Value)
            : (TimeSpan?)null;
        return Task.FromResult<PlayableItem?>(new PlayableItem(audio.Path, duration));
    }

    private static QueueTrack ToTrack(BaseItem item, string requestedBy)
    {
        var audio = item as Audio;
        return new QueueTrack
        {
            ItemId = item.Id.ToString("N"),
            Title = item.Name ?? string.Empty,
            Artist = audio?.Artists is { Count: > 0 } artists ? artists[0] : null,
            Album = audio?.Album,
            Duration = audio?.RunTimeTicks is > 0
                ? TimeSpan.FromTicks(audio.RunTimeTicks.Value)
                : null,
            Kind = Presence.MediaKind.Song,
            RequestedBy = requestedBy,
            EnqueuedAt = DateTimeOffset.UtcNow
        };
    }
}
