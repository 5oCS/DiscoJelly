using Jellyfin.Plugin.DiscoJelly.Music.Voice;

namespace DiscoJelly.Tests;

/// <summary>
/// Single-connection invariant + lifecycle for the voice connection manager
/// (M4.2/#40). Fake gateway/endpoint — no network, deterministic time.
/// </summary>
public sealed class VoiceConnectionManagerTests
{
    private static readonly DateTimeOffset T0 = DateTimeOffset.FromUnixTimeSeconds(1_800_000_000);

    [Fact]
    public async Task Join_First_Time_ConnectsOnce()
    {
        var gw = new FakeGateway();
        var mgr = NewManager(gw);

        var ep = await mgr.JoinAsync(1, 10);

        Assert.Single(gw.Connects);
        Assert.Equal((1UL, 10UL), gw.Connects[0]);
        Assert.Same(ep, gw.Endpoints[0]);
        Assert.True(mgr.IsConnected(1));
        Assert.Equal(1, mgr.ConnectionCount);
        await mgr.DisposeAsync();
    }

    [Fact]
    public async Task Join_SameChannel_IsNoop_SingleConnection()
    {
        var gw = new FakeGateway();
        var mgr = NewManager(gw);

        var first = await mgr.JoinAsync(1, 10);
        var second = await mgr.JoinAsync(1, 10);

        Assert.Same(first, second);
        Assert.Single(gw.Connects);
        Assert.Equal(0, gw.Endpoints[0].Moves);
        Assert.Equal(1, mgr.ConnectionCount);
        await mgr.DisposeAsync();
    }

    [Fact]
    public async Task Join_DifferentChannel_MovesInPlace_KeepsEndpoint()
    {
        var gw = new FakeGateway();
        var mgr = NewManager(gw);

        var first = await mgr.JoinAsync(1, 10);
        var moved = await mgr.JoinAsync(1, 20);

        Assert.Same(first, moved);
        Assert.Single(gw.Connects);      // move never re-enters the gateway
        Assert.Equal(1, gw.Endpoints[0].Moves);
        Assert.Equal(20UL, moved.ChannelId);
        Assert.Equal(1, mgr.ConnectionCount);
        await mgr.DisposeAsync();
    }

    [Fact]
    public async Task Leave_Disconnects_Cleans_AndRaisesEvent()
    {
        var gw = new FakeGateway();
        var mgr = NewManager(gw);
        ulong? leftGuild = null;
        mgr.Disconnected += g => leftGuild = g;

        await mgr.JoinAsync(1, 10);
        await mgr.LeaveAsync(1);

        Assert.Equal(1UL, leftGuild);
        Assert.Equal(1, gw.Endpoints[0].Disconnects);
        Assert.False(mgr.IsConnected(1));
        Assert.Equal(0, mgr.ConnectionCount);

        // Idempotent — second leave is a no-op.
        await mgr.LeaveAsync(1);
        Assert.Equal(1, gw.Endpoints[0].Disconnects);
        await mgr.DisposeAsync();
    }

    [Fact]
    public async Task DisposeAsync_LeavesEverything_AndBlocksNewJoins()
    {
        var gw = new FakeGateway();
        var mgr = NewManager(gw);
        await mgr.JoinAsync(1, 10);
        await mgr.JoinAsync(2, 20);

        await mgr.DisposeAsync();

        Assert.Equal(2, gw.Endpoints.Count);
        Assert.All(gw.Endpoints, ep => Assert.Equal(1, ep.Disconnects));
        Assert.Equal(0, mgr.ConnectionCount);
        await Assert.ThrowsAsync<ObjectDisposedException>(() => mgr.JoinAsync(3, 30));
        await mgr.DisposeAsync(); // idempotent
    }

    [Fact]
    public async Task VoiceServerChange_Reconnects_SameChannel_Transparently()
    {
        var gw = NewManager(out var mgr); // inline delay
        var first = await mgr.JoinAsync(1, 10);

        gw.FireVoiceServerChanged(1);

        Assert.Equal(2, gw.Connects.Count);
        Assert.Equal((1UL, 10UL), gw.Connects[1]);
        Assert.Equal(1, mgr.ConnectionCount);           // invariant: still one live connection
        var fresh = gw.Endpoints[1];
        Assert.False(fresh.Disconnects > 0);
        await mgr.DisposeAsync();
        _ = first;
    }

