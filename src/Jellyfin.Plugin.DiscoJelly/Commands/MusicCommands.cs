using Discord.WebSocket;
using Jellyfin.Plugin.DiscoJelly.Configuration;
using Jellyfin.Plugin.DiscoJelly.Music;

namespace Jellyfin.Plugin.DiscoJelly.Commands;

/// <summary>
/// Music commands (M4.5/#43): the live set from the issue, expressed as
/// Discord slash commands with the <c>discojelly-</c> prefix —
/// play, pause, resume, queue, skip, stop, remove, move, shuffle, and the
/// registry-generated help. Skip/stop/remove/move/shuffle are gated by
/// <see cref="PluginConfiguration.MusicDjRole"/> (empty = any allowlisted
/// member; the registry's guild allowlist gates before any of this runs).
/// </summary>
public sealed class MusicCommands
{
    private readonly MusicService _music;
    private readonly IPluginConfigProvider _config;
    private readonly Sso.ILinkStore? _links;
    private readonly Func<IDiscoInteraction, ulong?> _voiceChannelOf;

    /// <summary>Initializes a new instance of the <see cref="MusicCommands"/> class.</summary>
    /// <param name="music">Playback orchestrator.</param>
    /// <param name="config">Live config (DJ role gate).</param>
    /// <param name="voiceChannelOf">Extracts the invoker's voice channel
    /// from an interaction (production: SocketGuildUser.VoiceChannel; tests
    /// inject a fixed value since <c>Raw</c> is null there).</param>
    public MusicCommands(
        MusicService music,
        IPluginConfigProvider config,
        Func<IDiscoInteraction, ulong?>? voiceChannelOf = null,
        Sso.ILinkStore? links = null)
    {
        _music = music;
        _config = config;
        _links = links;
        _voiceChannelOf = voiceChannelOf ?? ProductionVoiceChannel;
    }

    /// <summary>Registers the music command set.</summary>
    /// <param name="registry">Target registry.</param>
    public void Register(CommandRegistry registry)
    {
        ArgumentNullException.ThrowIfNull(registry);

        registry.Register(CommandDefinition.With(
            "discojelly-play",
            "Play music in your voice channel (searches the library)",
            new CommandParameter("query", "What to play (title, artist, album…)", CommandParameterType.String, Required: true),
            HandlePlayAsync));

        registry.Register(new CommandDefinition(
            "discojelly-pause", "Pause music playback", HandlePauseAsync));

        registry.Register(new CommandDefinition(
            "discojelly-resume", "Resume music playback", HandleResumeAsync));

        registry.Register(new CommandDefinition(
            "discojelly-skip", "Skip the current track", HandleSkipAsync));

        registry.Register(new CommandDefinition(
            "discojelly-stop", "Stop playback and leave the voice channel", HandleStopAsync));

        registry.Register(CommandDefinition.With(
            "discojelly-remove",
            "Remove a track from the queue by position",
            new CommandParameter("position", "Queue position (1-based)", CommandParameterType.Integer, Required: true),
            interaction => GuardDjAsync(interaction, HandleRemoveAsync)));

        registry.Register(new CommandDefinition(
            "discojelly-move",
            "Move a queued track to a new position",
            HandleMoveAsync,
            new[]
            {
                new CommandParameter("from", "Current position (1-based)", CommandParameterType.Integer, Required: true),
                new CommandParameter("to", "New position (1-based)", CommandParameterType.Integer, Required: true)
            }));

        registry.Register(new CommandDefinition(
            "discojelly-shuffle", "Shuffle the upcoming queue",
            interaction => GuardDjAsync(interaction, HandleShuffleAsync)));

        registry.Register(new CommandDefinition(
            "discojelly-queue", "Show the music queue", HandleQueueAsync));
    }

