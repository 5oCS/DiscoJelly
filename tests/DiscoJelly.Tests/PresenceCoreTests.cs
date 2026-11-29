using Jellyfin.Plugin.DiscoJelly.Presence;

namespace DiscoJelly.Tests;

/// <summary>M3 core types + NullSink + SinkSelector (issue #32).</summary>
public sealed class PresenceCoreTests
{
    private sealed class RecordingSink : IPresenceSink
    {
        public RecordingSink(string name, bool available = true)
        {
            Name = name;
            IsAvailable = available;
        }

        public string Name { get; }

        public bool IsAvailable { get; }

        public List<string> Calls { get; } = new();

        public Task StartAsync(PresenceContext ctx, CancellationToken ct = default)
        {
            Calls.Add("start");
            return Task.CompletedTask;
        }

        public Task UpdateAsync(PresenceState state, CancellationToken ct = default)
        {
            Calls.Add("update");
            return Task.CompletedTask;
        }

        public Task StopAsync(PresenceContext ctx, bool immediate = false, CancellationToken ct = default)
        {
            Calls.Add(immediate ? "stop:immediate" : "stop");
            return Task.CompletedTask;
        }
    }

    private static PresenceState State(PresencePhase phase = PresencePhase.Playing)
        => new(
            SessionId: "s1",
            JellyfinUserId: Guid.NewGuid(),
            ItemId: Guid.NewGuid(),
            DiscordUserId: "123456789012345678",
            Phase: phase,
            Kind: MediaKind.Movie,
            Title: "Blade Runner 2049",
            Series: null,
            Season: null,
            Episode: null,
            Artist: null,
            Album: null,
            PositionTicks: 0,
            DurationTicks: 0,
            Year: 2017,
            StartedAt: DateTimeOffset.UtcNow);

    [Fact]
    public async Task NullSink_IsTerminal_NoOps()
    {
        Assert.Equal("null", NullSink.Instance.Name);
        Assert.True(NullSink.Instance.IsAvailable);

        var ctx = new PresenceContext(Guid.NewGuid(), "1", false, false, false, false);
        await NullSink.Instance.StartAsync(ctx);
        await NullSink.Instance.UpdateAsync(State());
        await NullSink.Instance.StopAsync(ctx);
        await NullSink.Instance.StopAsync(ctx, immediate: true);
    }

    [Fact]
    public void Selector_PrefersFirstAvailable()
    {
        var headless = new RecordingSink("headless");
        var bot = new RecordingSink("bot");
        var selector = new SinkSelector(headless, bot, NullSink.Instance);

        var selected = selector.Select(new PresenceContext(Guid.NewGuid(), "1", false, false, false, false));

        Assert.Same(headless, selected);
    }

    [Fact]
    public void Selector_SkipsUnavailable_HeadlessFirst()
    {
        var headless = new RecordingSink("headless", available: false);
        var bot = new RecordingSink("bot");
        var selector = new SinkSelector(headless, bot, NullSink.Instance);

        var selected = selector.Select(new PresenceContext(Guid.NewGuid(), "1", false, false, false, false));

        Assert.Same(bot, selected);
    }

    [Fact]
    public void Selector_AllUnavailable_FallsBackToNullSink()
    {
        var headless = new RecordingSink("headless", available: false);
        var bot = new RecordingSink("bot", available: false);
        var selector = new SinkSelector(headless, bot, NullSink.Instance);

        var selected = selector.Select(new PresenceContext(Guid.NewGuid(), "1", false, false, false, false));

        Assert.Same(NullSink.Instance, selected);
    }

    [Fact]
    public async Task SinkCalls_ReachTheSelectedSink()
    {
        var sink = new RecordingSink("only");
        var selector = new SinkSelector(sink, NullSink.Instance);
        var ctx = new PresenceContext(Guid.NewGuid(), "1", false, false, false, false);

        var selected = selector.Select(ctx)!;
        await selected.StartAsync(ctx);
        await selected.UpdateAsync(State());
        await selected.StopAsync(ctx);

        Assert.Equal(new[] { "start", "update", "stop" }, sink.Calls);
    }

    [Fact]
    public void MediaKind_UnknownIsDenyByDefaultBucket()
    {
        // The tracker classifies anything outside Movie/Episode/Song into
        // Unknown, and the decision layer refuses it.
        Assert.Equal(4, Enum.GetValues<MediaKind>().Length);
        Assert.Contains(MediaKind.Unknown, Enum.GetValues<MediaKind>());
    }

    [Fact]
    public void PresenceContext_CarriesPrivacyFlags()
    {
        var ctx = new PresenceContext(
            JellyfinUserId: Guid.NewGuid(),
            DiscordUserId: "42",
            UserOptOut: true,
            ItemIsPrivate: true,
            HasPrivateTag: true,
            HideFromResume: true);

        Assert.True(ctx.UserOptOut);
        Assert.True(ctx.ItemIsPrivate);
        Assert.True(ctx.HasPrivateTag);
        Assert.True(ctx.HideFromResume);
        Assert.Equal("42", ctx.DiscordUserId);
    }
}
