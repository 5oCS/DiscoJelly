using Discord;
using Jellyfin.Plugin.DiscoJelly.Bot;
using Jellyfin.Plugin.DiscoJelly.Music;
using Jellyfin.Plugin.DiscoJelly.Sso;

namespace Jellyfin.Plugin.DiscoJelly.Commands;

/// <summary>
/// Music utility commands (M4.6/#44): summon, disconnect, random, volume,
/// playlist (save|load|list), playliked, bot-status, nowplaying/status, and
/// the registry-generated <b>embed</b> help. Every handler funnels through
/// one responder (text) or one embed responder — no command forgets to
/// answer. Playlist storage is the JSON adapter with a documented SQLite
/// swap point for M5 (#44).
/// </summary>
public sealed class MusicUtilityCommands
{
    private readonly MusicService _music;
    private readonly PlaylistStore _playlists;
    private readonly ILinkStore _links;
    private readonly IDiscordGateway _gateway;
    private readonly IFfmpegLocator _ffmpeg;
    private readonly CommandRegistry _registry;
    private readonly Func<IDiscoInteraction, ulong?> _voiceChannelOf;

    /// <summary>Initializes a new instance of the <see cref="MusicUtilityCommands"/> class.</summary>
    /// <param name="music">Playback orchestrator.</param>
    /// <param name="playlists">Playlist store.</param>
    /// <param name="links">Discord→Jellyfin link store (playliked).</param>
    /// <param name="gateway">Gateway (latency for bot-status).</param>
    /// <param name="ffmpeg">Locator (ffmpeg status).</param>
    /// <param name="registry">Command registry (generated help).</param>
    /// <param name="voiceChannelOf">Invoker voice channel extractor.</param>
    public MusicUtilityCommands(
        MusicService music,
        PlaylistStore playlists,
        ILinkStore links,
        IDiscordGateway gateway,
        IFfmpegLocator ffmpeg,
        CommandRegistry registry,
        Func<IDiscoInteraction, ulong?>? voiceChannelOf = null)
    {
        _music = music;
        _playlists = playlists;
        _links = links;
        _gateway = gateway;
        _ffmpeg = ffmpeg;
        _registry = registry;
        _voiceChannelOf = voiceChannelOf ?? ProductionVoiceChannel;
    }

    /// <summary>Registers the utility command set.</summary>
    /// <param name="registry">Target registry.</param>
    public void Register(CommandRegistry registry)
    {
        ArgumentNullException.ThrowIfNull(registry);

        registry.Register(new CommandDefinition(
            "discojelly-summon",
            "Join (or move to) your voice channel",
            interaction => RespondAsync(interaction, HandleSummonAsync)));

        registry.Register(CommandDefinition.With(
            "discojelly-disconnect",
            "Leave the voice channel",
            new CommandParameter("clear", "Also clear the queue", CommandParameterType.Boolean),
            interaction => RespondAsync(interaction, HandleDisconnectAsync)));

        registry.Register(new CommandDefinition(
            "discojelly-random",
            "Queue a random track from the library",
            interaction => RespondAsync(interaction, HandleRandomAsync)));

        registry.Register(CommandDefinition.With(
            "discojelly-volume",
            "Set playback volume (applies immediately)",
            new CommandParameter("percent", "0-100", CommandParameterType.Integer, Required: true),
            interaction => RespondAsync(interaction, HandleVolumeAsync)));

        registry.Register(CommandDefinition.With(
            "discojelly-playlist",
            "Save, load, or list named playlists (action: save|load|list)",
            new CommandParameter("action", "save | load | list", CommandParameterType.String, Required: true),
            HandlePlaylistAsync));

        registry.Register(new CommandDefinition(
            "discojelly-playliked",
            "Play your Jellyfin favorites",
            interaction => RespondAsync(interaction, HandlePlayLikedAsync)));

        registry.Register(new CommandDefinition(
            "discojelly-bot-status",
            "Music bot health: latency, voice, queue, ffmpeg",
            HandleBotStatusAsync));

        registry.Register(new CommandDefinition(
            "discojelly-nowplaying",
            "What is playing right now (with voice info)",
            interaction => RespondAsync(interaction, HandleNowPlayingAsync)));

        registry.Register(new CommandDefinition(
            "discojelly-status",
            "Alias of nowplaying with voice channel info",
            interaction => RespondAsync(interaction, HandleNowPlayingAsync)));

        registry.Register(new CommandDefinition(
            "discojelly-help",
            "Show every command (generated from the registry)",
            HandleHelpAsync));
    }