    private Task HandlePlayAsync(IDiscoInteraction interaction)
    {
        var guildId = interaction.GuildId;
        if (guildId is null)
        {
            return interaction.RespondAsync("Music only works in a server.", ephemeral: true);
        }

        var query = (interaction.Options.TryGetValue("query", out var raw) ? raw as string : null)
            ?.Trim() ?? string.Empty;
        if (query.Length == 0)
        {
            return interaction.RespondAsync("Give me something to play: `/discojelly-play query:…`", ephemeral: true);
        }

        var voiceChannel = _voiceChannelOf(interaction);
        if (voiceChannel is null or 0)
        {
            return interaction.RespondAsync(
                "Join a voice channel first, then run this again.",
                ephemeral: true);
        }

        return RespondAsync(interaction, async () =>
        {
            // Correlation id (M4.7/#45): attribute to the linked Jellyfin
            // user when possible; unlinked queues go out unattributed.
            Guid? requesterUserId = null;
            if (_links is not null && interaction.Raw?.User is { } rawUser)
            {
                var link = await _links
                    .FindByDiscordUserAsync(rawUser.Id.ToString(
                        System.Globalization.CultureInfo.InvariantCulture),
                        CancellationToken.None)
                    .ConfigureAwait(false);
                requesterUserId = link?.JellyfinUserId;
            }

            var result = await _music
                .EnqueueSearchAsync(
                    guildId.Value, voiceChannel.Value, query, CancellationToken.None, requesterUserId)
                .ConfigureAwait(false);

            if (result.Enqueued == 0)
            {
                await interaction.RespondAsync(
                    $"🔍 No audio matches for **{query}**.",
                    ephemeral: true).ConfigureAwait(false);
                return;
            }

            var head = result.Started
                ? $"▶️ Playing **{result.StartedTitle}**"
                : $"➕ Queued {result.Enqueued} track(s) — **#{result.QueuePosition}** in the queue";
            await interaction.RespondAsync(head, ephemeral: false).ConfigureAwait(false);
        });
    }

    private Task HandlePauseAsync(IDiscoInteraction interaction)
        => WithGuildAsync(interaction, guildId =>
            Task.FromResult(_music.Pause(guildId)
                ? "⏸ Paused."
                : "Nothing is playing."));

    private Task HandleResumeAsync(IDiscoInteraction interaction)
        => WithGuildAsync(interaction, guildId =>
            Task.FromResult(_music.Resume(guildId)
                ? "▶️ Resumed."
                : "Nothing is paused."));

    private Task HandleSkipAsync(IDiscoInteraction interaction)
        => WithGuildAsync(interaction, guildId =>
        {
            var hadCurrent = _music.Queue.Current(guildId) is not null;
            _music.Skip(guildId);
            return Task.FromResult(hadCurrent
                ? "⏭ Skipped."
                : "Nothing to skip — the queue is empty.");
        });

    private Task HandleStopAsync(IDiscoInteraction interaction)
        => WithGuildAsync(interaction, guildId =>
            Task.FromResult(_music.Stop(guildId)
                ? "⏹ Stopped playback and left the channel (the queue was kept)."
                : "Nothing is playing."));

    private Task HandleRemoveAsync(IDiscoInteraction interaction)
        => WithGuildAsync(interaction, guildId =>
        {
            var position = (int)(GetIntOption(interaction, "position") ?? -1);
            var track = _music.Queue.Snapshot(guildId)
                .Upcoming.ElementAtOrDefault(position - 1);
            if (track is null || !_music.Queue.Remove(guildId, position))
            {
                return Task.FromResult($"❓ No track at position {position}.");
            }

            return Task.FromResult($"🗑 Removed **{track.Title}**.");
        });

    private Task HandleMoveAsync(IDiscoInteraction interaction)
        => WithGuildAsync(interaction, guildId =>
        {
            var from = (int)(GetIntOption(interaction, "from") ?? -1);
            var to = (int)(GetIntOption(interaction, "to") ?? -1);
            if (!_music.Queue.Move(guildId, from, to))
            {
                return Task.FromResult($"❓ Could not move #{from} → #{to} (out of range).");
            }

            var track = _music.Queue.Snapshot(guildId).Upcoming.ElementAtOrDefault(to - 1);
            return Task.FromResult($"↕️ Moved **{track?.Title}** to #{to}.");
        });

