using Jellyfin.Database.Implementations.Entities;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.Session;
using Jellyfin.Plugin.DiscoJelly.Configuration;
using Jellyfin.Plugin.DiscoJelly.Presence;
using Jellyfin.Plugin.DiscoJelly.Tracking;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.Movies;
using MediaBrowser.Controller.Entities.TV;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;

namespace DiscoJelly.Tests;

/// <summary>
/// Playback events → per-user presence decisions → sink calls (issue #33).
/// Jellyfin event plumbing is exercised through an ISessionManager
/// substitute so the real handler wiring (Attach) is under test.
/// </summary>
public sealed class PlaybackTrackerTests
{
    private sealed class RecordingSink : IPresenceSink
    {
        // Per-user pipelines publish in parallel (their gates are per user),
        // so this sink can be called from multiple threads at once — a plain
        // List.Add loses entries under contention (was: TwoUsers flake on
        // Windows CI, issue #97 PR notes).
        private readonly object _sync = new();

        public List<object[]> Calls { get; } = new();

        public string Name => "recording";

        public bool IsAvailable => true;

        public int UpdateCount => Calls.Count(c => c[0] is "update");

        public PresenceState? LastState
            => Calls.LastOrDefault(c => c[0] is "update")?[1] as PresenceState;

        public Task StartAsync(PresenceContext ctx, CancellationToken ct = default)
        {
            lock (_sync)
            {
                Calls.Add(new object[] { "start", ctx });
            }

            return Task.CompletedTask;
        }

        public Task UpdateAsync(PresenceState state, CancellationToken ct = default)
        {
            lock (_sync)
            {
                Calls.Add(new object[] { "update", state });
            }

            return Task.CompletedTask;
        }

        public Task StopAsync(PresenceContext ctx, bool immediate = false, CancellationToken ct = default)
        {
            lock (_sync)
            {
                Calls.Add(new object[] { "stop", ctx, immediate });
            }

            return Task.CompletedTask;
        }

        public bool HasStop => Calls.Any(c => c[0] is "stop");
        public bool LastStopImmediate => Calls.LastOrDefault(c => c[0] is "stop") is { } c && (bool)c[2];
    }

    private sealed class Harness
    {
        public Harness()
        {
            Sessions = Substitute.For<ISessionManager>();
            Config = new FakeConfigProvider
            {
                Config = new PluginConfiguration
                {
                    PresenceEnabled = true,
                    PresenceKinds = new List<string> { "Movie", "Episode", "Song" },
                    HideWhilePaused = true,
                    PresenceClearDelaySeconds = 30,
                },
            };
            Links = new PresenceLinkStore(new FakeSecretStore());
            Sink = new RecordingSink();
            Selector = new SinkSelector(Sink, NullSink.Instance);
            Decision = new PresenceDecision(Config);
            Artwork = new ArtworkResolver(Config);
            Tracker = new PlaybackTracker(
                Config,
                Sessions,
                Links,
                Selector,
                Decision,
                Artwork,
                NullLogger<PlaybackTracker>.Instance);
            Tracker.StartAsync(CancellationToken.None).GetAwaiter().GetResult();
        }

        public ISessionManager Sessions { get; }

        public FakeConfigProvider Config { get; }

        public PresenceLinkStore Links { get; }

        public RecordingSink Sink { get; }

        public SinkSelector Selector { get; }

        public PresenceDecision Decision { get; }

        public ArtworkResolver Artwork { get; }

        public PlaybackTracker Tracker { get; }

        public Guid LinkUser(string discordId = "424242424242424242")
        {
            var id = Guid.NewGuid();
            Links.SetAsync(new PresenceLink
            {
                JellyfinUserId = id,
                DiscordUserId = discordId,
                AccessToken = "at",
                RefreshToken = "rt",
                GrantedAt = DateTimeOffset.UtcNow,
                ExpiresAt = DateTimeOffset.UtcNow.AddDays(7),
                LinkedAt = DateTimeOffset.UtcNow,
            }).GetAwaiter().GetResult();
            return id;
        }

        public async Task Quiesce() => await Tracker.WhenProcessedAsync();

