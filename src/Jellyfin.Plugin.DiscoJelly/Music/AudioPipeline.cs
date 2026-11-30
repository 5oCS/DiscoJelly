using System.Diagnostics;
using System.Globalization;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Jellyfin.Plugin.DiscoJelly.Music;

/// <summary>Runtime knobs for one pipeline run (M4.3/#41).</summary>
public sealed class PlaybackControls
{
    private volatile bool _paused;

    /// <summary>
    /// Pause semantics (documented behavior, covered by tests):
    /// <b>paused = stop draining ffmpeg's stdout</b>. The transcoder blocks
    /// on the full pipe (backpressure), nothing new reaches Discord, and
    /// resume simply continues reading. No seek, no restart — the pipe
    /// position is preserved, so playback continues where it stopped.
    /// </summary>
    public bool IsPaused
    {
        get => _paused;
        set => _paused = value;
    }
}

/// <summary>One pipeline run: which file, what volume, progress callback.</summary>
public sealed class AudioPipelineRequest
{
    /// <summary>Absolute path (or ffmpeg-readable URL) of the source.</summary>
    public required string InputPath { get; init; }

    /// <summary>Volume percent applied as <c>-filter:a volume=…</c> when !=
    /// 100 (clamped 0-200).</summary>
    public int VolumePercent { get; init; } = 100;

    /// <summary>Called after each chunk written to the sink (bytes) — feeds
    /// the idle-touch/progress hooks without coupling the pipeline to the
    /// connection layer.</summary>
    public Action<long>? OnAudioBytes { get; init; }
}

/// <summary>
/// ffmpeg → raw PCM pipeline (M4.3/#41): argument building, error
/// classification, duration probing, and a cancellable copy loop with
/// pause-via-backpressure.
/// </summary>
public sealed class AudioPipeline
{
    private const int ReadChunk = 3840; // 20 ms of 48 kHz stereo s16le

    private readonly IFfmpegLocator _locator;
    private readonly IFfmpegLauncher _launcher;
    private readonly ILogger<AudioPipeline> _log;

    /// <summary>
    /// Initializes a new instance of the <see cref="AudioPipeline"/> class.
    /// </summary>
    /// <param name="locator">ffmpeg locator.</param>
    /// <param name="launcher">Process launcher (faked in tests).</param>
    /// <param name="logger">Logger.</param>
    public AudioPipeline(
        IFfmpegLocator locator,
        IFfmpegLauncher launcher,
        ILogger<AudioPipeline>? logger = null)
    {
        _locator = locator;
        _launcher = launcher;
        _log = logger ?? NullLogger<AudioPipeline>.Instance;
    }

    /// <summary>
    /// Builds the ffmpeg argument list: decode input, drop video, emit
    /// 48 kHz stereo s16le on stdout, optional volume filter. Pure — the
    /// unit tests pin this against paths with spaces and volume on/off.
    /// </summary>
    /// <param name="inputPath">Source path/URL.</param>
    /// <param name="volumePercent">0-200; 100 adds no filter.</param>
    /// <returns>Argument list (executable excluded).</returns>
    public static IReadOnlyList<string> BuildArgs(string inputPath, int volumePercent)
    {
        var args = new List<string>
        {
            "-nostdin", "-hide_banner", "-loglevel", "error",
            "-i", inputPath,
            "-vn"
        };

        var volume = Math.Clamp(volumePercent, 0, 200);
        if (volume != 100)
        {
            // Output-side filter: after inputs/options, before the output.
            args.Add("-filter:a");
            args.Add(string.Create(CultureInfo.InvariantCulture, $"volume={volume / 100.0:0.##}"));
        }

        args.AddRange(new[]
        {
            "-f", "s16le", "-acodec", "pcm_s16le",
            "-ar", "48000", "-ac", "2",
            "-" // stdout
        });
        return args;
    }

    /// <summary>Classifies an ffmpeg failure from its exit code and stderr
    /// tail. Pure — table-tested across the known patterns. Callers should
    /// only invoke it for exit != 0; success maps to
    /// <see cref="TranscodeError.ProcessCrashed"/> as a misuse guard.</summary>
    /// <param name="exitCode">Process exit code.</param>
    /// <param name="stderr">Stderr tail.</param>
    /// <returns>Classification.</returns>
    public static TranscodeError Classify(int exitCode, string stderr)
    {
        if (exitCode == 0)
        {
            return TranscodeError.ProcessCrashed;
        }

        var text = stderr ?? string.Empty;
        if (ContainsAny(text, "Unknown encoder", "Unknown decoder", "encoder not found", "decoder not found"))
        {
            return TranscodeError.MissingCodec;
        }

        if (ContainsAny(
                text,
                "No such file or directory",
                "Invalid data found",
                "moov atom not found",
                "Error opening input",
                "Server returned 4",
                "Server returned 5",
                "Connection refused",
                "Permission denied",
                "format not recognized",
                "could not find codec parameters"))
        {
            return TranscodeError.BadInput;
        }

        if (exitCode == 127 || text.Contains("not found", StringComparison.OrdinalIgnoreCase))
        {
            return TranscodeError.FfmpegNotFound;
        }

        return TranscodeError.ProcessCrashed;
    }

