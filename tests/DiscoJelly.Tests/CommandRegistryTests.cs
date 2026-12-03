using Jellyfin.Plugin.DiscoJelly.Commands;
using Jellyfin.Plugin.DiscoJelly.Configuration;

namespace DiscoJelly.Tests;

/// <summary>
/// Issue #20: routing, allowlist gating, collision handling, handler fault
/// isolation, and placeholder responses.
/// </summary>
public sealed class CommandRegistryTests
{
    private static (CommandRegistry Registry, FakeConfigProvider Config, CapturingLogger<CommandRegistry> Log)
        Make(Action<FakeConfigProvider>? configure = null, int deferThresholdMs = CommandRegistry.DefaultDeferThresholdMs)
    {
        var config = new FakeConfigProvider();
        configure?.Invoke(config);
        var log = new CapturingLogger<CommandRegistry>();
        return (new CommandRegistry(log, config, deferThresholdMs), config, log);
    }

    [Fact]
    public async Task Dispatch_RoutesToRegisteredHandler()
    {
        var (registry, _, _) = Make(c => c.Config.CommandScope = CommandScope.Global);
        var handled = false;
        registry.Register(new CommandDefinition(
            "discojelly-test",
            "test",
            _ =>
            {
                handled = true;
                return Task.CompletedTask;
            }));

        var interaction = new FakeInteraction { CommandName = "discojelly-test" };
        await registry.DispatchAsync(interaction);

        Assert.True(handled);
        Assert.Equal(1, registry.Count);
    }

    [Fact]
    public async Task Dispatch_UnknownCommand_AcknowledgedEphemerally_NotSilent()
    {
        var (registry, _, log) = Make(c => c.Config.CommandScope = CommandScope.Global);

        var interaction = new FakeInteraction { CommandName = "nope" };
        await registry.DispatchAsync(interaction);

        Assert.True(log.Contains("Unknown command"));
        var response = Assert.Single(interaction.Responses);
        Assert.Contains("isn't registered", response.Content, StringComparison.Ordinal);
        Assert.True(response.Ephemeral);
    }

    [Fact]
    public async Task SlowHandler_IsDeferredWithinWindow_ThenAnswered()
    {
        // 50 ms threshold vs 200 ms handler: the defer must land while the
        // handler is still running (issue #105 — "failed to respond").
        var (registry, _, _) = Make(
            c => c.Config.CommandScope = CommandScope.Global,
            deferThresholdMs: 50);
        registry.Register(new CommandDefinition(
            "discojelly-slow",
            "test",
            async i =>
            {
                await Task.Delay(200);
                await i.RespondAsync("slow result", ephemeral: true);
            }));

        var interaction = new FakeInteraction { CommandName = "discojelly-slow" };
        await registry.DispatchAsync(interaction);

        Assert.Equal(1, interaction.DeferCalls);
        var response = Assert.Single(interaction.Responses);
        Assert.Equal("slow result", response.Content);
        Assert.True(response.Ephemeral);
    }

    [Fact]
    public async Task HandlerWithoutOutput_GetsExplicitNotice()
    {
        var (registry, _, _) = Make(c => c.Config.CommandScope = CommandScope.Global);
        registry.Register(new CommandDefinition(
            "discojelly-mute",
            "test",
            _ => Task.CompletedTask)); // returns without ever responding

        var interaction = new FakeInteraction { CommandName = "discojelly-mute" };
        await registry.DispatchAsync(interaction);

        var response = Assert.Single(interaction.Responses);
        Assert.Contains("without a response", response.Content, StringComparison.Ordinal);
    }

    [Fact]
    public async Task SlowHandlerWithoutOutput_IsAnsweredAfterDefer_NotLeftHanging()
    {
        var (registry, _, _) = Make(
            c => c.Config.CommandScope = CommandScope.Global,
            deferThresholdMs: 50);
        registry.Register(new CommandDefinition(
            "discojelly-slow-mute",
            "test",
            _ => Task.Delay(200))); // slow, then silent

        var interaction = new FakeInteraction { CommandName = "discojelly-slow-mute" };
        await registry.DispatchAsync(interaction);

        Assert.Equal(1, interaction.DeferCalls);
        var response = Assert.Single(interaction.Responses);
        Assert.Contains("without a response", response.Content, StringComparison.Ordinal);
    }

    [Fact]
    public async Task GuildOnly_AllowlistedGuild_InvokesHandler()
    {
        var (registry, _, _) = Make(c =>
        {
            c.Config.CommandScope = CommandScope.GuildOnly;
            c.Config.GuildAllowlist = new List<ulong> { 42 };
        });
        var handled = false;
        registry.Register(new CommandDefinition(
            "discojelly-test",
            "test",
            _ =>
            {
                handled = true;
                return Task.CompletedTask;
            }));

        await registry.DispatchAsync(new FakeInteraction
        {
            CommandName = "discojelly-test",
            GuildId = 42
        });

        Assert.True(handled);
    }

