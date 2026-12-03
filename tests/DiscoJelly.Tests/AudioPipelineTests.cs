using System.Text;
using Jellyfin.Plugin.DiscoJelly.Music;

namespace DiscoJelly.Tests;

/// <summary>
/// M4.3 (#41): argument building, error classification, locator policy,
/// pause semantics, cancellation-kills, and (when the host has ffmpeg, as
/// this dev box does) a real round-trip: sine → ffmpeg → PCM → sink.
/// </summary>
public sealed class AudioPipelineTests
{
    // ---------------------------------------------------------------- args

    [Fact]
    public void BuildArgs_DropsVideo_EmitsStereo48kToStdout()
    {
        var args = AudioPipeline.BuildArgs("/media/My Movie (2026).mkv", volumePercent: 100);

        Assert.Equal(
            new[]
            {
                "-nostdin", "-hide_banner", "-loglevel", "error",
                "-i", "/media/My Movie (2026).mkv",
                "-vn",
                "-f", "s16le", "-acodec", "pcm_s16le",
                "-ar", "48000", "-ac", "2",
                "-"
            },
            args);
        Assert.DoesNotContain(args, a => a.StartsWith("-filter", StringComparison.Ordinal));
    }

    [Fact]
    public void BuildArgs_VolumeOffDefault_NoFilter()
    {
        var args = AudioPipeline.BuildArgs("/x.flac", 100);
        Assert.DoesNotContain("-filter:a", args);
    }

    [Fact]
    public void BuildArgs_HalfVolume_AddsInvariantCultureFilter()
    {
        var args = AudioPipeline.BuildArgs("/x.flac", 50).ToArray();
        var filterAt = Array.IndexOf(args, "-filter:a");
        Assert.True(filterAt > 0);
        Assert.Equal("volume=0.5", args[filterAt + 1]); // dot decimal regardless of culture

        // filter must sit after -i and before the '-' output
        Assert.True(filterAt > Array.IndexOf(args, "-i"));
        Assert.True(filterAt < Array.IndexOf(args, "-"));
    }

    [Fact]
    public void BuildArgs_VolumeClamped()
    {
        var args = AudioPipeline.BuildArgs("/x", 999).ToArray();
        var value = args[Array.IndexOf(args, "-filter:a") + 1];
        Assert.Equal("volume=2", value);
    }

    // ------------------------------------------------------- classification

    [Theory]
    [InlineData(1, "Unknown encoder 'foo'", TranscodeError.MissingCodec)]
    [InlineData(1, "Unknown decoder 'ape'", TranscodeError.MissingCodec)]
    [InlineData(1, "/media/gone.mkv: No such file or directory", TranscodeError.BadInput)]
    [InlineData(1, "moov atom not found", TranscodeError.BadInput)]
    [InlineData(1, "Invalid data found when processing input", TranscodeError.BadInput)]
    [InlineData(1, "Server returned 404 Not Found", TranscodeError.BadInput)]
    [InlineData(1, "Permission denied", TranscodeError.BadInput)]
    [InlineData(127, "ffmpeg: command not found", TranscodeError.FfmpegNotFound)]
    [InlineData(1, "Segmentation fault", TranscodeError.ProcessCrashed)]
    public void Classify_MapsKnownPatterns(int exit, string stderr, TranscodeError expected)
        => Assert.Equal(expected, AudioPipeline.Classify(exit, stderr));

    [Fact]
    public void Classify_SuccessCode_IsMisuseGuard()
        => Assert.Equal(TranscodeError.ProcessCrashed, AudioPipeline.Classify(0, ""));

    // ----------------------------------------------------------- locator

    [Fact]
    public void Locator_OverrideWins_WhenFileExists()
    {
        var locator = new FfmpegLocator(overridePath: "/custom/ffmpeg", exists: p => p == "/custom/ffmpeg");
        Assert.Equal("/custom/ffmpeg", locator.ResolveFfmpeg());
    }

