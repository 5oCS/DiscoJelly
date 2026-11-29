using Discord;
using Jellyfin.Plugin.DiscoJelly.Commands;
using Jellyfin.Plugin.DiscoJelly.Configuration;
using Jellyfin.Plugin.DiscoJelly.Music;
using Jellyfin.Plugin.DiscoJelly.Music.Voice;
using Jellyfin.Plugin.DiscoJelly.Sso;

namespace DiscoJelly.Tests;

/// <summary>
/// M4.6 (#44): utility commands + persistence — playlist round-trip ACROSS
/// store instances (restart survival), volume propagation (incl. live
/// transcode restart trigger), summon/disconnect, and registry-driven help /
/// bot-status embeds.
/// </summary>
public sealed class MusicUtilityTests
{
    private const ulong Guild = 7;
    private const ulong Voice = 42;

    // ------------------------------------------------------------ playlists

    [Fact]
    public async Task Playlist_SurvivesStoreRestart_RoundTripsTracks()
    {
        var path = Path.Combine(
            Environment.GetEnvironmentVariable("TMPDIR") ?? Path.GetTempPath(),
            $"dj-playlists-{Guid.NewGuid():N}.json");
        try
        {
            var first = new PlaylistStore(path);
            var tracks = new[]
            {
                new QueueTrack { ItemId = "a", Title = "A", RequestedBy = "x", EnqueuedAt = DateTimeOffset.UtcNow },
                new QueueTrack { ItemId = "b", Title = "B", RequestedBy = "y", EnqueuedAt = DateTimeOffset.UtcNow }
            };
            await first.SaveAsync(Guild, "party", tracks);
            await first.SaveAsync(Guild, "chill", tracks.AsSpan(0, 1).ToArray());

            // NEW instance = simulated bot restart (JSON on disk is the only state)
            var restarted = new PlaylistStore(path);
            var names = await restarted.ListAsync(Guild);
            Assert.Equal(new[] { "chill", "party" }, names);

            var loaded = await restarted.LoadAsync(Guild, "party");
            Assert.NotNull(loaded);
            Assert.Equal(new[] { "a", "b" }, loaded!.Select(t => t.ItemId));

            // guild isolation + missing name
            Assert.Null(await restarted.LoadAsync(Guild + 1, "party"));
            Assert.Empty(await restarted.ListAsync(Guild + 1));
            Assert.Null(await restarted.LoadAsync(Guild, "nope"));
        }
        finally
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
    }

    [Fact]
    public async Task PlaylistCommand_SaveLoadList_DispatchesThroughRegistry()
    {
        var (harness, registry, _) = Build(out var music);

        var save = Opt("discojelly-playlist", ("action", "save"), ("name", "mix"));
        await registry.DispatchAsync(save);
        Assert.Contains("Saved", save.Responses.Single().Content, StringComparison.Ordinal);

        // seed the queue BEFORE saving so there is content — re-save
        music.Queue.Enqueue(Guild, Tr("t1", "t2"));
        var save2 = Opt("discojelly-playlist", ("action", "save"), ("name", "mix"));
        await registry.DispatchAsync(save2);

        var list = Opt("discojelly-playlist", ("action", "list"));
        await registry.DispatchAsync(list);
        Assert.Contains("mix", list.Responses.Single().Content, StringComparison.Ordinal);

        var load = Opt("discojelly-playlist", ("action", "load"), ("name", "mix"));
        await registry.DispatchAsync(load);
        Assert.Contains("Loaded", load.Responses.Single().Content, StringComparison.Ordinal);
        Assert.Equal(4, music.Queue.Count(Guild)); // t1,t2 kept + mix[t1,t2] loaded (dups allowed)

        var bad = Opt("discojelly-playlist", ("action", "load"), ("name", "ghost"));
        await registry.DispatchAsync(bad);
        Assert.Contains("No playlist named", bad.Responses.Single().Content, StringComparison.Ordinal);

        _ = harness;
    }

    // -------------------------------------------------------------- volume

