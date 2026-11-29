using Jellyfin.Plugin.DiscoJelly.Configuration;
using Jellyfin.Plugin.DiscoJelly.Presence;

namespace DiscoJelly.Tests;

/// <summary>Presence gate matrix — one truth for the whole plugin (#34).</summary>
public sealed class PresenceDecisionTests
{
    private static PluginConfiguration EnabledConfig()
        => new()
        {
            PresenceEnabled = true,
            PresenceKinds = new List<string> { "Movie", "Episode", "Song" },
            HideWhilePaused = true,
        };

    private static PresenceState State(
        MediaKind kind = MediaKind.Movie,
        PresencePhase phase = PresencePhase.Playing)
        => new(
            SessionId: "s",
            JellyfinUserId: Guid.NewGuid(),
            ItemId: Guid.NewGuid(),
            DiscordUserId: "1",
            Phase: phase,
            Kind: kind,
            Title: "T",
            Series: null,
            Season: null,
            Episode: null,
            Artist: null,
            Album: null,
            PositionTicks: 0,
            DurationTicks: 0,
            Year: null,
            StartedAt: DateTimeOffset.UtcNow);

    private static PresenceContext Ctx(
        bool linked = true,
        bool optOut = false,
        bool itemPrivate = false,
        bool privateTag = false,
        bool hideFromResume = false)
        => new(
            JellyfinUserId: Guid.NewGuid(),
            DiscordUserId: linked ? "1" : null,
            UserOptOut: optOut,
            ItemIsPrivate: itemPrivate,
            HasPrivateTag: privateTag,
            HideFromResume: hideFromResume);

    private static (PresenceAction Action, PresenceAction Reason) Eval(
        PluginConfiguration cfg,
        PresenceContext? ctx = null,
        PresenceState? state = null)
        => PresenceDecision.Evaluate(ctx ?? Ctx(), state ?? State(), cfg);

    [Fact]
    public void HappyPath_Publishes()
    {
        var (action, reason) = Eval(EnabledConfig());

        Assert.Equal(PresenceAction.Ok, action);
        Assert.Equal(PresenceAction.Ok, reason);
    }

    [Fact]
    public void Disabled_Clears()
    {
        var cfg = EnabledConfig();
        cfg.PresenceEnabled = false;

        var (action, reason) = Eval(cfg);

        Assert.Equal(PresenceAction.Clear, action);
        Assert.Equal(PresenceAction.Disabled, reason);
    }

    [Fact]
    public void NotLinked_Clears()
    {
        var (action, reason) = Eval(EnabledConfig(), Ctx(linked: false));

        Assert.Equal(PresenceAction.Clear, action);
        Assert.Equal(PresenceAction.NotLinked, reason);
    }

    [Fact]
    public void UserOptOut_Clears_BeforeAnyItemGate()
    {
        var (action, reason) = Eval(EnabledConfig(), Ctx(optOut: true, itemPrivate: true));

        Assert.Equal(PresenceAction.Clear, action);
        Assert.Equal(PresenceAction.UserOptOut, reason);
    }

    [Theory]
    [InlineData(MediaKind.Unknown, PresenceAction.UnknownKind)]
    [InlineData(MediaKind.Song, PresenceAction.KindFiltered)] // not in allowlist below
    public void KindGates_Clear(MediaKind kind, PresenceAction expected)
    {
        var cfg = EnabledConfig();
        cfg.PresenceKinds = new List<string> { "Movie" };

        var (action, reason) = Eval(cfg, state: State(kind));

        Assert.Equal(PresenceAction.Clear, action);
        Assert.Equal(expected, reason);
    }

    [Fact]
    public void UnknownKind_DenyByDefault_EvenWhenAllowlisted()
    {
        var cfg = EnabledConfig();
        cfg.PresenceKinds = new List<string> { "Movie", "Episode", "Song", "Unknown" };

        var (action, reason) = Eval(cfg, state: State(MediaKind.Unknown));

        Assert.Equal(PresenceAction.Clear, action);
        Assert.Equal(PresenceAction.UnknownKind, reason);
    }

    [Fact]
    public void PrivateLibrary_Clears()
    {
        var (action, reason) = Eval(EnabledConfig(), Ctx(itemPrivate: true));

        Assert.Equal(PresenceAction.Clear, action);
        Assert.Equal(PresenceAction.PrivateLibrary, reason);
    }

    [Fact]
    public void PrivateTag_Clears()
    {
        var (action, reason) = Eval(EnabledConfig(), Ctx(privateTag: true));

        Assert.Equal(PresenceAction.Clear, action);
        Assert.Equal(PresenceAction.PrivateTag, reason);
    }

    [Fact]
    public void HiddenItem_Clears()
    {
        var (action, reason) = Eval(EnabledConfig(), Ctx(hideFromResume: true));

        Assert.Equal(PresenceAction.Clear, action);
        Assert.Equal(PresenceAction.HiddenItem, reason);
    }

    [Fact]
    public void Paused_WhenHideWhilePaused_Clears()
    {
        var (action, reason) = Eval(EnabledConfig(), state: State(phase: PresencePhase.Paused));

        Assert.Equal(PresenceAction.Clear, action);
        Assert.Equal(PresenceAction.PausedHidden, reason);
    }

    [Fact]
    public void Paused_WhenShowWhilePaused_Publishes()
    {
        var cfg = EnabledConfig();
        cfg.HideWhilePaused = false;

        var (action, reason) = Eval(cfg, state: State(phase: PresencePhase.Paused));

        Assert.Equal(PresenceAction.Ok, action);
        Assert.Equal(PresenceAction.Ok, reason);
    }

    [Fact]
    public void Stopped_AlwaysClears()
    {
        var (action, reason) = Eval(EnabledConfig(), state: State(phase: PresencePhase.Stopped));

        Assert.Equal(PresenceAction.Clear, action);
        Assert.Equal(PresenceAction.Ok, reason);
    }

    [Fact]
    public void InstanceEvaluate_UsesLiveConfig()
    {
        var config = new FakeConfigProvider { Config = EnabledConfig() };
        var decision = new PresenceDecision(config);
        var ctx = Ctx();

        var (action, _) = decision.Evaluate(ctx, State());
        Assert.Equal(PresenceAction.Ok, action);

        config.Config.PresenceEnabled = false;
        var (action2, reason2) = decision.Evaluate(ctx, State());
        Assert.Equal(PresenceAction.Clear, action2);
        Assert.Equal(PresenceAction.Disabled, reason2);
    }
}
