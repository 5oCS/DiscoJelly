using System.Security.Claims;
using DiscoJelly.Tests;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.Session;
using Jellyfin.Plugin.DiscoJelly.Api;
using Jellyfin.Plugin.DiscoJelly.Configuration;
using Jellyfin.Plugin.DiscoJelly.Music;
using Jellyfin.Plugin.DiscoJelly.Music.Voice;
using Jellyfin.Plugin.DiscoJelly.Sso;
using MediaBrowser.Controller.Entities.Audio;
using MediaBrowser.Model.Dto;
using MediaBrowser.Model.Session;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using NSubstitute;

namespace DiscoJelly.Tests;

/// <summary>
/// M4.7 (#45): bridge endpoint + scrobble attribution — correlation id
/// end-to-end, unlinked = documented skip, 403 remediation, guild resolution,
/// and the reverse-bridge marking on enqueue.
/// </summary>
public sealed class BridgeAndScrobbleTests
{
    private const ulong Guild = 7;

    // ------------------------------------------------------------ scrobbler

    [Fact]
    public async Task Scrobble_ReportsStartProgressStop_ToRequesterSession()
    {
        var uid = Guid.NewGuid();
        var sessions = Substitute.For<ISessionManager>();
        var session = new SessionInfoDto
        {
            Id = "sess-1",
            UserId = uid,
            LastActivityDate = DateTime.UtcNow
        };
        sessions.GetSessions(uid, Arg.Any<string?>(), Arg.Any<int?>(), Arg.Any<Guid?>(), Arg.Any<bool>())
            .Returns(new List<SessionInfoDto> { session });

        var config = new FakeConfigProvider
        {
            Config = new PluginConfiguration { MusicScrobbleEnabled = true }
        };
        var reporter = new ScrobbleReporter(
            sessions,
            Substitute.For<IUserManager>(),
            config);

        var track = Track(uid);
        await reporter.ReportAsync(track, PlayAction.Start, 0);
        await reporter.ReportAsync(track, PlayAction.Progress, 300_000_000L, isPaused: true);
        await reporter.ReportAsync(track, PlayAction.Stop, 600_000_000L);

        await sessions.Received(1).OnPlaybackStart(
            Arg.Is<PlaybackStartInfo>(i => i.SessionId == "sess-1" && i.ItemId == Guid.Parse(track.ItemId)));
        await sessions.Received(1).OnPlaybackProgress(
            Arg.Is<PlaybackProgressInfo>(i => i.SessionId == "sess-1" && i.IsPaused && i.PositionTicks == 300_000_000L));
        await sessions.Received(1).OnPlaybackStopped(
            Arg.Is<PlaybackStopInfo>(i => i.SessionId == "sess-1" && i.PositionTicks == 600_000_000L));
    }

    [Fact]
    public async Task Scrobble_DisabledOrUnlinked_SkipsQuietly()
    {
        var sessions = Substitute.For<ISessionManager>();
        var users = Substitute.For<IUserManager>();

        // disabled
        var off = new ScrobbleReporter(sessions, users, new FakeConfigProvider
        {
            Config = new PluginConfiguration { MusicScrobbleEnabled = false }
        });
        await off.ReportAsync(Track(Guid.NewGuid()), PlayAction.Start, 0);

        // enabled but unattributed + default "skip" mode
        var skip = new ScrobbleReporter(sessions, users, new FakeConfigProvider());
        await skip.ReportAsync(Track(null), PlayAction.Start, 0);

        await sessions.DidNotReceive().OnPlaybackStart(Arg.Any<PlaybackStartInfo>());
        users.DidNotReceive().GetUserByName(Arg.Any<string>());
    }

    [Fact]
    public async Task Scrobble_ServiceMode_ResolvesServiceUserSession()
    {
        var serviceId = Guid.NewGuid();
        var users = Substitute.For<IUserManager>();
        users.GetUserByName("service-bot").Returns(
            new Jellyfin.Database.Implementations.Entities.User("service-bot", "jellyfin", "jellyfin")
            {
                Id = serviceId
            });

        var sessions = Substitute.For<ISessionManager>();
        sessions.GetSessions(serviceId, Arg.Any<string?>(), Arg.Any<int?>(), Arg.Any<Guid?>(), Arg.Any<bool>())
            .Returns(new List<SessionInfoDto>
            {
                new() { Id = "svc-session", LastActivityDate = DateTime.UtcNow }
            });

        var reporter = new ScrobbleReporter(sessions, users, new FakeConfigProvider
        {
            Config = new PluginConfiguration
            {
                MusicScrobbleUnlinked = "service",
                MusicScrobbleServiceUser = "service-bot"
            }
        });

        await reporter.ReportAsync(Track(null), PlayAction.Stop, 123);

        await sessions.Received(1).OnPlaybackStopped(
            Arg.Is<PlaybackStopInfo>(i => i.SessionId == "svc-session" && i.PositionTicks == 123));
    }