    [Fact]
    public async Task VoiceServerChange_PersistentFailure_DropsAtCap()
    {
        var gw = new FakeGateway { FailConnectsAfter = 1 };   // every reconnect dies
        var mgr = NewManager(gw, maxReconnects: 2);
        await mgr.JoinAsync(1, 10);

        gw.FireVoiceServerChanged(1);   // attempt 1 -> reconnect fails (kept)
        gw.FireVoiceServerChanged(1);   // attempt 2 -> reconnect fails (kept)
        gw.FireVoiceServerChanged(1);   // attempt 3 > cap -> dropped
        await Task.Yield();

        Assert.False(mgr.IsConnected(1));
        Assert.Equal(0, mgr.ConnectionCount);
        Assert.Equal(1, gw.Endpoints[0].Disconnects);
        await mgr.DisposeAsync();
    }

    [Fact]
    public async Task Reconnect_Resets_After_SuccessfulJoin()
    {
        var gw = new FakeGateway();
        var mgr = NewManager(gw, maxReconnects: 2);
        await mgr.JoinAsync(1, 10);

        gw.FireVoiceServerChanged(1);
        gw.FireVoiceServerChanged(1);
        Assert.True(mgr.IsConnected(1));   // cap not hit: attempts reset each time

        await mgr.DisposeAsync();
    }

    [Fact]
    public async Task IdleLeave_NoTrack_NoListeners_LeavesImmediately()
    {
        var gw = new FakeGateway { ListenerCount = 0 };
        var clock = new FakeClock(T0);
        var mgr = NewManager(gw, clock: clock);
        await mgr.JoinAsync(1, 10);

        await mgr.TickIdleAsync(_ => false);

        Assert.False(mgr.IsConnected(1));
        await mgr.DisposeAsync();
    }

    [Fact]
    public async Task IdleLeave_ActiveTrack_NeverLeaves()
    {
        var gw = new FakeGateway { ListenerCount = 0 };
        var clock = new FakeClock(T0);
        var mgr = NewManager(gw, clock: clock);
        await mgr.JoinAsync(1, 10);

        clock.Advance(TimeSpan.FromHours(2));
        await mgr.TickIdleAsync(_ => true);

        Assert.True(mgr.IsConnected(1));
        await mgr.DisposeAsync();
    }

    [Fact]
    public async Task IdleLeave_ListenersPresent_LeavesOnlyAfterTimeout()
    {
        var gw = new FakeGateway { ListenerCount = 3 };
        var clock = new FakeClock(T0);
        var mgr = NewManager(gw, clock: clock, idleSeconds: 60);
        await mgr.JoinAsync(1, 10);

        clock.Advance(TimeSpan.FromSeconds(59));
        await mgr.TickIdleAsync(_ => false);   // first observation: window starts HERE
        Assert.True(mgr.IsConnected(1), "window just started");

        clock.Advance(TimeSpan.FromSeconds(61));
        await mgr.TickIdleAsync(_ => false);
        Assert.False(mgr.IsConnected(1), "window elapsed -> left");
        await mgr.DisposeAsync();
    }

    [Fact]
    public async Task Touch_ResetsIdleWindow()
    {
        var gw = new FakeGateway { ListenerCount = 3 };
        var clock = new FakeClock(T0);
        var mgr = NewManager(gw, clock: clock, idleSeconds: 60);
        await mgr.JoinAsync(1, 10);

        clock.Advance(TimeSpan.FromSeconds(50));
        await mgr.TickIdleAsync(_ => false);   // starts the idle window
        mgr.Touch(1);                          // audio flowed
        clock.Advance(TimeSpan.FromSeconds(50));
        await mgr.TickIdleAsync(_ => false);   // window restarted at touch

        Assert.True(mgr.IsConnected(1), "touch deferred the leave");
        await mgr.DisposeAsync();
    }

    [Fact]
    public async Task SetSpeaking_ForwardsToEndpoint()
    {
        var gw = new FakeGateway();
        var mgr = NewManager(gw);
        await mgr.JoinAsync(1, 10);

        await mgr.SetSpeakingAsync(1, true);
        await mgr.SetSpeakingAsync(1, false);

        Assert.Equal(new[] { true, false }, gw.Endpoints[0].SpeakingLog);
        await mgr.DisposeAsync();
    }