    [Fact]
    public void Locator_BrokenOverride_FallsBackToKnownPaths()
    {
        // Platform-neutral: any candidate that is not the broken override
        // matches (KnownPaths differs on Windows — CI lesson).
        var locator = new FfmpegLocator(
            overridePath: "/broken/ffmpeg",
            exists: p => !p.Contains("broken") && p.Contains("ffmpeg"));
        var resolved = locator.ResolveFfmpeg();
        Assert.NotEqual("/broken/ffmpeg", resolved);
        Assert.Contains("ffmpeg", resolved, StringComparison.Ordinal);
    }

    [Fact]
    public void Locator_NothingFound_ThrowsListingAttempts()
    {
        var locator = new FfmpegLocator(overridePath: null, exists: _ => false);
        var ex = Assert.Throws<FfmpegMissingException>(() => locator.ResolveFfmpeg());
        Assert.Contains("known paths", ex.Message);
    }

    [Fact]
    public void Locator_FfprobeAbsent_ReturnsNullNotThrow()
    {
        var locator = new FfmpegLocator(overridePath: null, exists: p => p.EndsWith("ffmpeg", StringComparison.Ordinal));
        // Exists only .../ffmpeg patterns; ffprobe check will fail everywhere
        // unless the sibling exists — accept either but never throw.
        var probe = locator.ResolveFfprobe();
        Assert.True(probe is null || probe.Contains("ffprobe", StringComparison.Ordinal));
    }

    // ------------------------------------------------------- pipeline control

    [Fact]
    public async Task RunAsync_CopiesAllBytes_ReportsProgress()
    {
        var script = Encoding.ASCII.GetBytes(new string('a', 10_000));
        var launcher = new ScriptedLauncher(script, exitCode: 0);
        var pipeline = new AudioPipeline(new FakeLocator(), launcher);
        var sink = new MemoryStream();
        long progress = 0;

        await pipeline.RunAsync(
            new AudioPipelineRequest { InputPath = "/x", OnAudioBytes = b => progress += b },
            sink,
            new PlaybackControls(),
            CancellationToken.None);

        Assert.Equal(script.Length, sink.Length);
        Assert.Equal(script.Length, progress);
        Assert.Null(launcher.Last!.Killed);
    }

    [Fact]
    public async Task RunAsync_NonzeroExit_ThrowsClassified()
    {
        var launcher = new ScriptedLauncher(Array.Empty<byte>(), exitCode: 1, stderr: "moov atom not found");
        var pipeline = new AudioPipeline(new FakeLocator(), launcher);

        var ex = await Assert.ThrowsAsync<TranscodeException>(() => pipeline.RunAsync(
            new AudioPipelineRequest { InputPath = "/x" },
            new MemoryStream(),
            new PlaybackControls(),
            CancellationToken.None));

        Assert.Equal(TranscodeError.BadInput, ex.Error);
        Assert.Contains("moov", ex.Detail, StringComparison.Ordinal);
    }

    [Fact]
    public async Task RunAsync_Cancel_KillsProcess_AndPropagates()
    {
        var launcher = new ScriptedLauncher(new byte[1_000_000], exitCode: 0, neverEof: true);
        var pipeline = new AudioPipeline(new FakeLocator(), launcher);
        using var cts = new CancellationTokenSource();
        cts.CancelAfter(120);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pipeline.RunAsync(
            new AudioPipelineRequest { InputPath = "/x" },
            new MemoryStream(),
            new PlaybackControls(),
            cts.Token));

