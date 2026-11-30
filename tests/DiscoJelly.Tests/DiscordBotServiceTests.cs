using Jellyfin.Plugin.DiscoJelly.Bot;
using Jellyfin.Plugin.DiscoJelly.Commands;
using Jellyfin.Plugin.DiscoJelly.Configuration;
using Jellyfin.Plugin.DiscoJelly.Security;

namespace DiscoJelly.Tests;

/// <summary>
/// Issue #19: deterministic backoff math plus the connection state machine
/// (idle without token, connect, publish, reconnect after drop, token
/// rotation, config-change republish) driven against a fake gateway with
/// an injected instant delay.
/// </summary>
public sealed class DiscordBotServiceTests
{
    private const string TokenName = DiscordBotService.BotTokenSecretName;

    // ---------------------------------------------------------------- backoff

    [Fact]
    public void Backoff_IsDeterministicUnderSeededRandom()
    {
        var first = DiscordBotService.CalculateBackoff(3, new Random(1234));
        var second = DiscordBotService.CalculateBackoff(3, new Random(1234));

        Assert.Equal(first, second);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(5)]
    [InlineData(9)]
    [InlineData(50)]
    public void Backoff_StaysWithinJitteredBoundsAndHardCap(int attempt)
    {
        var rng = new Random(7);
        var baseMs = Math.Min(1000d * Math.Pow(2, attempt - 1), 60_000);

        for (var i = 0; i < 250; i++)
        {
            var ms = DiscordBotService.CalculateBackoff(attempt, rng).TotalMilliseconds;

            Assert.True(ms <= 60_000, $"attempt {attempt}: {ms} exceeds 60s cap");
            Assert.True(ms >= (baseMs * 0.8) - 0.001, $"attempt {attempt}: {ms} below jitter floor");
            Assert.True(ms <= (baseMs * 1.2) + 0.001, $"attempt {attempt}: {ms} above jitter ceiling");
        }
    }

    [Fact]
    public void Backoff_JitterActuallyVaries()
    {
        var rng = new Random(99);
        var samples = Enumerable.Range(0, 50)
            .Select(_ => DiscordBotService.CalculateBackoff(1, rng).TotalMilliseconds)
            .Distinct()
            .Count();

        Assert.True(samples > 1, "jitter produced no variation");
    }

    [Fact]
    public void Backoff_GrowsMonotonicBase_WithSeededSequence()
    {
        // Same seed, attempts 1..4: bases 1s, 2s, 4s, 8s — jitter factor is
        // identical for equal draws, so ordering of bases must be preserved
        // once sampled once per attempt with separate identical seeds.
        var a1 = DiscordBotService.CalculateBackoff(1, new Random(5)).TotalMilliseconds;
        var a2 = DiscordBotService.CalculateBackoff(2, new Random(5)).TotalMilliseconds;
        var a3 = DiscordBotService.CalculateBackoff(3, new Random(5)).TotalMilliseconds;

        Assert.True(a1 < a2, $"{a1} !< {a2}");
        Assert.True(a2 < a3, $"{a2} !< {a3}");
    }

    // ------------------------------------------------------------ state machine

    private sealed class Harness
    {
        private readonly string _dir = Path.Combine(
            Path.GetTempPath(),
            "discojelly-botsvc-" + Guid.NewGuid().ToString("N"));

        public Harness()
        {
            Directory.CreateDirectory(_dir);
            Config = new FakeConfigProvider();
            Gateway = new FakeGateway();
            ServiceLog = new CapturingLogger<DiscordBotService>();
            Secrets = new AesGcmSecretStore(new CapturingLogger<AesGcmSecretStore>(), () => _dir);
            Registry = new CommandRegistry(new CapturingLogger<CommandRegistry>(), Config);
            Service = new DiscordBotService(
                Secrets,
                Gateway,
                Config,
                Registry,
                ServiceLog,
                new Random(42),
                (_, _) => Task.CompletedTask); // instant backoff for tests
        }

        public FakeConfigProvider Config { get; }

        public FakeGateway Gateway { get; }

        public CapturingLogger<DiscordBotService> ServiceLog { get; }

        public ISecretStore Secrets { get; }

        public CommandRegistry Registry { get; }

        public DiscordBotService Service { get; }

        public Task StartAsync() => Service.StartAsync(CancellationToken.None);

        public Task StopAsync() => Service.StopAsync(CancellationToken.None);
    }

    private static async Task WaitUntilAsync(Func<bool> condition, string what, int timeoutMs = 8000)
    {
        var deadline = Environment.TickCount64 + timeoutMs;
        while (!condition())
        {
            if (Environment.TickCount64 > deadline)
            {
                throw new TimeoutException($"Timed out waiting for: {what}");
            }

            await Task.Delay(10);
        }
    }

    [Fact]
    public async Task NoToken_StaysIdle_NeverLogsIn()
    {
        var h = new Harness();

        await h.StartAsync();
        await Task.Delay(100); // give the loop a chance to misbehave

        Assert.Equal(BotState.Stopped, h.Service.State);
        Assert.Equal(0, h.Gateway.LoginCalls);
        Assert.True(h.ServiceLog.Contains("Bot token not configured"));

        await h.StopAsync();
        Assert.Equal(BotState.Stopped, h.Service.State);
    }