    // ------------------------------------------------------- text handlers

    private async Task<(string Text, bool Ephemeral)> HandleSummonAsync(IDiscoInteraction i)
    {
        if (i.GuildId is not { } guildId)
        {
            return ("Music only works in a server.", true);
        }

        var channel = _voiceChannelOf(i);
        if (channel is null or 0)
        {
            return ("Join a voice channel first.", true);
        }

        var ok = await _music
            .SummonAsync(guildId, channel.Value, CancellationToken.None)
            .ConfigureAwait(false);
        return ok
            ? ("🔊 Summoned to your channel.", false)
            : ("Could not join that channel.", true);
    }

    private async Task<(string Text, bool Ephemeral)> HandleDisconnectAsync(IDiscoInteraction i)
    {
        if (i.GuildId is not { } guildId)
        {
            return ("This command only works in a server.", true);
        }

        var clear = i.Options.TryGetValue("clear", out var v) && v is true;
        var had = await _music
            .DisconnectAsync(guildId, clear, CancellationToken.None)
            .ConfigureAwait(false);
        return had
            ? ("⏏️ Left the voice channel." + (clear ? " Queue cleared." : string.Empty), false)
            : ("Not connected.", true);
    }

    private async Task<(string Text, bool Ephemeral)> HandleRandomAsync(IDiscoInteraction i)
    {
        if (i.GuildId is not { } guildId)
        {
            return ("This command only works in a server.", true);
        }

        var channel = _voiceChannelOf(i);
        if (channel is null or 0)
        {
            return ("Join a voice channel first.", true);
        }

        var result = await _music
            .EnqueueRandomAsync(guildId, channel.Value, CancellationToken.None)
            .ConfigureAwait(false);
        return result.Enqueued == 0
            ? ("🎲 The library has no audio to pick from.", true)
            : ($"🎲 Queued {result.Enqueued} random track(s).", false);
    }

    private Task<(string Text, bool Ephemeral)> HandleVolumeAsync(IDiscoInteraction i)
    {
        if (i.GuildId is not { } guildId)
        {
            return Task.FromResult(("This command only works in a server.", true));
        }

        var raw = i.Options.TryGetValue("percent", out var v) ? v : null;
        var percent = raw switch
        {
            long l => (int)l,
            int ii => ii,
            double d => (int)d,
            string s when int.TryParse(s, out var p) => p,
            _ => -1
        };
        if (percent is < 0 or > 100)
        {
            return Task.FromResult(("Volume must be 0-100.", true));
        }

        var restarted = _music.SetVolume(guildId, percent);
        return Task.FromResult((
            $"🔊 Volume set to {percent}%"
            + (restarted ? " — restarting the current track to apply it." : "."),
            false));
    }

    private async Task<(string Text, bool Ephemeral)> HandlePlayLikedAsync(IDiscoInteraction i)
    {
        if (i.GuildId is not { } guildId)
        {
            return ("This command only works in a server.", true);
        }

        var discordId = i.Raw?.User?.Id.ToString(System.Globalization.CultureInfo.InvariantCulture);
        var link = discordId is null
            ? null
            : await _links
                .FindByDiscordUserAsync(discordId, CancellationToken.None)
                .ConfigureAwait(false);
        if (link is null)
        {
            // Covers both "identity unavailable" and "never linked" — the
            // remediation is identical.
            return ("Link your Jellyfin account first (admin: `/discojelly-linkcode`, you: `/discojelly-linkclaim`), then try again.", true);
        }

        var channel = _voiceChannelOf(i);
        if (channel is null or 0)
        {
            return ("Join a voice channel first.", true);
        }

        var result = await _music
            .EnqueueLikedAsync(guildId, channel.Value, link.JellyfinUserId, CancellationToken.None)
            .ConfigureAwait(false);
        return result.Enqueued == 0
            ? ("💜 No liked audio found for your account.", true)
            : ($"💜 Queued {result.Enqueued} liked track(s)"
               + (result.Started ? ", playing now." : "."), false);
    }