    [Fact]
    public async Task ParallelJoins_KeepSingleConnection()
    {
        var gw = new FakeGateway();
        var mgr = NewManager(gw);

        var results = await Task.WhenAll(
            mgr.JoinAsync(1, 10), mgr.JoinAsync(1, 10), mgr.JoinAsync(1, 10));

        Assert.Equal(1, mgr.ConnectionCount);
        // Every returned endpoint is the one live connection.
        Assert.All(results, ep => Assert.Same(results[0], ep));
        Assert.Equal(1, gw.Endpoints.Count(ep => ep.Disconnects == 0));
        await mgr.DisposeAsync();
    }

    [Fact]
    public async Task UnknownGuild_ServerChange_IsIgnored()
    {
        var gw = new FakeGateway();
        var mgr = NewManager(gw);
        await mgr.JoinAsync(1, 10);

        gw.FireVoiceServerChanged(99);   // not tracked -> no reconnect

        Assert.Single(gw.Connects);
        Assert.True(mgr.IsConnected(1));
        await mgr.DisposeAsync();
    }

    private static VoiceConnectionManager NewManager(
        FakeGateway gateway,
        FakeClock? clock = null,
        int idleSeconds = 300,
        int maxReconnects = 3)
    {
        return new VoiceConnectionManager(
            gateway,
            () => new VoiceConnectionManagerOptions
            {
                VoiceIdleSeconds = idleSeconds,
                MaxReconnectAttempts = maxReconnects,
                ReconnectDelay = TimeSpan.Zero
            },
            clock ?? new FakeClock(T0),
            static (_, _) => Task.CompletedTask);
    }

    private static FakeGateway NewManager(out VoiceConnectionManager mgr)
    {
        var gw = new FakeGateway();
        mgr = NewManager(gw);
        return gw;
    }

    /// <summary>Scripted gateway: records connects, replays events.</summary>
    private sealed class FakeGateway : IVoiceGateway
    {
        public event Action<ulong>? VoiceServerChanged;

        public List<(ulong Guild, ulong Channel)> Connects { get; } = new();

        public List<FakeEndpoint> Endpoints { get; } = new();

        public int ListenerCount { get; set; } = 2;

        /// <summary>When >= 0: connect attempts beyond this count throw
        /// (drives the reconnect-cap test).</summary>
        public int FailConnectsAfter { get; set; } = -1;

        public Task<IVoiceEndpoint> ConnectAsync(ulong guildId, ulong channelId, CancellationToken ct)
        {
            Connects.Add((guildId, channelId));
            if (FailConnectsAfter >= 0 && Connects.Count > FailConnectsAfter)
            {
                throw new InvalidOperationException("simulated connect failure");
            }

            var ep = new FakeEndpoint(guildId, channelId, ListenerCount);
            Endpoints.Add(ep);
            return Task.FromResult<IVoiceEndpoint>(ep);
        }

        public int GetListenerCount(ulong guildId) => ListenerCount;

        public void FireVoiceServerChanged(ulong guildId)
            => VoiceServerChanged?.Invoke(guildId);
    }

    private sealed class FakeEndpoint : IVoiceEndpoint
    {
        private readonly int _listeners;

        public FakeEndpoint(ulong guildId, ulong channelId, int listeners)
        {
            GuildId = guildId;
            ChannelId = channelId;
            _listeners = listeners;
        }

        public ulong GuildId { get; }

        public ulong ChannelId { get; set; }

        public bool IsConnected { get; private set; } = true;

        public int ListenerCount => IsConnected ? _listeners : 0;

        public bool IsSpeaking { get; private set; }

        public int Moves { get; private set; }

        public int Disconnects { get; private set; }

        public List<bool> SpeakingLog { get; } = new();

        public Task<Stream> CreatePcmStreamAsync(CancellationToken ct)
            => Task.FromResult<Stream>(new MemoryStream());

        public Task SetSpeakingAsync(bool speaking, CancellationToken ct)
        {
            IsSpeaking = speaking;
            SpeakingLog.Add(speaking);
            return Task.CompletedTask;
        }

        public Task MoveAsync(ulong channelId, CancellationToken ct)
        {
            Moves++;
            ChannelId = channelId;
            return Task.CompletedTask;
        }

        public Task DisconnectAsync(CancellationToken ct)
        {
            Disconnects++;
            IsConnected = false;
            return Task.CompletedTask;
        }
    }
}