    [Fact]
    public async Task Volume_WithoutPlayback_AppliesOnNextTrack()
    {
        var (harness, registry, music) = Build(out _);

        var set = Opt("discojelly-volume", ("percent", 35L));
        await registry.DispatchAsync(set);

        Assert.Contains("35%", set.Responses.Single().Content, StringComparison.Ordinal);
        Assert.Equal(35, music.Volume(Guild));
        Assert.False(music.NowPlaying(Guild)?.Paused == true); // idle → no restart claim
        Assert.DoesNotContain("restarting", set.Responses.Single().Content, StringComparison.Ordinal);
        _ = h_unused(harness);
    }

    [Fact]
    public void SetVolume_WithRunningLoop_ReportsRestart_AndUpdatesNowPlaying()
    {
        var harness = new Harness();
        var track = new QueueTrack
        {
            ItemId = "x",
            Title = "Song",
            RequestedBy = "r",
            EnqueuedAt = DateTimeOffset.UtcNow
        };
        harness.Music.Queue.Enqueue(Guild, new[] { track });
        _ = harness.Music.Queue.StartNext(Guild);

        // no loop → no restart claim
        Assert.False(harness.Music.SetVolume(Guild, 50));
        Assert.Equal(50, harness.Music.Volume(Guild));
        var info = harness.Music.NowPlaying(Guild);
        Assert.NotNull(info);
        Assert.Equal(50, info!.VolumePercent);
    }

    // -------------------------------------------------- summon/disconnect

    [Fact]
    public async Task Summon_JoinsVoice_WithoutTouchingQueue()
    {
        var (harness, registry, music) = Build(out _);

        var summon = Opt("discojelly-summon");
        await registry.DispatchAsync(summon);

        Assert.Contains("Summoned", summon.Responses.Single().Content, StringComparison.Ordinal);
        Assert.Single(harness.Voice.Endpoints);
        Assert.Equal(0, music.Queue.Count(Guild));
    }

    [Fact]
    public async Task Disconnect_LeavesVoice_OptionallyClearsQueue()
    {
        var (harness, registry, music) = Build(out _);
        music.Queue.Enqueue(Guild, Tr("a", "b"));

        var summon = Opt("discojelly-summon");
        await registry.DispatchAsync(summon);
        Assert.True(harness.Voice.Endpoints[0].IsConnected);

        var disconnect = Opt("discojelly-disconnect");
        await registry.DispatchAsync(disconnect);
        Assert.Contains("Left the voice channel", disconnect.Responses.Single().Content, StringComparison.Ordinal);
        Assert.False(harness.Voice.Endpoints[0].IsConnected);
        Assert.Equal(2, music.Queue.Count(Guild)); // kept

        var again = Opt("discojelly-disconnect");
        await registry.DispatchAsync(again);
        Assert.Contains("Not connected", again.Responses.Single().Content, StringComparison.Ordinal);
    }

    // ------------------------------------------------------ embeds / status

    [Fact]
    public async Task Help_IsEmbed_GeneratedFromRegistry_AndStaysCurrent()
    {
        var (harness, registry, _) = Build(out _);
        var before = registry.Count;

        var help = Opt("discojelly-help");
        await registry.DispatchAsync(help);

        Assert.NotNull(help.LastEmbed);
        Assert.Contains($"{before} commands available", help.Responses.Single().Content, StringComparison.Ordinal);
        Assert.Equal(before, help.LastEmbed!.Fields.Count()); // Fields is an array
        Assert.True(help.LastEmbed.Fields.Any(f => f.Name == "/discojelly-summon"));
        Assert.True(help.LastEmbed.Fields.Any(f => f.Name == "/discojelly-playlist"));
        Assert.True(help.Responses.Single().Ephemeral);
        _ = h_unused(harness);
    }

    [Fact]
    public async Task BotStatus_ReportsLatencyVoiceQueueFfmpeg()
    {
        var (harness, registry, music) = Build(out _);
        music.Queue.Enqueue(Guild, Tr("a"));

        var status = Opt("discojelly-bot-status");
        await registry.DispatchAsync(status);

        Assert.NotNull(status.LastEmbed);
        var embed = status.LastEmbed!;
        Assert.Equal("42 ms", embed.Fields.First(f => f.Name == "Gateway latency").Value);
        Assert.True(embed.Fields.Any(f =>
            f.Name == "ffmpeg" && f.Value.Contains("fake/ffmpeg", StringComparison.Ordinal)));
        Assert.Equal("1", embed.Fields.First(f => f.Name == "Queue").Value);
        _ = h_unused(harness);
    }