        Assert.NotNull(launcher.Last?.Killed); // kill() was called
    }

    [Fact]
    public async Task RunAsync_Paused_StopsConsuming_ResumeContinues()
    {
        var script = Encoding.ASCII.GetBytes(new string('b', 70_000));
        var launcher = new ScriptedLauncher(script, exitCode: 0, chunkReadSize: 3840);
        var pipeline = new AudioPipeline(new FakeLocator(), launcher);
        var sink = new MemoryStream();
        var controls = new PlaybackControls();

        // Let some data flow, then pause: the scripted stream must not be
        // drained while paused (backpressure = we simply stop reading).
        var run = pipeline.RunAsync(
            new AudioPipelineRequest { InputPath = "/x" },
            sink,
            controls,
            CancellationToken.None);

        while (sink.Length == 0 && !run.IsCompleted)
        {
            await Task.Delay(10);
        }

        controls.IsPaused = true;

        // The pipeline may already be past its pause check with one read in
        // flight, so wait for the sink to STOP growing (stability) rather
        // than betting on a fixed grace period — a fixed window races on
        // loaded CI runners (seen: 15360 sampled, 19200 landed late).
        var atPause = sink.Length;
        var stableSince = Environment.TickCount64;
        var deadline = stableSince + 5_000;
        while (Environment.TickCount64 < deadline)
        {
            await Task.Delay(25);
            var now = sink.Length;
            if (now != atPause)
            {
                atPause = now; // in-flight chunk landed — restart stability
                stableSince = Environment.TickCount64;
            }
            else if (Environment.TickCount64 - stableSince >= 150)
            {
                break; // parked in the pause poll
            }
        }

        Assert.True(Environment.TickCount64 < deadline, "pipeline never settled into pause");
        await Task.Delay(100);
        Assert.Equal(atPause, sink.Length); // nothing consumed while paused

        controls.IsPaused = false;
        await run;
        Assert.Equal(script.Length, sink.Length); // resumed to the end
    }

    // ------------------------------------------- real ffmpeg (host-gated)

    [Fact]
    public async Task RealFfmpeg_SineToPcm_AndDurationProbe()
    {
        string ffmpeg;
        try
        {
            ffmpeg = new FfmpegLocator().ResolveFfmpeg();
        }
        catch (FfmpegMissingException)
        {
            return; // no ffmpeg on this machine — covered live in #46
        }

        var tmp = Path.Combine(
            Environment.GetEnvironmentVariable("TMPDIR") ?? Path.GetTempPath(),
            $"discojelly-pipe-{Guid.NewGuid():N}.wav");
        try
        {
            // 0.5 s of 440 Hz silence-free sine as input.
            var make = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo
            {
                FileName = ffmpeg,
                RedirectStandardError = true,
                UseShellExecute = false
            })!;
            // (use ArgumentList — StartInfo above is constructed below instead)
            make.Kill();

            var psi = new System.Diagnostics.ProcessStartInfo
            {
                FileName = ffmpeg,
                RedirectStandardError = true,
                UseShellExecute = false
            };
            foreach (var a in new[]
            {
                "-nostdin", "-hide_banner", "-loglevel", "error",
                "-f", "lavfi", "-i", "sine=frequency=440:duration=0.5",
                "-ac", "2", "-ar", "48000", "-y", tmp
            })
            {
                psi.ArgumentList.Add(a);
            }

            using (var gen = System.Diagnostics.Process.Start(psi)!)
            {
                await gen.StandardError.ReadToEndAsync();
                gen.WaitForExit();
                Assert.Equal(0, gen.ExitCode);
            }

            var pipeline = new AudioPipeline(new FfmpegLocator(), new FfmpegLauncher());
            var sink = new MemoryStream();
            await pipeline.RunAsync(
                new AudioPipelineRequest { InputPath = tmp },
                sink,
                new PlaybackControls(),
                CancellationToken.None);

            // 0.5 s of 48 kHz stereo s16le = 48000*2*2*0.5 = 96000 bytes (+/- slack)
            Assert.InRange(sink.Length, 90_000, 110_000);

            var duration = await pipeline.ProbeDurationAsync(tmp, CancellationToken.None);
            Assert.NotNull(duration);
            Assert.InRange(duration!.Value.TotalSeconds, 0.4, 0.6);
        }
        finally
        {
            if (File.Exists(tmp))
            {
                File.Delete(tmp);
            }
        }
    }

    [Fact]
    public async Task RealFfmpeg_MissingInput_ClassifiedBadInput()
    {
        try
        {
            _ = new FfmpegLocator().ResolveFfmpeg();
        }
        catch (FfmpegMissingException)
        {
            return;
        }

        var pipeline = new AudioPipeline(new FfmpegLocator(), new FfmpegLauncher());
        var ex = await Assert.ThrowsAsync<TranscodeException>(() => pipeline.RunAsync(
            new AudioPipelineRequest
            {
                InputPath = Path.Combine(
                    Environment.GetEnvironmentVariable("TMPDIR") ?? Path.GetTempPath(),
                    $"nope-{Guid.NewGuid():N}.flac")
            },
            new MemoryStream(),
            new PlaybackControls(),
            CancellationToken.None));

        Assert.Equal(TranscodeError.BadInput, ex.Error);
    }

    // ------------------------------------------------------------- fakes

    private sealed class FakeLocator : IFfmpegLocator
    {
        public string ResolveFfmpeg() => "/fake/ffmpeg";

        public string? ResolveFfprobe() => null;
    }

    /// <summary>Hands out one scripted process: fixed bytes, fixed exit code,
    /// optional infinite stream (for cancel tests) and read-size control.</summary>
    private sealed class ScriptedLauncher : IFfmpegLauncher
    {
        private readonly byte[] _script;
        private readonly int _exit;
        private readonly string _stderr;
        private readonly bool _neverEof;
        private readonly int _chunk;

        public ScriptedLauncher(byte[] script, int exitCode, string? stderr = null, bool neverEof = false, int chunkReadSize = 65_536)
        {
            _script = script;
            _exit = exitCode;
            _stderr = stderr ?? string.Empty;
            _neverEof = neverEof;
            _chunk = chunkReadSize;
        }

        public ScriptedProcess? Last { get; private set; }

        public IRunningFfmpeg Start(string executable, IReadOnlyList<string> args)
        {
            Last = new ScriptedProcess(_script, _exit, _stderr, _neverEof, _chunk);
            return Last;
        }
    }

    private sealed class ScriptedProcess : IRunningFfmpeg
    {
        private readonly Stream _stream;

        public ScriptedProcess(byte[] script, int exitCode, string stderr, bool neverEof, int chunk)
        {
            _stream = new ChunkedStream(script, neverEof, chunk);
            Exited = Task.FromResult(exitCode);
            StderrData = stderr;
        }

        public Stream Stdout => _stream;

        public Task<int> Exited { get; }

        public string StderrData { get; }

        public string StderrTail => StderrData;

        public bool? Killed { get; private set; }

        public void Kill() => Killed = true;

        public void Dispose() => _stream.Dispose();

        private sealed class ChunkedStream : Stream
        {
            private readonly byte[] _data;
            private readonly bool _neverEof;
            private readonly int _chunk;
            private int _pos;

            public ChunkedStream(byte[] data, bool neverEof, int chunk)
            {
                _data = data;
                _neverEof = neverEof;
                _chunk = chunk;
            }

            public override bool CanRead => true;

            public override bool CanSeek => false;

            public override bool CanWrite => false;

            public override long Length => _data.Length;

            public override long Position { get => _pos; set => throw new NotSupportedException(); }

            public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken ct = default)
            {
                await Task.Yield();
                if (_pos >= _data.Length && !_neverEof)
                {
                    return 0;
                }

                var n = Math.Min(Math.Min(buffer.Length, _chunk), _data.Length - _pos);
                if (n <= 0)
                {
                    if (_neverEof)
                    {
                        // Keep the pipe open: block until cancelled, like a
                        // real ffmpeg that never reaches EOF.
                        await Task.Delay(Timeout.Infinite, ct);
                    }

                    return 0;
                }

                _data.AsSpan(_pos, n).CopyTo(buffer.Span);
                _pos += n;
                return n;
            }

            public override int Read(byte[] buffer, int offset, int count)
                => ReadAsync(buffer.AsMemory(offset, count), CancellationToken.None).AsTask().GetAwaiter().GetResult();

            public override void Flush()
            {
            }

            public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

            public override void SetLength(long value) => throw new NotSupportedException();

            public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        }
    }
}
