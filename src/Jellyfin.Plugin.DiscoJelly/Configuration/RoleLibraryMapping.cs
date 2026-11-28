namespace Jellyfin.Plugin.DiscoJelly.Configuration;

/// <summary>
/// One Discord role → set of Jellyfin library IDs (M2, issue #28).
/// Role IDs are strings because Discord snowflakes exceed 2^53 and would
/// be corrupted by browser JSON round-trips; they are parsed to
/// <see cref="ulong"/> at use sites. Library IDs are Jellyfin item GUIDs.
/// </summary>
public class RoleLibraryMapping
{
    /// <summary>Discord role snowflake (string, digits only).</summary>
    public string RoleId { get; set; } = string.Empty;

    /// <summary>Jellyfin library (item) IDs granted by this role.</summary>
    public List<string> LibraryIds { get; set; } = new();
}