        public static User NewUser(Guid id)
        => new("tester", "auth-provider", "reset-provider") { Id = id };

        public void RaiseStart(BaseItem item, Guid userId, long positionTicks = 0, string playSession = "play-1")
        {
            Sessions.PlaybackStart += Raise.EventWith(
                Sessions,
                new PlaybackProgressEventArgs
                {
                    Users = new List<User> { NewUser(userId) },
                    PlaybackPositionTicks = positionTicks,
                    Item = item,
                    IsPaused = false,
                    IsAutomated = false,
                    PlaySessionId = playSession,
                });
        }

        public void RaiseProgress(
            BaseItem item,
            Guid userId,
            long positionTicks,
            bool isPaused = false,
            bool isAutomated = false,
            string playSession = "play-1")
        {
            Sessions.PlaybackProgress += Raise.EventWith(
                Sessions,
                new PlaybackProgressEventArgs
                {
                    Users = new List<User> { NewUser(userId) },
                    PlaybackPositionTicks = positionTicks,
                    Item = item,
                    IsPaused = isPaused,
                    IsAutomated = isAutomated,
                    PlaySessionId = playSession,
                });
        }

        public void RaiseStop(BaseItem item, Guid userId, long positionTicks = 0, string playSession = "play-1")
        {
            Sessions.PlaybackStopped += Raise.EventWith(
                Sessions,
                new PlaybackStopEventArgs
                {
                    Users = new List<User> { NewUser(userId) },
                    PlaybackPositionTicks = positionTicks,
                    Item = item,
                    IsPaused = false,
                    IsAutomated = false,
                    PlaySessionId = playSession,
                    PlayedToCompletion = true,
                });
        }
    }

    private static Movie NewMovie(string title = "Arrival")
        => new()
        {
            Id = Guid.NewGuid(),
            Name = title,
            RunTimeTicks = TimeSpan.FromMinutes(100).Ticks,
            ProductionYear = 2016,
        };

    private static Episode NewEpisode(string title = "Pilot")
        => new()
        {
            Id = Guid.NewGuid(),
            Name = title,
            SeriesName = "Breaking Bad",
            ParentIndexNumber = 1,
            IndexNumber = 1,
            RunTimeTicks = TimeSpan.FromMinutes(45).Ticks,
        };

    [Fact]
    public async Task Start_PublishesPlayingPresence_ForLinkedUser()
    {
        var h = new Harness();
        var user = h.LinkUser();
        var movie = NewMovie();

        h.RaiseStart(movie, user);
        await h.Quiesce();

        Assert.True(h.Sink.UpdateCount >= 1);
        var state = h.Sink.LastState!;
        Assert.Equal(PresencePhase.Playing, state.Phase);
        Assert.Equal(MediaKind.Movie, state.Kind);
        Assert.Equal("Arrival", state.Title);
        Assert.Equal(user, state.JellyfinUserId);
        Assert.Equal("424242424242424242", state.DiscordUserId);
    }

    [Fact]
    public async Task Start_WithoutLink_PublishesNothing()
    {
        var h = new Harness();
        var unlinked = Guid.NewGuid();

        h.RaiseStart(NewMovie(), unlinked);
        await h.Quiesce();

        Assert.Equal(0, h.Sink.UpdateCount);
        Assert.False(h.Sink.HasStop);
    }

    [Fact]
    public async Task Start_WhenDisabled_PublishesNothing()
    {
        var h = new Harness();
        h.Config.Config.PresenceEnabled = false;
        var user = h.LinkUser();

        h.RaiseStart(NewMovie(), user);
        await h.Quiesce();

        Assert.Equal(0, h.Sink.UpdateCount);
    }

    [Fact]
    public async Task Progress_WithoutPositionChange_EmitsNothing()
    {
        var h = new Harness();
        var user = h.LinkUser();
        var movie = NewMovie();
        h.RaiseStart(movie, user, positionTicks: 1000);
        await h.Quiesce();
        var before = h.Sink.UpdateCount;

        h.RaiseProgress(movie, user, positionTicks: 1000);
        await h.Quiesce();

        Assert.Equal(before, h.Sink.UpdateCount); // stall/gap: no update
    }