    [Fact]
    public async Task Scrobble_NeverThrows_WhenSessionLookupExplodes()
    {
        var sessions = Substitute.For<ISessionManager>();
        sessions.GetSessions(
                Arg.Any<Guid>(), Arg.Any<string?>(), Arg.Any<int?>(), Arg.Any<Guid?>(), Arg.Any<bool>())
            .Returns(_ => throw new InvalidOperationException("sessions down"));

        var reporter = new ScrobbleReporter(
            sessions, Substitute.For<IUserManager>(), new FakeConfigProvider());

        await reporter.ReportAsync(Track(Guid.NewGuid()), PlayAction.Progress, 1); // must not throw
    }

    // ------------------------------------------------------- correlation id

    [Fact]
    public async Task Enqueue_AttributionOn_CarriesCorrelationIdEndToEnd()
    {
        var h = new Harness();
        var uid = Guid.NewGuid();

        var result = await h.Music.EnqueueAsync(
            Guild, 42, Tracks("a"), CancellationToken.None, uid);

        Assert.Equal(1, result.Enqueued);
        Assert.Equal(uid, h.Music.Queue.Snapshot(Guild).Upcoming[0].RequestedByUserId);
    }

    [Fact]
    public async Task Enqueue_AttributionOff_DropsCorrelationId()
    {
        var h = new Harness();
        h.Config.Config.MusicAttributeToUser = false;

        await h.Music.EnqueueAsync(Guild, 42, Tracks("a"), CancellationToken.None, Guid.NewGuid());

        Assert.Null(h.Music.Queue.Snapshot(Guild).Upcoming[0].RequestedByUserId);
    }

    // ------------------------------------------------------- bridge endpoint

    [Fact]
    public async Task Bridge_UnlinkedCaller_Gets403WithRemediation()
    {
        var h = new Harness();
        var controller = NewController(h, linked: false, out _);

        var result = await controller.Enqueue(new MusicEnqueueRequest(Guid.NewGuid().ToString("N")), default);

        var status = Assert.IsType<ObjectResult>(result.Result);
        Assert.Equal(StatusCodes.Status403Forbidden, status.StatusCode);
        Assert.Equal(0, h.Music.Queue.Count(Guild));
    }

    [Fact]
    public async Task Bridge_LinkedCaller_EnqueuesIntoFirstAllowlistedGuild_MarksRemoteControl()
    {
        var h = new Harness();
        var controller = NewController(h, linked: true, out var uid);
        var itemId = Guid.NewGuid();

        // Audio item returned by the (substituted) library
        h.Library.GetItemById(itemId).Returns(new Audio { Id = itemId, Name = "Bridge Song" });

        var result = await controller.Enqueue(new MusicEnqueueRequest(itemId.ToString("N")), default);

        Assert.Null(result.Result); // value returned directly (200)
        var payload = result.Value!;
        Assert.Equal(1, payload.Enqueued);
        Assert.Contains("Queued", payload.Message, StringComparison.Ordinal);
        Assert.Contains("summon", payload.Message, StringComparison.Ordinal); // no voice connection yet

        var queued = h.Music.Queue.Snapshot(Guild).Upcoming.Single();
        Assert.Equal("Bridge Song", queued.Title);
        Assert.Equal(uid, queued.RequestedByUserId); // correlation id stamped

        // reverse bridge: the user is now remote-controlling this guild's
        // queue (Jellyfin pause/resume/stop map onto it)
        Assert.True(h.Remote.IsControlling(uid));
        Assert.False(h.Remote.IsControlling(Guid.NewGuid()));
    }

    // ------------------------------------------------------------- helpers

    private sealed class Harness
    {
        public FakeConfigProvider Config { get; } = new()
        {
            Config = new PluginConfiguration
            {
                CommandScope = CommandScope.Global,
                MusicAutoPlay = false,
                GuildAllowlist = new List<ulong> { Guild }
            }
        };

        public FakeLinkStore Links { get; } = new();

        public ILibraryManager Library { get; } = Substitute.For<ILibraryManager>();

        public ISessionManager Sessions { get; } = Substitute.For<ISessionManager>();

        public RemoteControlBridge Remote { get; }

        public MusicService Music { get; }