    private async Task<(string Text, bool Ephemeral)> HandleNowPlayingAsync(IDiscoInteraction i)
    {
        if (i.GuildId is not { } guildId)
        {
            return ("This command only works in a server.", true);
        }

        var info = _music.NowPlaying(guildId);
        var snapshot = _music.Snapshot(guildId);
        if (info is null)
        {
            return snapshot.VoiceConnected
                ? ("Nothing is playing. Try `/discojelly-play`.", false)
                : ("Not in a voice channel. `/discojelly-summon` me first.", false);
        }

        var elapsed = info.Elapsed is { } e
            ? $"{(int)e.TotalMinutes}:{e.Seconds:D2}"
            : "?:??";
        var total = info.Track.Duration is { } d
            ? $"{(int)d.TotalMinutes}:{d.Seconds:D2}"
            : "??:??";
        var text =
            (info.Paused ? "⏸ **Paused:** " : "🎵 **Now playing:** ")
            + $"**{info.Track.Title}**"
            + (info.Track.Artist is null ? string.Empty : $" — {info.Track.Artist}")
            + $"\nRequested by {info.Track.RequestedBy}"
            + $"\n`{elapsed} / {total}` · volume {info.VolumePercent}%"
            + (snapshot.VoiceConnected
                ? $"\n🔊 {snapshot.Listeners} in voice · queue: {snapshot.QueueDepth}"
                : string.Empty);
        return (text, false);
    }

    // ------------------------------------------------------ embed handlers

    private Task HandlePlaylistAsync(IDiscoInteraction i)
    {
        if (i.GuildId is not { } guildId)
        {
            return i.RespondAsync("This command only works in a server.", ephemeral: true);
        }

        return HandlePlaylistCoreAsync(i, guildId);
    }

    private async Task HandlePlaylistCoreAsync(IDiscoInteraction i, ulong guildId)
    {
        var action = (i.Options.TryGetValue("action", out var a) ? a as string : null)
            ?.Trim().ToLowerInvariant();
        var name = i.Options.TryGetValue("name", out var n) ? n as string : null;
        name = string.IsNullOrWhiteSpace(name) ? null : name.Trim();

        switch (action)
        {
            case "save":
            {
                var snapshot = _music.Queue.Snapshot(guildId);
                var tracks = snapshot.Upcoming.ToList();
                if (snapshot.Current is { } current)
                {
                    tracks.Insert(0, current);
                }

                if (name is null)
                {
                    await i.RespondAsync(
                        "Give the playlist a name: `action:save name:…`",
                        ephemeral: true).ConfigureAwait(false);
                    return;
                }

                await _playlists
                    .SaveAsync(guildId, name, tracks, CancellationToken.None)
                    .ConfigureAwait(false);
                await i.RespondAsync(
                    $"💾 Saved **{name}** with {tracks.Count} track(s).",
                    ephemeral: true).ConfigureAwait(false);
                return;
            }

            case "load":
            {
                if (name is null)
                {
                    await i.RespondAsync(
                        "Which playlist? `action:load name:…`",
                        ephemeral: true).ConfigureAwait(false);
                    return;
                }

                var tracks = await _playlists
                    .LoadAsync(guildId, name, CancellationToken.None)
                    .ConfigureAwait(false);
                if (tracks is null)
                {
                    await i.RespondAsync(
                        $"No playlist named **{name}** here.",
                        ephemeral: true).ConfigureAwait(false);
                    return;
                }

                var channel = _voiceChannelOf(i) ?? 0;
                var result = await _music
                    .EnqueueAsync(guildId, channel, tracks, CancellationToken.None)
                    .ConfigureAwait(false);
                await i.RespondAsync(
                    $"📼 Loaded **{name}** — {result.Enqueued} track(s) queued"
                    + (result.Started ? ", playing now." : "."),
                    ephemeral: false).ConfigureAwait(false);
                return;
            }

            case "list":
            {
                var names = await _playlists
                    .ListAsync(guildId, CancellationToken.None)
                    .ConfigureAwait(false);
                await i.RespondAsync(
                    names.Count == 0
                        ? "No saved playlists yet (`action:save name:…`)."
                        : "**Playlists**\n"
                          + string.Join('\n', names.Select(x => $"• {x}")),
                    ephemeral: true).ConfigureAwait(false);
                return;
            }

            default:
                await i.RespondAsync(
                    "Usage: `action:save|load|list`, `name:…`",
                    ephemeral: true).ConfigureAwait(false);
                return;
        }
    }

