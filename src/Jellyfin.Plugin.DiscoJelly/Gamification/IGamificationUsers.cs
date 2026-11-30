using MediaBrowser.Controller.Library;

namespace Jellyfin.Plugin.DiscoJelly.Gamification;

/// <summary>
/// Resolves display names for leaderboard rows (issue #51). Tests inject a
/// dictionary fake so ranking logic stays pure.
/// </summary>
public interface IGamificationUsers
{
    /// <summary>Jellyfin username, or a short id fallback when unknown.</summary>
    string DisplayNameOf(Guid userId);
}

/// <summary>
/// <see cref="IGamificationUsers"/> backed by Jellyfin's user manager.
/// </summary>
public sealed class LibraryUsers : IGamificationUsers
{
    private readonly IUserManager _users;

    /// <summary>Initializes a new instance of the <see cref="LibraryUsers"/> class.</summary>
    /// <param name="users">Jellyfin user manager.</param>
    public LibraryUsers(IUserManager users) => _users = users;

    /// <inheritdoc />
    public string DisplayNameOf(Guid userId)
    {
        var user = _users.GetUserById(userId);
        if (user is not null && !string.IsNullOrWhiteSpace(user.Username))
        {
            return user.Username;
        }

        // Deleted/unknown user: short id, never the full guid.
        return "user-" + userId.ToString("N")[..8];
    }
}