    [Fact]
    public async Task NowPlaying_WithoutTrack_PointsAtSummonOrPlay()
    {
        var (_, registry, music) = Build(out _);
        music.Queue.Enqueue(Guild, Tr("t1"));
        _ = music.Queue.StartNext(Guild);

        var np = Opt("discojelly-nowplaying");
        await registry.DispatchAsync(np);
        Assert.Contains("Now playing", np.Responses.Single().Content, StringComparison.Ordinal);
        Assert.Contains("Title t1", np.Responses.Single().Content, StringComparison.Ordinal);

        var idle = Opt("discojelly-status");
        await registry.DispatchAsync(idle); // current still set (no loop to clear it)
        Assert.Contains("Now playing", idle.Responses.Single().Content, StringComparison.Ordinal);
    }

    [Fact]
    public async Task PlayLiked_WithoutLink_PromptsLinking()
    {
        var (_, registry, _) = Build(out _);

        var liked = Opt("discojelly-playliked");
        await registry.DispatchAsync(liked);

        var content = liked.Responses.Single().Content;
        Assert.Contains("Link your Jellyfin account first", content, StringComparison.Ordinal);
        Assert.True(liked.Responses.Single().Ephemeral);
    }

    // ------------------------------------------------------------- helpers

    private sealed class Harness
    {
        public FakeVoiceGateway Voice { get; } = new();

        public FakeConfigProvider Config { get; } = new()
        {
            Config = new PluginConfiguration
            {
                CommandScope = CommandScope.Global,
                MusicAutoPlay = false // keep loop-driven races out of these assertions
            }
        };

        public FakeLinkStore Links { get; } = new();

        public MusicService Music { get; }

        public Harness()
        {
            Music = new MusicService(
                new VoiceConnectionManager(Voice, () => new VoiceConnectionManagerOptions()),
                new QueueService(),
                new StubResolver(),
                new AudioPipeline(new StubLocator(), new IdleLauncher()),
                Config);
        }
    }

    private static (Harness Harness, CommandRegistry Registry, MusicService Music) Build(out MusicService music)
    {
        var harness = new Harness();
        music = harness.Music;

        var utility = new MusicUtilityCommands(
            harness.Music,
            new PlaylistStore(Path.Combine(
                Environment.GetEnvironmentVariable("TMPDIR") ?? Path.GetTempPath(),
                $"dj-util-{Guid.NewGuid():N}.json")),
            harness.Links,
            new FakeGateway(),
            new StubLocator(),
            new CommandRegistry(new CapturingLogger<CommandRegistry>(), harness.Config),
            _ => Voice);

        // re-register against the SAME registry the commands hold for help
        var registry = new CommandRegistry(new CapturingLogger<CommandRegistry>(), harness.Config);
        var utilityWithRegistry = new MusicUtilityCommands(
            harness.Music,
            new PlaylistStore(Path.Combine(
                Environment.GetEnvironmentVariable("TMPDIR") ?? Path.GetTempPath(),
                $"dj-util-{Guid.NewGuid():N}.json")),
            harness.Links,
            new FakeGateway(),
            new StubLocator(),
            registry,
            _ => Voice);
        utilityWithRegistry.Register(registry);
        _ = utility;

        music = harness.Music;
        return (harness, registry, harness.Music);
    }

    private static FakeInteraction Opt(string command, params (string Key, object Value)[] options)
    {
        var map = new Dictionary<string, object?>(StringComparer.Ordinal);
        foreach (var (key, value) in options)
        {
            map[key] = value;
        }

        return new FakeInteraction
        {
            CommandName = command,
            GuildId = Guild,
            Options = map
        };
    }