    private Task HandleBotStatusAsync(IDiscoInteraction i)
    {
        if (i.GuildId is not { } guildId)
        {
            return i.RespondAsync("This command only works in a server.", ephemeral: true);
        }

        var snapshot = _music.Snapshot(guildId);
        string ffmpegLine;
        try
        {
            ffmpegLine = $"`{_ffmpeg.ResolveFfmpeg()}`";
        }
        catch (FfmpegMissingException)
        {
            ffmpegLine = "❌ not found";
        }

        var embed = new EmbedBuilder()
            .WithTitle("DiscoJelly — music status")
            .WithColor(snapshot.Playing ? Color.Green : Color.DarkGrey)
            .AddField("Gateway latency", $"{_gateway.LatencyMs} ms", true)
            .AddField(
                "Voice",
                snapshot.VoiceConnected ? $"connected ({snapshot.Listeners} listening)" : "not connected",
                true)
            .AddField(
                "Playing",
                snapshot.Playing
                    ? (snapshot.Paused ? "paused" : snapshot.CurrentTitle ?? "yes")
                    : "idle",
                true)
            .AddField("Queue", snapshot.QueueDepth.ToString(
                System.Globalization.CultureInfo.InvariantCulture), true)
            .AddField("Volume", snapshot.VolumePercent.ToString(
                System.Globalization.CultureInfo.InvariantCulture) + "%", true)
            .AddField("ffmpeg", ffmpegLine, true)
            .Build();

        return i.RespondAsync("Music status.", embed, ephemeral: false);
    }

    private Task HandleHelpAsync(IDiscoInteraction i)
    {
        var builder = new EmbedBuilder()
            .WithTitle("DiscoJelly commands")
            .WithColor(new Color(0x5865F2)) // official blurple
            .WithDescription("Generated from the live command registry — always current.");

        // Discord caps an embed at 25 fields and 1024 chars per field; the
        // registry comfortably fits, but chunk defensively anyway.
        foreach (var definition in _registry.Definitions)
        {
            if (builder.Fields.Count >= 25)
            {
                break;
            }

            builder.AddField(
                "/" + definition.Name,
                definition.Description.Length > 250
                    ? definition.Description[..250]
                    : definition.Description);
        }

        return i.RespondAsync(
            $"{_registry.Count} commands available.",
            builder.Build(),
            ephemeral: true);
    }

    // ----------------------------------------------------------- plumbing

    private static async Task RespondAsync(
        IDiscoInteraction interaction,
        Func<IDiscoInteraction, Task<(string Text, bool Ephemeral)>> handle)
    {
        var (text, ephemeral) = await handle(interaction).ConfigureAwait(false);
        await interaction.RespondAsync(text, ephemeral).ConfigureAwait(false);
    }

    private static ulong? ProductionVoiceChannel(IDiscoInteraction interaction)
        => (interaction.Raw?.User as Discord.WebSocket.SocketGuildUser)?.VoiceChannel?.Id;
}
