namespace Jellyfin.Plugin.DiscoJelly.Music;

/// <summary>
/// Failure taxonomy for the transcode pipeline (M4.3/#41). Every failure the
/// pipeline surfaces is one of these — no raw exit codes escape, so callers
/// can map errors to user-facing messages.
/// </summary>
public enum TranscodeError
{
    /// <summary>The ffmpeg binary could not be located or started.</summary>
    FfmpegNotFound,

    /// <summary>Input unreadable/invalid (missing file, corrupt container,
    /// permission, bad URL).</summary>
    BadInput,

    /// <summary>The local ffmpeg build lacks a required encoder/decoder.</summary>
    MissingCodec,

    /// <summary>ffmpeg died for an unclassified reason (exit != 0, no
    /// recognizable stderr pattern).</summary>
    ProcessCrashed
}

/// <summary>Thrown when the transcode pipeline fails; carries the
/// <see cref="TranscodeError"/> classification plus the stderr tail.</summary>
public sealed class TranscodeException : Exception
{
    /// <summary>
    /// Initializes a new instance of the <see cref="TranscodeException"/> class.
    /// </summary>
    /// <param name="error">Classification.</param>
    /// <param name="detail">What we saw (stderr tail / message).</param>
    public TranscodeException(TranscodeError error, string detail)
        : base($"ffmpeg failed ({error}): {detail}")
    {
        Error = error;
        Detail = detail;
    }

    /// <summary>Classification.</summary>
    public TranscodeError Error { get; }

    /// <summary>Raw detail (stderr tail).</summary>
    public string Detail { get; }
}

/// <summary>Thrown by the locator when no usable ffmpeg was found.</summary>
public sealed class FfmpegMissingException : Exception
{
    /// <summary>
    /// Initializes a new instance of the <see cref="FfmpegMissingException"/> class.
    /// </summary>
    /// <param name="message">Human message listing the paths tried.</param>
    public FfmpegMissingException(string message)
        : base(message)
    {
    }
}