    private Task HandleShuffleAsync(IDiscoInteraction interaction)
        => WithGuildAsync(interaction, guildId =>
        {
            var count = _music.Queue.Count(guildId);
            if (count < 2)
            {
                return Task.FromResult("Not enough tracks to shuffle (need 2+ in the queue).");
            }

            _music.Queue.Shuffle(guildId);
            return Task.FromResult($"🔀 Shuffled {count} queued tracks.");
        });

    private Task HandleQueueAsync(IDiscoInteraction interaction)
        => WithGuildAsync(interaction, guildId =>
        {
            var snapshot = _music.Queue.Snapshot(guildId);
            if (snapshot.Current is null && snapshot.Upcoming.Count == 0)
            {
                return Task.FromResult("The queue is empty. Try `/discojelly-play`.");
            }

            var lines = new List<string>();
            if (snapshot.Current is { } current)
            {
                lines.Add($"**Now:** {current.Title}"
                    + (current.Artist is null ? string.Empty : $" — {current.Artist}")
                    + $" (requested by {current.RequestedBy})");
            }

            const int preview = 10;
            for (var i = 0; i < Math.Min(preview, snapshot.Upcoming.Count); i++)
            {
                var t = snapshot.Upcoming[i];
                lines.Add($"`#{i + 1}` {t.Title} — {t.RequestedBy}");
            }

            var remaining = snapshot.Upcoming.Count - preview;
            if (remaining > 0)
            {
                lines.Add($"…and {remaining} more.");
            }

            return Task.FromResult(string.Join('\n', lines));
        });

    // ------------------------------------------------------- plumbing

    /// <summary>Registry-generated help (issue: <c>!?</c>): lists every
    /// registered command's name + description.</summary>
    public static Task HelpAsync(CommandRegistry registry, IDiscoInteraction interaction)
    {
        var lines = registry.Definitions.Select(c => $"`/{c.Name}` — {c.Description}");
        return interaction.RespondAsync(
            "**DiscoJelly commands**\n" + string.Join('\n', lines),
            ephemeral: true);
    }

    private async Task GuardDjAsync(IDiscoInteraction interaction, Func<IDiscoInteraction, Task> inner)
    {
        var djRole = _config.Current.MusicDjRole;
        if (!string.IsNullOrWhiteSpace(djRole))
        {
            var user = interaction.Raw?.User as SocketGuildUser;
            var hasRole = user?.Roles.Any(r =>
                string.Equals(r.Name, djRole, StringComparison.OrdinalIgnoreCase)) == true;
            var isManager = user?.GuildPermissions.ManageGuild == true;
            if (user is not null && !hasRole && !isManager)
            {
                await interaction.RespondAsync(
                    $"This command needs the **{djRole}** role.",
                    ephemeral: true).ConfigureAwait(false);
                return;
            }
        }

        await inner(interaction).ConfigureAwait(false);
    }

    private static Task WithGuildAsync(
        IDiscoInteraction interaction,
        Func<ulong, Task<string>> handle)
    {
        if (interaction.GuildId is not { } guildId)
        {
            return interaction.RespondAsync("This command only works in a server.", ephemeral: true);
        }

        return Run(guildId);

        async Task Run(ulong g)
        {
            var text = await handle(g).ConfigureAwait(false);
            await interaction.RespondAsync(text, ephemeral: false).ConfigureAwait(false);
        }
    }

    private static async Task RespondAsync(IDiscoInteraction interaction, Func<Task> body)
    {
        try
        {
            await body().ConfigureAwait(false);
        }
        catch (Exception)
        {
            await interaction.RespondAsync(
                "⚠️ The command failed to run.",
                ephemeral: true).ConfigureAwait(false);
        }
    }

    private static ulong? ProductionVoiceChannel(IDiscoInteraction interaction)
        => (interaction.Raw?.User as SocketGuildUser)?.VoiceChannel?.Id;

    private static long? GetIntOption(IDiscoInteraction interaction, string name)
        => interaction.Options.TryGetValue(name, out var value) ? value switch
        {
            long l => l,
            int i => i,
            double d => (long)d,
            string s when long.TryParse(s, out var parsed) => parsed,
            _ => null
        } : null;
}