    [Fact]
    public async Task Progress_AutomatedTicks_AreIgnored()
    {
        var h = new Harness();
        var user = h.LinkUser();
        var movie = NewMovie();
        h.RaiseStart(movie, user, positionTicks: 0);
        await h.Quiesce();
        var before = h.Sink.UpdateCount;

        h.RaiseProgress(movie, user, positionTicks: 5000, isAutomated: true);
        await h.Quiesce();

        Assert.Equal(before, h.Sink.UpdateCount);
    }

    [Fact]
    public async Task Pause_AndResume_EmitPhaseTransitions_WhenVisible()
    {
        var h = new Harness();
        h.Config.Config.HideWhilePaused = false; // show the paused state
        var user = h.LinkUser();
        var movie = NewMovie();
        h.RaiseStart(movie, user, positionTicks: 100);
        await h.Quiesce();

        h.RaiseProgress(movie, user, positionTicks: 100, isPaused: true);
        await h.Quiesce();
        Assert.Equal(PresencePhase.Paused, h.Sink.LastState!.Phase);

        h.RaiseProgress(movie, user, positionTicks: 100, isPaused: false);
        await h.Quiesce();
        Assert.Equal(PresencePhase.Playing, h.Sink.LastState!.Phase);
    }

    [Fact]
    public async Task Pause_WhenHideWhilePaused_ClearsPresence()
    {
        var h = new Harness(); // HideWhilePaused = true in the harness
        var user = h.LinkUser();
        var movie = NewMovie();
        h.RaiseStart(movie, user, positionTicks: 100);
        await h.Quiesce();
        Assert.False(h.Sink.HasStop);

        h.RaiseProgress(movie, user, positionTicks: 100, isPaused: true);
        await h.Quiesce();

        Assert.True(h.Sink.HasStop); // cleared, not published
        Assert.Equal(PresenceAction.PausedHidden, h.Tracker.LastDecisions[user].Reason);
    }

    [Fact]
    public async Task SeekBack_EmitsNewBaseline()
    {
        var h = new Harness();
        var user = h.LinkUser();
        var movie = NewMovie();
        h.RaiseStart(movie, user, positionTicks: 6000);
        await h.Quiesce();

        h.RaiseProgress(movie, user, positionTicks: 1000); // jump backwards
        await h.Quiesce();

        Assert.Equal(1000, h.Sink.LastState!.PositionTicks);
    }

    [Fact]
    public async Task ForwardTicks_AdvancePosition()
    {
        var h = new Harness();
        var user = h.LinkUser();
        var movie = NewMovie();
        h.RaiseStart(movie, user, positionTicks: 1000);
        await h.Quiesce();

        h.RaiseProgress(movie, user, positionTicks: 7000);
        await h.Quiesce();

        Assert.Equal(7000, h.Sink.LastState!.PositionTicks);
        Assert.Equal(PresencePhase.Playing, h.Sink.LastState!.Phase);
    }

    [Fact]
    public async Task Stop_EmitsStopped_ThenStopsSink()
    {
        var h = new Harness();
        var user = h.LinkUser();
        var movie = NewMovie();
        h.RaiseStart(movie, user, positionTicks: 500);
        await h.Quiesce();

        h.RaiseStop(movie, user, positionTicks: 500);
        await h.Quiesce();

        Assert.Equal(PresencePhase.Stopped, h.Sink.LastState!.Phase);
        Assert.True(h.Sink.HasStop);
        Assert.False(h.Sink.LastStopImmediate); // normal stop waits per config
    }

    [Fact]
    public async Task RestartWithinResumeWindow_ReusesSessionId()
    {
        var h = new Harness();
        var user = h.LinkUser();
        var movie = NewMovie();
        h.RaiseStart(movie, user);
        await h.Quiesce();
        var firstId = h.Sink.LastState!.SessionId;

        h.RaiseStop(movie, user);
        await h.Quiesce();

        h.RaiseStart(movie, user); // quick back-to-back restart
        await h.Quiesce();

        Assert.Equal(firstId, h.Sink.LastState!.SessionId);
    }

