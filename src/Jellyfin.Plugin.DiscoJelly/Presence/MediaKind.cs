namespace Jellyfin.Plugin.DiscoJelly.Presence;

/// <summary>
/// Media kinds that may publish presence (M3.2/#32). <see cref="Unknown"/>
/// is the deny-by-default bucket: the tracker maps anything that is not a
/// Movie/Episode/Song to it and the decision layer always skips it (M3.4/#34).
/// </summary>
public enum MediaKind
{
    /// <summary>Not a recognized playable kind — never publishes.</summary>
    Unknown = 0,

    /// <summary>Movie (type: Watching).</summary>
    Movie,

    /// <summary>Episode (type: Watching).</summary>
    Episode,

    /// <summary>Song / audio (type: Listening).</summary>
    Song,
}
