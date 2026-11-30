using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.Movies;
using MediaBrowser.Controller.Entities.TV;

namespace Jellyfin.Plugin.DiscoJelly.Gamification;

/// <summary>
/// What kind of item something is, for metric computation (issue #50).
/// </summary>
public enum AchievementItemKind
{
    /// <summary>Neither movie nor episode (concerts, videos, …).</summary>
    Other,

    /// <summary>A movie.</summary>
    Movie,

    /// <summary>An episode of a series.</summary>
    Episode,
}

/// <summary>
/// Resolves item kinds / series membership for achievement metrics. The
/// production implementation reads the Jellyfin library; tests inject a
/// dictionary-backed fake so metric logic stays pure.
/// </summary>
public interface IGamificationItemInfo
{
    /// <summary>Kind of the item; <see cref="AchievementItemKind.Other"/> when unknown.</summary>
    AchievementItemKind KindOf(Guid itemId);

    /// <summary>Owning series of an episode, null when not an episode.</summary>
    Guid? SeriesIdOf(Guid itemId);

    /// <summary>Display title for continue-watching rows (M5.6/#52).</summary>
    string TitleOf(Guid itemId);
}

/// <summary>
/// <see cref="IGamificationItemInfo"/> backed by <c>ILibraryManager</c>.
/// </summary>
public sealed class LibraryItemInfo : IGamificationItemInfo
{
    private readonly MediaBrowser.Controller.Library.ILibraryManager _library;

    /// <summary>Initializes a new instance of the <see cref="LibraryItemInfo"/> class.</summary>
    /// <param name="library">Jellyfin library manager.</param>
    public LibraryItemInfo(MediaBrowser.Controller.Library.ILibraryManager library)
        => _library = library;

    /// <inheritdoc />
    public AchievementItemKind KindOf(Guid itemId)
    {
        var item = _library.GetItemById(itemId);
        return item switch
        {
            Episode => AchievementItemKind.Episode,
            Movie => AchievementItemKind.Movie,
            _ => AchievementItemKind.Other,
        };
    }

    /// <inheritdoc />
    public Guid? SeriesIdOf(Guid itemId)
    {
        if (_library.GetItemById(itemId) is Episode episode)
        {
            return episode.SeriesId;
        }

        return null;
    }

    /// <inheritdoc />
    public string TitleOf(Guid itemId)
        => _library.GetItemById(itemId)?.Name is { Length: > 0 } name
            ? name
            : "Unknown item";
}