    [Fact]
    public async Task GuildOnly_UnlistedGuild_GetsEphemeralRefusal_HandlerNotInvoked()
    {
        var (registry, _, _) = Make(c =>
        {
            c.Config.CommandScope = CommandScope.GuildOnly;
            c.Config.GuildAllowlist = new List<ulong> { 42 };
        });
        var handled = false;
        registry.Register(new CommandDefinition(
            "discojelly-test",
            "test",
            _ =>
            {
                handled = true;
                return Task.CompletedTask;
            }));

        var interaction = new FakeInteraction
        {
            CommandName = "discojelly-test",
            GuildId = 99
        };
        await registry.DispatchAsync(interaction);

        Assert.False(handled);
        var response = Assert.Single(interaction.Responses);
        Assert.Contains("not allowed here", response.Content, StringComparison.Ordinal);
        Assert.True(response.Ephemeral);
    }

    [Fact]
    public async Task GuildOnly_DirectMessage_IsRefused()
    {
        var (registry, _, _) = Make(c =>
        {
            c.Config.CommandScope = CommandScope.GuildOnly;
            c.Config.GuildAllowlist = new List<ulong> { 42 };
        });
        registry.Register(new CommandDefinition(
            "discojelly-test",
            "test",
            _ => Task.CompletedTask));

        var interaction = new FakeInteraction
        {
            CommandName = "discojelly-test",
            GuildId = null
        };
        await registry.DispatchAsync(interaction);

        var response = Assert.Single(interaction.Responses);
        Assert.Contains("not allowed here", response.Content, StringComparison.Ordinal);
    }

    [Fact]
    public async Task GlobalScope_AllowsDirectMessages()
    {
        var (registry, _, _) = Make(c => c.Config.CommandScope = CommandScope.Global);
        var handled = false;
        registry.Register(new CommandDefinition(
            "discojelly-test",
            "test",
            _ =>
            {
                handled = true;
                return Task.CompletedTask;
            }));

        await registry.DispatchAsync(new FakeInteraction
        {
            CommandName = "discojelly-test",
            GuildId = null
        });

        Assert.True(handled);
    }

    [Fact]
    public void Register_Collision_WarnsAndFirstWins()
    {
        var (registry, _, log) = Make();
        registry.Register(new CommandDefinition("discojelly-dupe", "first", _ => Task.CompletedTask));
        registry.Register(new CommandDefinition("discojelly-dupe", "second", _ => Task.CompletedTask));

        Assert.Equal(1, registry.Count);
        Assert.True(log.Contains("already registered"));
    }

    [Fact]
    public async Task HandlerThrows_IsCaught_AndFailureResponseSent()
    {
        var (registry, _, log) = Make(c => c.Config.CommandScope = CommandScope.Global);
        registry.Register(new CommandDefinition(
            "discojelly-boom",
            "test",
            _ => throw new InvalidOperationException("handler exploded")));

        var interaction = new FakeInteraction { CommandName = "discojelly-boom" };
        await registry.DispatchAsync(interaction); // must not throw

        var response = Assert.Single(interaction.Responses);
        Assert.Contains("failed", response.Content, StringComparison.OrdinalIgnoreCase);
        Assert.True(log.Contains("handler exploded") || log.Contains("Command"));
    }

    [Fact]
    public async Task Placeholders_AnswerWithPongAndMilestones()
    {
        var (registry, _, _) = Make(c => c.Config.CommandScope = CommandScope.Global);
        new PlaceholderCommands().RegisterAll(registry);

        Assert.Equal(5, registry.Count); // discojelly-music placeholder replaced by real M4 commands

        var ping = new FakeInteraction { CommandName = "ping" };
        await registry.DispatchAsync(ping);
        Assert.Contains("Pong", ping.Responses[0].Content, StringComparison.Ordinal);


        var presence = new FakeInteraction { CommandName = "presence" };
        await registry.DispatchAsync(presence);
        Assert.Contains("lands in M3", presence.Responses[0].Content, StringComparison.Ordinal);

        var sso = new FakeInteraction { CommandName = "sso" };
        await registry.DispatchAsync(sso);
        Assert.Contains("lands in M2", sso.Responses[0].Content, StringComparison.Ordinal);

        var gamification = new FakeInteraction { CommandName = "gamification" };
        await registry.DispatchAsync(gamification);
        Assert.Contains("lands in M5", gamification.Responses[0].Content, StringComparison.Ordinal);

        var accounts = new FakeInteraction { CommandName = "accounts" };
        await registry.DispatchAsync(accounts);
        Assert.Contains("lands in M6", accounts.Responses[0].Content, StringComparison.Ordinal);
    }

    [Fact]
    public void Definitions_AreAlphabeticallyOrdered_ForDeterministicPublish()
    {
        var (registry, _, _) = Make();
        new PlaceholderCommands().RegisterAll(registry);

        var names = registry.Definitions.Select(d => d.Name).ToArray();

        Assert.Equal(names.OrderBy(n => n, StringComparer.Ordinal).ToArray(), names);
    }
}