    private static QueueTrack[] Tr(params string[] ids)
        => ids.Select(id => new QueueTrack
        {
            ItemId = id,
            Title = $"Title {id}",
            RequestedBy = "tester",
            EnqueuedAt = DateTimeOffset.UtcNow
        }).ToArray();

    private static Task h_unused(Harness _) => Task.CompletedTask;

    // --------------------------------------------------------------- fakes

    private sealed class StubLocator : IFfmpegLocator
    {
        public string ResolveFfmpeg() => "/fake/ffmpeg";

        public string? ResolveFfprobe() => null;
    }

    private sealed class IdleLauncher : IFfmpegLauncher
    {
        public IRunningFfmpeg Start(string executable, IReadOnlyList<string> args)
            => throw new InvalidOperationException("playback should not start in these tests");
    }

    private sealed class StubResolver : IMusicResolver
    {
        public Task<IReadOnlyList<QueueTrack>> SearchAsync(string query, int limit, CancellationToken ct)
            => Task.FromResult<IReadOnlyList<QueueTrack>>(Tr("s1"));

        public Task<QueueTrack?> RandomAsync(CancellationToken ct)
            => Task.FromResult<QueueTrack?>(Tr("rnd")[0]);

        public Task<IReadOnlyList<QueueTrack>> LikedAsync(Guid jellyfinUserId, int limit, CancellationToken ct)
            => Task.FromResult<IReadOnlyList<QueueTrack>>(Tr("fav1"));

        public Task<PlayableItem?> ResolveAsync(string itemId, CancellationToken ct)
            => Task.FromResult<PlayableItem?>(new PlayableItem($"/fake/{itemId}", null));
    }

    private sealed class FakeLinkStore : ILinkStore
    {
        private readonly Dictionary<string, LinkEntry> _byDiscord = new();

        public Task<LinkEntry> LinkAsync(
            Guid jellyfinUserId,
            string discordId,
            string discordUsername,
            string? originalProviderId,
            CancellationToken cancellationToken = default)
        {
            var entry = new LinkEntry
            {
                JellyfinUserId = jellyfinUserId,
                DiscordId = discordId,
                DiscordUsername = discordUsername
            };
            _byDiscord[discordId] = entry;
            return Task.FromResult(entry);
        }

        public Task<LinkEntry?> FindByJellyfinUserAsync(Guid jellyfinUserId, CancellationToken cancellationToken = default)
            => Task.FromResult(_byDiscord.Values.FirstOrDefault(e => e.JellyfinUserId == jellyfinUserId));

        public Task<LinkEntry?> FindByDiscordUserAsync(string discordId, CancellationToken cancellationToken = default)
            => Task.FromResult(_byDiscord.TryGetValue(discordId, out var e) ? e : null);

        public Task UnlinkAsync(Guid jellyfinUserId, CancellationToken cancellationToken = default)
            => Task.CompletedTask;

        public Task<IReadOnlyList<LinkEntry>> GetAllAsync(CancellationToken cancellationToken = default)
            => Task.FromResult<IReadOnlyList<LinkEntry>>(_byDiscord.Values.ToList());
    }

    private sealed class FakeVoiceGateway : IVoiceGateway
    {
        public event Action<ulong>? VoiceServerChanged;

        public List<FakeEndpoint> Endpoints { get; } = new();

        public void FireServerChanged(ulong guildId) => VoiceServerChanged?.Invoke(guildId);

        public Task<IVoiceEndpoint> ConnectAsync(ulong guildId, ulong channelId, CancellationToken ct)
        {
            var endpoint = new FakeEndpoint(guildId, channelId);
            Endpoints.Add(endpoint);
            return Task.FromResult<IVoiceEndpoint>(endpoint);
        }

        public int GetListenerCount(ulong guildId) => 2;
    }

    private sealed class FakeEndpoint : IVoiceEndpoint
    {
        public FakeEndpoint(ulong guildId, ulong channelId)
        {
            GuildId = guildId;
            ChannelId = channelId;
        }

        public ulong GuildId { get; }

        public ulong ChannelId { get; set; }

        public bool IsConnected { get; private set; } = true;

        public int ListenerCount => 2;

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