    [Fact]
    public async Task Unlink_ClearsPresenceImmediately()
    {
        var h = new Harness();
        var user = h.LinkUser();
        var movie = NewMovie();
        h.RaiseStart(movie, user);
        await h.Quiesce();
        Assert.False(h.Sink.HasStop);

        await h.Links.DeleteAsync(user);
        await h.Quiesce();

        Assert.True(h.Sink.HasStop);
        Assert.True(h.Sink.LastStopImmediate); // unlink = immediate, no delay
    }

    [Fact]
    public async Task PrivateTaggedItem_NeverPublishes()
    {
        var h = new Harness();
        h.Config.Config.PresencePrivateTags = new List<string> { "hidden" };
        var user = h.LinkUser();
        var movie = NewMovie();
        movie.Tags = new[] { "hidden" };

        h.RaiseStart(movie, user);
        await h.Quiesce();

        Assert.Equal(0, h.Sink.UpdateCount);
    }

    [Fact]
    public async Task OptedOutUser_NeverPublishes()
    {
        var h = new Harness();
        var user = h.LinkUser();
        h.Config.Config.PresenceOptOutUserIds = new List<Guid> { user };

        h.RaiseStart(NewMovie(), user);
        await h.Quiesce();

        Assert.Equal(0, h.Sink.UpdateCount);
    }

    [Fact]
    public async Task KindNotToggled_NeverPublishes()
    {
        var h = new Harness();
        h.Config.Config.PresenceKinds = new List<string> { "Episode" }; // movies off
        var user = h.LinkUser();

        h.RaiseStart(NewMovie(), user);
        await h.Quiesce();

        Assert.Equal(0, h.Sink.UpdateCount);
    }

    [Fact]
    public async Task Episode_MapsSeriesAndEpisodeNumbers()
    {
        var h = new Harness();
        var user = h.LinkUser();

        h.RaiseStart(NewEpisode(), user);
        await h.Quiesce();

        var state = h.Sink.LastState!;
        Assert.Equal(MediaKind.Episode, state.Kind);
        Assert.Equal("Breaking Bad", state.Series);
        Assert.Equal(1, state.Season);
        Assert.Equal(1, state.Episode);
    }

    [Fact]
    public async Task TwoUsers_SameSession_TrackIndependently()
    {
        var h = new Harness();
        var alice = h.LinkUser("111111111111111111");
        var bob = h.LinkUser("222222222222222222");
        var movie = NewMovie();

        h.RaiseStart(movie, alice);
        h.RaiseStart(movie, bob);
        await h.Quiesce();

        var states = h.Sink.Calls
            .Where(c => c[0] is "update")
            .Select(c => (PresenceState)c[1])
            .ToList();

        Assert.Contains(states, s => s.JellyfinUserId == alice && s.DiscordUserId == "111111111111111111");
        Assert.Contains(states, s => s.JellyfinUserId == bob && s.DiscordUserId == "222222222222222222");
    }

    [Fact]
    public async Task LastDecisions_ExplainsWhyNothingShows()
    {
        var h = new Harness();
        var unlinked = Guid.NewGuid();

        h.RaiseStart(NewMovie(), unlinked);
        await h.Quiesce();

        Assert.Contains(h.Tracker.LastDecisions, kv =>
            kv.Key == unlinked && kv.Value.Reason == PresenceAction.NotLinked);
    }

    [Fact]
    public async Task ThemeMedia_NeverPublishes()
    {
        var h = new Harness();
        var user = h.LinkUser();
        var theme = NewMovie("Theme");
        theme.ExtraType = MediaBrowser.Model.Entities.ExtraType.ThemeSong;

        h.RaiseStart(theme, user);
        await h.Quiesce();

        Assert.Equal(0, h.Sink.UpdateCount);
    }

    [Fact]
    public async Task Shutdown_StopsActivePresenceImmediately()
    {
        var h = new Harness();
        var user = h.LinkUser();
        h.RaiseStart(NewMovie(), user);
        await h.Quiesce();

        await h.Tracker.StopAsync(CancellationToken.None);

        Assert.True(h.Sink.HasStop);
        Assert.True(h.Sink.LastStopImmediate);
    }
}