        public Harness()
        {
            Music = new MusicService(
                new VoiceConnectionManager(
                    new FakeVoiceGateway(), () => new VoiceConnectionManagerOptions()),
                new QueueService(),
                new StubResolver(),
                new AudioPipeline(new StubLocator(), new IdleLauncher()),
                Config);
            Remote = new RemoteControlBridge(
                Sessions, Music, Config, new CapturingLogger<RemoteControlBridge>());
        }
    }

    private static MusicApiController NewController(Harness h, bool linked, out Guid uid)
    {
        uid = Guid.NewGuid();
        if (linked)
        {
            h.Links.LinkAsync(uid, uid.ToString("N"), "tester", null).GetAwaiter().GetResult();
        }

        var controller = new MusicApiController(
            h.Music,
            h.Links,
            Substitute.For<IUserManager>(),
            h.Library,
            h.Config,
            h.Remote,
            new CapturingLogger<MusicApiController>())
        {
            ControllerContext = new ControllerContext
            {
                HttpContext = new DefaultHttpContext
                {
                    User = new ClaimsPrincipal(new ClaimsIdentity(
                        new[] { new Claim(ClaimTypes.NameIdentifier, uid.ToString()) },
                        authenticationType: "Test"))
                }
            }
        };
        return controller;
    }

    private static QueueTrack Track(Guid? uid) => new()
    {
        ItemId = Guid.NewGuid().ToString("N"),
        Title = "Scrobble Me",
        RequestedBy = "tester",
        RequestedByUserId = uid,
        EnqueuedAt = DateTimeOffset.UtcNow
    };

    private static QueueTrack[] Tracks(params string[] ids)
        => ids.Select(id => new QueueTrack
        {
            ItemId = id,
            Title = $"Title {id}",
            RequestedBy = "tester",
            EnqueuedAt = DateTimeOffset.UtcNow
        }).ToArray();

    private sealed class FakeLinkStore : ILinkStore
    {
        private readonly Dictionary<Guid, LinkEntry> _byUser = new();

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
            _byUser[jellyfinUserId] = entry;
            return Task.FromResult(entry);
        }

        public Task<LinkEntry?> FindByJellyfinUserAsync(Guid jellyfinUserId, CancellationToken cancellationToken = default)
            => Task.FromResult(_byUser.TryGetValue(jellyfinUserId, out var e) ? e : null);

        public Task<LinkEntry?> FindByDiscordUserAsync(string discordId, CancellationToken cancellationToken = default)
            => Task.FromResult(_byUser.Values.FirstOrDefault(e => e.DiscordId == discordId));

        public Task UnlinkAsync(Guid jellyfinUserId, CancellationToken cancellationToken = default)
        {
            _byUser.Remove(jellyfinUserId);
            return Task.CompletedTask;
        }

        public Task<IReadOnlyList<LinkEntry>> GetAllAsync(CancellationToken cancellationToken = default)
            => Task.FromResult<IReadOnlyList<LinkEntry>>(_byUser.Values.ToList());
    }

    private sealed class StubResolver : IMusicResolver
    {
        public Task<IReadOnlyList<QueueTrack>> SearchAsync(string query, int limit, CancellationToken ct)
            => Task.FromResult<IReadOnlyList<QueueTrack>>(Tracks("s1"));

        public Task<QueueTrack?> RandomAsync(CancellationToken ct)
            => Task.FromResult<QueueTrack?>(Tracks("r")[0]);

        public Task<IReadOnlyList<QueueTrack>> LikedAsync(Guid jellyfinUserId, int limit, CancellationToken ct)
            => Task.FromResult<IReadOnlyList<QueueTrack>>(Tracks("l1"));

        public Task<PlayableItem?> ResolveAsync(string itemId, CancellationToken ct)
            => Task.FromResult<PlayableItem?>(new PlayableItem($"/fake/{itemId}", null));
    }

    private sealed class StubLocator : IFfmpegLocator
    {
        public string ResolveFfmpeg() => "/fake/ffmpeg";

        public string? ResolveFfprobe() => null;
    }

    private sealed class IdleLauncher : IFfmpegLauncher
    {
        public IRunningFfmpeg Start(string executable, IReadOnlyList<string> args)
            => throw new InvalidOperationException("playback not expected");
    }

    private sealed class FakeVoiceGateway : IVoiceGateway
    {
        public event Action<ulong>? VoiceServerChanged;

        public Task<IVoiceEndpoint> ConnectAsync(ulong guildId, ulong channelId, CancellationToken ct)
            => throw new InvalidOperationException("voice not expected");

        public int GetListenerCount(ulong guildId) => 0;

        public void Fire(ulong g) => VoiceServerChanged?.Invoke(g);
    }
}
