using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Jellyfin.Plugin.DiscoJelly.Music;

/// <summary>
/// Locates the ffmpeg/ffprobe binaries (M4.3/#41).
///
/// Order: configured override → Jellyfin's own bundled binary
/// (/usr/lib/jellyfin-ffmpeg — the official container ships ONLY this one,
/// it is not on PATH) → distro locations → PATH. Missing override paths are
/// logged and skipped, never fatal on their own.
/// </summary>
public interface IFfmpegLocator
{
    /// <summary>Resolve the ffmpeg executable path.</summary>
    /// <returns>Absolute (or PATH-resolvable) path to ffmpeg.</returns>
    /// <exception cref="FfmpegMissingException">Nothing usable found.</exception>
    string ResolveFfmpeg();

    /// <summary>Resolve ffprobe (sibling of ffmpeg preferred).</summary>
    /// <returns>Path, or null when unavailable — duration probing degrades
    /// to "unknown".</returns>
    string? ResolveFfprobe();
}

/// <inheritdoc />
public sealed class FfmpegLocator : IFfmpegLocator
{
    private static readonly string[] KnownPaths = OperatingSystem.IsWindows()
        ? new[]
        {
            @"C:\Program Files\Jellyfin\Server\ffmpeg.exe",
            @"C:\Program Files\ffmpeg\bin\ffmpeg.exe"
        }
        : new[]
        {
            "/usr/lib/jellyfin-ffmpeg/ffmpeg", // official jellyfin container/host
            "/usr/bin/ffmpeg",
            "/usr/local/bin/ffmpeg",
            "/opt/jellyfin-ffmpeg/ffmpeg"
        };

    private readonly Func<string, bool> _exists;
    private readonly string? _override;
    private readonly ILogger<FfmpegLocator> _log;

    /// <summary>
    /// Initializes a new instance of the <see cref="FfmpegLocator"/> class.
    /// </summary>
    /// <param name="overridePath">Configured explicit ffmpeg path (empty =
    /// auto-detect).</param>
    /// <param name="exists">File-existence probe (tests inject scripts).</param>
    /// <param name="logger">Logger.</param>
    public FfmpegLocator(
        string? overridePath = null,
        Func<string, bool>? exists = null,
        ILogger<FfmpegLocator>? logger = null)
    {
        _override = string.IsNullOrWhiteSpace(overridePath) ? null : overridePath;
        _exists = exists ?? File.Exists;
        _log = logger ?? NullLogger<FfmpegLocator>.Instance;
    }

    /// <inheritdoc />
    public string ResolveFfmpeg() => Resolve("ffmpeg", KnownPaths, required: true)!;

    /// <inheritdoc />
    public string? ResolveFfprobe()
    {
        var exeName = OperatingSystem.IsWindows() ? "ffprobe.exe" : "ffprobe";
        var siblings = new[]
        {
            Path.Combine(Path.GetDirectoryName(ResolveFfmpeg()) ?? string.Empty, exeName)
        };
        return Resolve(exeName, siblings, required: false);
    }

    private string? Resolve(string exeName, string[] candidates, bool required)
    {
        if (_override is { } configured)
        {
            // An explicitly configured path that does not exist is a
            // misconfiguration worth shouting about — but we still fall back
            // so the plugin keeps working after a bad edit.
            if (_exists(configured))
            {
                return configured;
            }

            _log.LogWarning(
                "Configured ffmpeg path {Path} does not exist — falling back to auto-detect",
                configured);
        }

        foreach (var path in candidates)
        {
            if (_exists(path))
            {
                return path;
            }
        }

        // PATH lookup as the last resort (host installs, dev machines).
        var pathVar = Environment.GetEnvironmentVariable("PATH") ?? string.Empty;
        foreach (var dir in pathVar.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
        {
            var candidate = Path.Combine(dir.Trim(), exeName);
            if (_exists(candidate))
            {
                return candidate;
            }
        }

        if (!required)
        {
            return null;
        }

        throw new FfmpegMissingException(
            $"ffmpeg not found (tried override '{_override ?? "<none>"}', " +
            $"{candidates.Length} known paths, and PATH). Install ffmpeg or set the " +
            "override path in the plugin configuration.");
    }
}