    /// <summary>
    /// Runs ffmpeg for <paramref name="request"/> and forwards raw PCM into
    /// <paramref name="pcmSink"/>. Returns normally on EOF-success; throws a
    /// classified <see cref="TranscodeException"/>, or
    /// <see cref="OperationCanceledException"/> after killing the process.
    /// </summary>
    /// <param name="request">What to play, at what volume.</param>
    /// <param name="pcmSink">Destination (Discord PCM stream).</param>
    /// <param name="controls">Pause switch (live).</param>
    /// <param name="ct">Cancellation — aborts the process, does not wait for
    /// EOF.</param>
    /// <returns>Task.</returns>
    public async Task RunAsync(
        AudioPipelineRequest request,
        Stream pcmSink,
        PlaybackControls controls,
        CancellationToken ct)
    {
        var executable = _locator.ResolveFfmpeg();
        var args = BuildArgs(request.InputPath, request.VolumePercent);

        using var proc = _launcher.Start(executable, args);
        try
        {
            var buffer = new byte[ReadChunk];
            while (true)
            {
                ct.ThrowIfCancellationRequested();

                if (controls.IsPaused)
                {
                    // Backpressure pause: don't read; ffmpeg blocks on the
                    // full pipe. Cheap poll so resume is responsive.
                    await Task.Delay(25, ct).ConfigureAwait(false);
                    continue;
                }

                var read = await proc.Stdout.ReadAsync(buffer.AsMemory(), ct).ConfigureAwait(false);
                if (read == 0)
                {
                    break; // EOF — encoder finished
                }

                await pcmSink.WriteAsync(buffer.AsMemory(0, read), ct).ConfigureAwait(false);
                request.OnAudioBytes?.Invoke(read);
            }

            var exit = await proc.Exited.ConfigureAwait(false);
            if (exit != 0)
            {
                var error = Classify(exit, proc.StderrTail);
                _log.LogWarning("ffmpeg exited {Code} ({Error}): {Tail}", exit, error, Tail(proc.StderrTail));
                throw new TranscodeException(error, Tail(proc.StderrTail));
            }
        }
        catch (OperationCanceledException)
        {
            proc.Kill();
            throw;
        }
    }

    /// <summary>Probes media duration via ffprobe (JSON output). Returns
    /// null when ffprobe is unavailable or the duration is unknown —
    /// callers treat null as "unknown", never as zero.</summary>
    /// <param name="inputPath">Source path/URL.</param>
    /// <param name="ct">Cancellation.</param>
    /// <returns>Duration or null.</returns>
    public async Task<TimeSpan?> ProbeDurationAsync(string inputPath, CancellationToken ct)
    {
        var ffprobe = _locator.ResolveFfprobe();
        if (ffprobe is null)
        {
            return null;
        }

        var psi = new ProcessStartInfo
        {
            FileName = ffprobe,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true
        };
        foreach (var a in new[] { "-v", "error", "-show_entries", "format=duration", "-of", "json", inputPath })
        {
            psi.ArgumentList.Add(a);
        }

        using var proc = Process.Start(psi)
            ?? throw new TranscodeException(TranscodeError.FfmpegNotFound, ffprobe);
        string stdout;
        try
        {
            stdout = await proc.StandardOutput.ReadToEndAsync(ct).ConfigureAwait(false);
            _ = await proc.StandardError.ReadToEndAsync(ct).ConfigureAwait(false);
            proc.WaitForExit();
        }
        catch (OperationCanceledException)
        {
            try
            {
                proc.Kill(entireProcessTree: true);
            }
            catch (Exception)
            {
                // racing exit — fine
            }

            throw;
        }

        var match = Regex.Match(stdout, "\"duration\"\\s*:\\s*\"([0-9.]+)\"");
        if (!match.Success
            || !double.TryParse(match.Groups[1].Value, NumberStyles.Float, CultureInfo.InvariantCulture, out var seconds))
        {
            return null;
        }

        return TimeSpan.FromSeconds(seconds);
    }

    private static bool ContainsAny(string text, params string[] needles)
    {
        foreach (var needle in needles)
        {
            if (text.Contains(needle, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    private static string Tail(string s)
        => s.Length <= 600 ? s : s[^600..];
}
