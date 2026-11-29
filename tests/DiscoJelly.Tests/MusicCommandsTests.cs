using System.Text;
using DiscoJelly.Tests;
using Jellyfin.Plugin.DiscoJelly.Commands;
using Jellyfin.Plugin.DiscoJelly.Configuration;
using Jellyfin.Plugin.DiscoJelly.Music;
using Jellyfin.Plugin.DiscoJelly.Music.Voice;

namespace DiscoJelly.Tests;

/// <summary>
/// M4.5 (#43): the slash-command module and the orchestrator it drives —
/// real MusicService + fake gateway/pipeline/resolver (per the issue: fakes
/// for the Discord client, resolver, and pipeline; real queue/loop logic).
/// </summary>
public sealed class MusicCommandsTests
{
    private const ulong Guild = 7;
    private const ulong Voice = 42;

    // ------------------------------------------------------------ play flow

    [Fact]
    public async Task Play_WithoutVoiceChannel_RefusesEphemerally()
    {
        var (music, commands, config) = CreateMusic(autoStart: true, voiceOf: _ => null);
        var registry = BuildRegistry(commands, config);
        var interaction = NewInteraction(query: "hello");

        await registry.DispatchAsync(interaction);

        var (content, ephemeral) = Assert.Single(interaction.Responses);
        Assert.Contains("voice channel", content, StringComparison.OrdinalIgnoreCase);
        Assert.True(ephemeral);
        Assert.False(music.IsPlaying(Guild));
    }

    [Fact]
    public async Task Play_NoMatches_SaysSo()
    {
        var (music, commands, config) = CreateMusic(autoStart: true, searchHits: _ => Array.Empty<QueueTrack>());
        var registry = BuildRegistry(commands, config);
        var interaction = NewInteraction(query: "zzz");

        await registry.DispatchAsync(interaction);

        var (content, ephemeral) = Assert.Single(interaction.Responses);
        Assert.Contains("No audio matches", content, StringComparison.Ordinal);
        Assert.True(ephemeral);
        Assert.False(music.IsPlaying(Guild));
    }

    [Fact]
    public async Task Play_StartsPlayback_ReportsNowPlaying()
    {
        var (music, commands, config) = CreateMusic(autoStart: true);
        var registry = BuildRegistry(commands, config);
        var interaction = NewInteraction(query: "banger");

        await registry.DispatchAsync(interaction);

        var (content, ephemeral) = Assert.Single(interaction.Responses);
        Assert.False(ephemeral); // public confirmation
        Assert.Contains("Playing", content, StringComparison.Ordinal);
        await WaitUntilAsync(() => music.IsPlaying(Guild)
                                    && music.Queue.Current(Guild) is not null);
        Assert.Equal("t1", music.Queue.Current(Guild)!.ItemId);

        music.Stop(Guild);
        await WaitUntilAsync(() => !music.IsPlaying(Guild));
    }

    [Fact]
    public async Task Play_WhenAutoStartDisabled_QueuesWithoutStarting()
    {
        var (music, commands, config) = CreateMusic(autoStart: false);
        var registry = BuildRegistry(commands, config);
        var interaction = NewInteraction(query: "later");

        await registry.DispatchAsync(interaction);

        var (content, _) = Assert.Single(interaction.Responses);
        Assert.Contains("Queued", content, StringComparison.Ordinal);
        await Task.Delay(80);
        Assert.False(music.IsPlaying(Guild)); // MusicAutoPlay=false honored
        Assert.Equal(2, music.Queue.Count(Guild));
    }

    // -------------------------------------------------------- control verbs

