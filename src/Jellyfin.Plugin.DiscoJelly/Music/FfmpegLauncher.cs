using System.Diagnostics;
using System.Text;

namespace Jellyfin.Plugin.DiscoJelly.Music;

/// <summary>One started ffmpeg process (M4.3/#41). Tests script this
/// interface; the real implementation wraps <see cref="Process"/>.</summary>
public interface IRunningFfmpeg : IDisposable
{
    /// <summary>Pipe of raw PCM stdout (the audio we forward).</summary>
    Stream Stdout { get; }

    /// <summary>Completes with the process exit code.</summary>
    Task<int> Exited { get; }

    /// <summary>Last stderr output (bounded) — error classification input.</summary>
    string StderrTail { get; }

    /// <summary>Kill the process (and its tree). Idempotent, never throws
    /// for an already-exited process.</summary>
    void Kill();
}

/// <summary>Starts ffmpeg with an argument list (no shell, no quoting
/// problems — <c>ProcessStartInfo.ArgumentList</c> handles escaping).</summary>
public interface IFfmpegLauncher
{
    /// <summary>Spawn the process.</summary>
    /// <param name="executable">ffmpeg binary (resolved by the locator).</param>
    /// <param name="args">Full argument list (executable excluded).</param>
    /// <returns>The running process.</returns>
    IRunningFfmpeg Start(string executable, IReadOnlyList<string> args);
}

/// <inheritdoc />
public sealed class FfmpegLauncher : IFfmpegLauncher
{
    private const int StderrCap = 8 * 1024; // keep the last 8 KB only

    /// <inheritdoc />
    public IRunningFfmpeg Start(string executable, IReadOnlyList<string> args)
    {
        var psi = new ProcessStartInfo
        {
            FileName = executable,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true
        };
        foreach (var arg in args)
        {
            psi.ArgumentList.Add(arg);
        }

        var process = new Process { StartInfo = psi, EnableRaisingEvents = true };
        try
        {
            if (!process.Start())
            {
                throw new TranscodeException(TranscodeError.FfmpegNotFound, $"failed to start {executable}");
            }
        }
        catch (System.ComponentModel.Win32Exception ex)
        {
            process.Dispose();
            throw new TranscodeException(TranscodeError.FfmpegNotFound, ex.Message);
        }

        return new RunningFfmpeg(process);
    }

    private sealed class RunningFfmpeg : IRunningFfmpeg
    {
        private readonly Process _process;
        private readonly StringBuilder _stderr = new();
        private readonly object _stderrGate = new();
        private readonly TaskCompletionSource<int> _exited = new(
            TaskCreationOptions.RunContinuationsAsynchronously);

        public RunningFfmpeg(Process process)
        {
            _process = process;

            // Bounded stderr pump: retain only the tail (that is all the
            // classifier needs — ffmpeg can be chatty).
            _process.ErrorDataReceived += (_, e) =>
            {
                if (e.Data is null)
                {
                    return;
                }

                lock (_stderrGate)
                {
                    _stderr.Append(e.Data).Append('\n');
                    if (_stderr.Length > StderrCap)
                    {
                        _stderr.Remove(0, _stderr.Length - StderrCap);
                    }
                }
            };
            _process.BeginErrorReadLine();

            _process.Exited += (_, _) =>
            {
                try
                {
                    _exited.TrySetResult(_process.ExitCode);
                }
                catch (InvalidOperationException)
                {
                    _exited.TrySetResult(-1);
                }
            };

            // Cover the race where the process exited before we attached.
            if (_process.HasExited)
            {
                _exited.TrySetResult(_process.ExitCode);
            }
        }

        public Stream Stdout => _process.StandardOutput.BaseStream;

        public Task<int> Exited => _exited.Task;

        public string StderrTail
        {
            get
            {
                lock (_stderrGate)
                {
                    return _stderr.ToString();
                }
            }
        }

        public void Kill()
        {
            try
            {
                if (!_process.HasExited)
                {
                    _process.Kill(entireProcessTree: true);
                }
            }
            catch (Exception)
            {
                // Already gone, or access denied racing exit — the caller's
                // intent (process not running) is satisfied either way.
            }
        }

        public void Dispose()
        {
            Kill();
            _process.Dispose();
        }
    }
}