    [Fact]
    public async Task Connect_LogsInOnce_PublishesPlaceholders_StaysConnected()
    {
        var h = new Harness();
        h.Config.Config.CommandScope = CommandScope.Global;
        await h.Secrets.SetAsync(TokenName, "token-A");

        await h.StartAsync();
        await WaitUntilAsync(() => h.Service.State == BotState.Connected, "connect");

        Assert.Equal(1, h.Gateway.LoginCalls);
        Assert.Equal("token-A", h.Gateway.LastLoginToken);
        Assert.Equal(5, h.Registry.Count); // music placeholder now real commands

        var published = Assert.Single(h.Gateway.GlobalPublishes);
        Assert.Contains("discojelly-ping", published);

        await h.StopAsync();
        Assert.Equal(BotState.Stopped, h.Service.State);

        // One reset before the first login, one clean shutdown at the end.
        Assert.Equal(2, h.Gateway.StopCalls);
    }

    [Fact]
    public async Task GuildOnlyScope_PublishesOnlyToAllowlistedGuilds()
    {
        var h = new Harness();
        h.Config.Config.CommandScope = CommandScope.GuildOnly;
        h.Config.Config.GuildAllowlist = new List<ulong> { 5, 7 };
        await h.Secrets.SetAsync(TokenName, "token-A");

        await h.StartAsync();
        await WaitUntilAsync(() => h.Service.State == BotState.Connected, "connect");

        await WaitUntilAsync(() => h.Gateway.GuildPublishes.Count == 2, "guild publishes");
        Assert.Empty(h.Gateway.GlobalPublishes);
        Assert.Equal(new ulong[] { 5, 7 }, h.Gateway.GuildPublishes.Select(p => p.GuildId));

        await h.StopAsync();
    }

    [Fact]
    public async Task LoginFailure_BacksOffThenRecovers()
    {
        var h = new Harness();
        h.Config.Config.CommandScope = CommandScope.Global;
        await h.Secrets.SetAsync(TokenName, "token-A");
        h.Gateway.LoginException = new InvalidOperationException("simulated auth rejection");

        await h.StartAsync();

        await WaitUntilAsync(() => h.Service.State == BotState.Connected, "recovery after failed login");
        Assert.Equal(2, h.Gateway.LoginCalls);
        Assert.True(h.ServiceLog.Contains("Gateway attempt failed"));

        await h.StopAsync();
    }

    [Fact]
    public async Task Disconnect_TriggersReconnectCycle()
    {
        var h = new Harness();
        h.Config.Config.CommandScope = CommandScope.Global;
        await h.Secrets.SetAsync(TokenName, "token-A");

        await h.StartAsync();
        await WaitUntilAsync(() => h.Service.State == BotState.Connected, "initial connect");

        h.Gateway.DropConnection();

        await WaitUntilAsync(() => h.Gateway.LoginCalls == 2, "re-login after drop");
        await WaitUntilAsync(() => h.Service.State == BotState.Connected, "reconnected");

        await h.StopAsync();
    }

    [Fact]
    public async Task TokenRotation_RestartsGatewayWithNewToken()
    {
        var h = new Harness();
        h.Config.Config.CommandScope = CommandScope.Global;
        await h.Secrets.SetAsync(TokenName, "token-A");

        await h.StartAsync();
        await WaitUntilAsync(() => h.Service.State == BotState.Connected, "initial connect");

        await h.Secrets.SetAsync(TokenName, "token-B");
        h.Service.NotifyTokenChanged();

        await WaitUntilAsync(
            () => h.Gateway.LoginCalls == 2 && h.Gateway.LastLoginToken == "token-B",
            "re-login with rotated token");
        await WaitUntilAsync(() => h.Service.State == BotState.Connected, "connected after rotation");

        await h.StopAsync();
    }

    [Fact]
    public async Task TokenClear_ShutsGatewayDownWithoutRelogin()
    {
        var h = new Harness();
        h.Config.Config.CommandScope = CommandScope.Global;
        await h.Secrets.SetAsync(TokenName, "token-A");

        await h.StartAsync();
        await WaitUntilAsync(() => h.Service.State == BotState.Connected, "initial connect");

        await h.Secrets.DeleteAsync(TokenName);
        h.Service.NotifyTokenChanged();

        await WaitUntilAsync(() => h.Service.State == BotState.Stopped, "idle after token clear");
        Assert.Equal(1, h.Gateway.LoginCalls);

        await h.StopAsync();
    }

    [Fact]
    public async Task ConfigChange_RepublishesWithoutReconnecting()
    {
        var h = new Harness();
        h.Config.Config.CommandScope = CommandScope.Global;
        await h.Secrets.SetAsync(TokenName, "token-A");

        await h.StartAsync();
        await WaitUntilAsync(() => h.Service.State == BotState.Connected, "initial connect");
        Assert.Single(h.Gateway.GlobalPublishes);

        h.Config.Config.CommandScope = CommandScope.GuildOnly;
        h.Config.Config.GuildAllowlist = new List<ulong> { 9 };
        h.Config.RaiseChanged();

        await WaitUntilAsync(() => h.Gateway.GuildPublishes.Count == 1, "republish to guild");
        Assert.Equal(1, h.Gateway.LoginCalls); // no reconnect happened

        await h.StopAsync();
    }

    [Fact]
    public async Task PublishFailure_DoesNotKillTheConnection()
    {
        var h = new Harness();
        h.Config.Config.CommandScope = CommandScope.Global;
        await h.Secrets.SetAsync(TokenName, "token-A");
        h.Gateway.FailNextPublish = true;

        await h.StartAsync();

        // Publish throwing must not tear the gateway down or crash the loop.
        await WaitUntilAsync(() => h.Service.State == BotState.Connected, "connected despite publish failure");
        await Task.Delay(50);

        Assert.Equal(BotState.Connected, h.Service.State);
        await h.StopAsync();
    }
}