    [Fact]
    public async Task PauseResume_WithoutLoop_ReportIdleState()
    {
        var (music, commands, config) = CreateMusic();
        var registry = BuildRegistry(commands, config);

        var pause = NewInteraction("discojelly-pause");
        await registry.DispatchAsync(pause);
        Assert.Contains("Nothing is playing", pause.Responses.Single().Content, StringComparison.Ordinal);

        var resume = NewInteraction("discojelly-resume");
        await registry.DispatchAsync(resume);
        Assert.Contains("Nothing is paused", resume.Responses.Single().Content, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Pause_WithRunningLoop_SetsLiveControls()
    {
        var (music, commands, config) = CreateMusic(autoStart: true);
        var registry = BuildRegistry(commands, config);
        var play = NewInteraction(query: "x");
        await registry.DispatchAsync(play);
        await WaitUntilAsync(() => music.IsPlaying(Guild));

        var pause = NewInteraction("discojelly-pause");
        await registry.DispatchAsync(pause);

        Assert.Contains("Paused", pause.Responses.Single().Content, StringComparison.Ordinal);
        Assert.True(music.Controls(Guild)!.IsPaused);

        var resume = NewInteraction("discojelly-resume");
        await registry.DispatchAsync(resume);
        Assert.False(music.Controls(Guild)!.IsPaused);

        music.Stop(Guild);
        await WaitUntilAsync(() => !music.IsPlaying(Guild));
    }

    [Fact]
    public async Task Skip_AdvancesToNextTrack_ViaLoop()
    {
        var (music, commands, config) = CreateMusic(autoStart: true, slowFirstTrack: true);
        var registry = BuildRegistry(commands, config);
        var play = NewInteraction(query: "x");
        await registry.DispatchAsync(play);
        await WaitUntilAsync(() => music.Queue.Current(Guild)?.ItemId == "t1");
        Assert.True(music.IsPlaying(Guild));

        var skip = NewInteraction("discojelly-skip");
        await registry.DispatchAsync(skip);
        Assert.Contains("Skipped", skip.Responses.Single().Content, StringComparison.Ordinal);

        // loop records Skipped for t1 and promotes t2
        await WaitUntilAsync(() => music.Queue.Current(Guild)?.ItemId == "t2", timeoutMs: 3000);

        music.Stop(Guild);
        await WaitUntilAsync(() => !music.IsPlaying(Guild));
    }

    [Fact]
    public async Task Stop_LeavesVoice_AndKeepsQueue()
    {
        var (music, _, config) = CreateMusic(autoStart: true);
        var commands = new MusicCommands(music, config, _ => Voice);
        var registry = BuildRegistry(commands, config);
        var play = NewInteraction(query: "x");
        await registry.DispatchAsync(play);
        await WaitUntilAsync(() => music.Queue.Current(Guild) is not null);

        var stop = NewInteraction("discojelly-stop");
        await registry.DispatchAsync(stop);
        await WaitUntilAsync(() => !music.IsPlaying(Guild));

        Assert.Contains("queue was kept", stop.Responses.Single().Content, StringComparison.Ordinal);
        Assert.Null(music.Queue.Current(Guild)); // current cleared
        // two tracks never started → they survive (JMusic semantics)
        Assert.True(music.Queue.Count(Guild) >= 1);
    }

    // ------------------------------------------------- queue maintenance

    [Fact]
    public async Task RemoveMoveShuffle_ReflectInResponses()
    {
        var (music, commands, config) = CreateMusic();
        var registry = BuildRegistry(commands, config);
        music.Queue.Enqueue(Guild, Tracks("a", "b", "c"));

        var move = NewInteraction("discojelly-move", ints: new() { ["from"] = 3L, ["to"] = 1L });
        await registry.DispatchAsync(move);
        Assert.Contains("Moved", move.Responses.Single().Content, StringComparison.Ordinal);
        Assert.Equal("c", music.Queue.Snapshot(Guild).Upcoming[0].ItemId);

        var remove = NewInteraction("discojelly-remove", ints: new() { ["position"] = 2L });
        await registry.DispatchAsync(remove);
        Assert.Contains("Removed", remove.Responses.Single().Content, StringComparison.Ordinal);
        Assert.Equal(2, music.Queue.Count(Guild));

        var shuffle = NewInteraction("discojelly-shuffle");
        await registry.DispatchAsync(shuffle);
        Assert.Contains("Shuffled", shuffle.Responses.Single().Content, StringComparison.Ordinal);

        var badRemove = NewInteraction("discojelly-remove", ints: new() { ["position"] = 99L });
        await registry.DispatchAsync(badRemove);
        Assert.Contains("No track at position", badRemove.Responses.Single().Content, StringComparison.Ordinal);
    }

    [Fact]
    public async Task QueueCommand_ListsCurrentAndUpcoming()
    {
        var (music, commands, config) = CreateMusic();
        var registry = BuildRegistry(commands, config);
        music.Queue.Enqueue(Guild, Tracks("a", "b"));

        var emptyOther = NewInteraction("discojelly-queue", guild: 999);
        await registry.DispatchAsync(emptyOther);
        Assert.Contains("queue is empty", emptyOther.Responses.Single().Content, StringComparison.Ordinal);

        var show = NewInteraction("discojelly-queue");
        await registry.DispatchAsync(show);
        var text = show.Responses.Single().Content;
        Assert.Contains("`#1`", text, StringComparison.Ordinal);
        Assert.Contains("Title a", text, StringComparison.Ordinal);
        Assert.Contains("Title b", text, StringComparison.Ordinal);
    }

    // ------------------------------------------------------------- gating

    [Fact]
    public async Task Registry_PublishesNineMusicCommands_WithParameters()
    {
        var (music, commands, config) = CreateMusic();
        var registry = BuildRegistry(commands, config);

        var names = registry.Definitions.Select(d => d.Name).ToHashSet(StringComparer.Ordinal);
        var expected = new HashSet<string>(StringComparer.Ordinal)
        {
            "discojelly-play", "discojelly-pause", "discojelly-resume",
            "discojelly-skip", "discojelly-stop", "discojelly-remove",
            "discojelly-move", "discojelly-shuffle", "discojelly-queue"
        };
        Assert.Subset(expected, names);

        var play = registry.Definitions.Single(d => d.Name == "discojelly-play");
        var param = Assert.Single(play.Parameters!);
        Assert.Equal("query", param.Name);
        Assert.True(param.Required);

        var move = registry.Definitions.Single(d => d.Name == "discojelly-move");
        Assert.Equal(2, move.Parameters!.Count);
    }

    [Fact]
    public async Task DjRoleGate_RawlessInteraction_PassesThrough()
    {
        var (music, commands, config) = CreateMusic();
        config.Config.MusicDjRole = "DJ";
        var registry = BuildRegistry(commands, config);
        music.Queue.Enqueue(Guild, Tracks("a"));

        var remove = NewInteraction("discojelly-remove", ints: new() { ["position"] = 1L });
        await registry.DispatchAsync(remove);

        var content = remove.Responses.Single().Content;
        Assert.Contains("Removed", content, StringComparison.Ordinal);
        Assert.DoesNotContain("role", content, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task Help_ListsEveryRegisteredCommand()
    {
        var (music, commands, config) = CreateMusic();
        var registry = BuildRegistry(commands, config);
        registry.Register(new CommandDefinition(
            "discojelly-help", "Show this help",
            i => MusicCommands.HelpAsync(registry, i)));
        registry.Register(new CommandDefinition(
            "discojelly-ping", "Ping", _ => Task.CompletedTask));

        var help = NewInteraction("discojelly-help");
        await registry.DispatchAsync(help);

        var content = help.Responses.Single().Content;
        Assert.Contains("/discojelly-play", content, StringComparison.Ordinal);
        Assert.Contains("/discojelly-queue", content, StringComparison.Ordinal);
        Assert.Contains("/discojelly-ping", content, StringComparison.Ordinal);
        Assert.True(help.Responses.Single().Ephemeral);
    }

    // ------------------------------------------------------------- helpers

    private static (MusicService Music, MusicCommands Commands, FakeConfigProvider Config) CreateMusic(
        bool autoStart = true,
        Func<string, QueueTrack[]>? searchHits = null,
        bool slowFirstTrack = false,
        Func<IDiscoInteraction, ulong?>? voiceOf = null)
    {
        var config = new FakeConfigProvider
        {
            Config = new PluginConfiguration
            {
                CommandScope = CommandScope.Global,
                MusicAutoPlay = autoStart
            }
        };

        var voice = new FakeVoiceGateway();
        var queue = new QueueService();
        var resolver = new FakeResolver(searchHits ?? (_ => Tracks("t1", "t2")));

        // Scripted pipeline: first process is slow (long stream, 12 ms per
        // 640-byte read) so skip/stop race windows are deterministic; later
        // processes drain fast. threeTracks adds a third enqueue entry.
        var scripts = new Queue<byte[][]>();
        scripts.Enqueue(new[] { Encoding.ASCII.GetBytes(new string('x', 384_000)) });
        scripts.Enqueue(new[] { Encoding.ASCII.GetBytes(new string('y', 384_000)) });

        var launcher = new DelayedLauncher(scripts, 8); // 8 ms/640 B ≈ 4.8 s per track
        var pipeline = new AudioPipeline(new StubLocator(), launcher);
        var music = new MusicService(
            new VoiceConnectionManager(voice, () => new VoiceConnectionManagerOptions()),
            queue,
            resolver,
            pipeline,
            config,
            null);

        var commands = new MusicCommands(music, config, voiceOf ?? (_ => Voice));
        return (music, commands, config);
    }

    private static CommandRegistry BuildRegistry(MusicCommands commands, FakeConfigProvider config)
    {
        var registry = new CommandRegistry(new CapturingLogger<CommandRegistry>(), config);
        commands.Register(registry);
        return registry;
    }

    private static FakeInteraction NewInteraction(
        string command = "discojelly-play",
        string? query = null,
        ulong? guild = Guild,
        Dictionary<string, object?>? ints = null)
    {
        var options = new Dictionary<string, object?>(StringComparer.Ordinal);
        if (query is not null)
        {
            options["query"] = query;
        }

        if (ints is not null)
        {
            foreach (var (k, v) in ints)
            {
                options[k] = v;
            }
        }

        return new FakeInteraction
        {
            CommandName = command,
            GuildId = guild,
            Options = options
        };
    }

    private static QueueTrack[] Tracks(params string[] ids)
        => ids.Select(id => new QueueTrack
        {
            ItemId = id,
            Title = $"Title {id}",
            RequestedBy = "tester",
            EnqueuedAt = DateTimeOffset.UtcNow
        }).ToArray();

    private static async Task WaitUntilAsync(Func<bool> condition, int timeoutMs = 1500)
    {
        var deadline = Environment.TickCount64 + timeoutMs;
        while (Environment.TickCount64 < deadline)
        {
            if (condition())
            {
                return;
            }

            await Task.Delay(15);
        }

        Assert.Fail($"condition not met within {timeoutMs} ms");
    }

    // --------------------------------------------------------------- fakes

    private sealed class StubLocator : IFfmpegLocator
    {
        public string ResolveFfmpeg() => "/fake/ffmpeg";

        public string? ResolveFfprobe() => null;
    }

    private sealed class FakeResolver : IMusicResolver
    {
        private readonly Func<string, QueueTrack[]> _hits;

        public FakeResolver(Func<string, QueueTrack[]> hits) => _hits = hits;

        public Task<IReadOnlyList<QueueTrack>> SearchAsync(string query, int limit, CancellationToken ct)
            => Task.FromResult<IReadOnlyList<QueueTrack>>(_hits(query).Take(limit).ToArray());

        public Task<QueueTrack?> RandomAsync(CancellationToken ct)
            => Task.FromResult<QueueTrack?>(Tracks("rnd")[0]);

        public Task<IReadOnlyList<QueueTrack>> LikedAsync(Guid jellyfinUserId, int limit, CancellationToken ct)
            => Task.FromResult<IReadOnlyList<QueueTrack>>(Tracks("fav1", "fav2"));

        public Task<PlayableItem?> ResolveAsync(string itemId, CancellationToken ct)
            => Task.FromResult<PlayableItem?>(new PlayableItem($"/fake/{itemId}.flac", null));
    }

    /// <summary>Hands out per-call scripted processes from a queue (last
    /// script repeats) with an optional per-read delay.</summary>
    private sealed class DelayedLauncher : IFfmpegLauncher
    {
        private readonly Queue<byte[][]> _scripts;
        private readonly int _delayMs;

        public DelayedLauncher(Queue<byte[][]> scripts, int delayMs)
        {
            _scripts = scripts;
            _delayMs = delayMs;
        }

        public IRunningFfmpeg Start(string executable, IReadOnlyList<string> args)
        {
            var script = _scripts.Count > 0 ? _scripts.Dequeue() : new[] { Array.Empty<byte>() };
            var readSize = _delayMs > 0 ? 640 : 65_536;
            return new ScriptedProcess(script[0], exitCode: 0, _delayMs, readSize);
        }
    }

    private sealed class ScriptedProcess : IRunningFfmpeg
    {
        private readonly Stream _stream;

        public ScriptedProcess(byte[] data, int exitCode, int delayMs, int chunk)
        {
            _stream = new SlowStream(data, delayMs, chunk);
            Exited = Task.FromResult(exitCode);
        }

        public Stream Stdout => _stream;

        public Task<int> Exited { get; }

        public string StderrTail => string.Empty;

        public void Kill()
        {
        }

        public void Dispose() => _stream.Dispose();

        private sealed class SlowStream : Stream
        {
            private readonly byte[] _data;
            private readonly int _delayMs;
            private readonly int _chunk;
            private int _pos;

            public SlowStream(byte[] data, int delayMs, int chunk)
            {
                _data = data;
                _delayMs = delayMs;
                _chunk = chunk;
            }

            public override bool CanRead => true;

            public override bool CanSeek => false;

            public override bool CanWrite => false;

            public override long Length => _data.Length;

            public override long Position { get => _pos; set => throw new NotSupportedException(); }

            public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken ct = default)
            {
                if (_delayMs > 0)
                {
                    await Task.Delay(_delayMs, ct);
                }
                else
                {
                    await Task.Yield();
                }

                if (_pos >= _data.Length)
                {
                    return 0;
                }

                var n = Math.Min(Math.Min(buffer.Length, _chunk), _data.Length - _pos);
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

    private sealed class FakeVoiceGateway : IVoiceGateway
    {
        public event Action<ulong>? VoiceServerChanged;

        public List<FakeEndpoint> Endpoints { get; } = new();

        public int Listeners { get; set; } = 3;

        public void FireServerChanged(ulong guildId) => VoiceServerChanged?.Invoke(guildId);

        public Task<IVoiceEndpoint> ConnectAsync(ulong guildId, ulong channelId, CancellationToken ct)
        {
            var endpoint = new FakeEndpoint(this, guildId, channelId);
            Endpoints.Add(endpoint);
            return Task.FromResult<IVoiceEndpoint>(endpoint);
        }

        public int GetListenerCount(ulong guildId) => Listeners;
    }

    private sealed class FakeEndpoint : IVoiceEndpoint
    {
        private readonly FakeVoiceGateway _gateway;

        public FakeEndpoint(FakeVoiceGateway gateway, ulong guildId, ulong channelId)
        {
            _gateway = gateway;
            GuildId = guildId;
            ChannelId = channelId;
        }

        public ulong GuildId { get; }

        public ulong ChannelId { get; set; }

        public bool IsConnected { get; private set; } = true;

        public int ListenerCount => _gateway.Listeners;

        public bool IsSpeaking { get; private set; }

        public Task<Stream> CreatePcmStreamAsync(CancellationToken ct)
            => Task.FromResult<Stream>(new MemoryStream());

        public Task MoveAsync(ulong channelId, CancellationToken ct)
        {
            ChannelId = channelId;
            return Task.CompletedTask;
        }

        public Task SetSpeakingAsync(bool speaking, CancellationToken ct)
        {
            IsSpeaking = speaking;
            return Task.CompletedTask;
        }

        public Task DisconnectAsync(CancellationToken ct)
        {
            IsConnected = false;
            return Task.CompletedTask;
        }
    }
}
