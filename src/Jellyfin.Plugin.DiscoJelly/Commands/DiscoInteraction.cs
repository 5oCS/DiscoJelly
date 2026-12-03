using Discord;
using Discord.WebSocket;

namespace Jellyfin.Plugin.DiscoJelly.Commands;

/// <summary>
/// <see cref="IDiscoInteraction"/> over Discord.NET's
/// <c>SocketInteraction</c>. Created by <see cref="Bot.DiscordGateway"/> for
/// every incoming interaction.
/// </summary>
internal sealed class DiscoInteraction : IDiscoInteraction
{
    private readonly SocketInteraction _interaction;

    // Set once the registry has claimed this interaction with a defer;
    // handler output then travels as a followup instead of the initial
    // response (Discord rejects a second RespondAsync).
    private bool _deferred;
    private bool _deferredFollowupSent;

    public DiscoInteraction(SocketInteraction interaction)
    {
        _interaction = interaction;
    }

    /// <inheritdoc />
    public string CommandName =>
        _interaction switch
        {
            // Button/select clicks route by custom id (M5.6/#52) — the
            // registry dispatches them like commands.
            Discord.WebSocket.SocketMessageComponent component => component.Data.CustomId,
            _ => (_interaction.Data as IApplicationCommandInteractionData)?.Name
                ?? string.Empty,
        };

    /// <inheritdoc />
    public ulong? GuildId => _interaction.GuildId;

    /// <inheritdoc />
    public SocketInteraction Raw => _interaction;

    /// <inheritdoc />
    public bool HasResponded => _interaction.HasResponded;

    /// <inheritdoc />
    public bool ResponseSent =>
        !_deferred
            ? _interaction.HasResponded
            : _deferredFollowupSent;

    /// <inheritdoc />
    public IReadOnlyDictionary<string, object?> Options
    {
        get
        {
            if ((_interaction.Data as IApplicationCommandInteractionData)?.Options is not { Count: > 0 } options)
            {
                return System.Collections.Immutable.ImmutableDictionary<string, object?>.Empty;
            }

            var result = new Dictionary<string, object?>(options.Count, StringComparer.Ordinal);
            foreach (var option in options)
            {
                result[option.Name] = option.Value;
            }

            return result;
        }
    }

    /// <inheritdoc />
    public async Task DeferAsync(bool ephemeral)
    {
        if (_interaction.HasResponded)
        {
            return;
        }

        await _interaction.DeferAsync(ephemeral).ConfigureAwait(false);
        _deferred = true;
    }

    /// <inheritdoc />
    public Task RespondAsync(string content, bool ephemeral) =>
        RespondCoreAsync(content, null, null, ephemeral);

    /// <inheritdoc />
    public Task RespondAsync(string content, Discord.Embed embed, bool ephemeral) =>
        RespondCoreAsync(content, embed, null, ephemeral);

    /// <inheritdoc />
    public Task RespondAsync(
        string content,
        Discord.Embed embed,
        IReadOnlyList<Discord.ActionRowBuilder>? rows,
        bool ephemeral)
    {
        Discord.MessageComponent? components = null;
        if (rows is { Count: > 0 })
        {
            var builder = new Discord.ComponentBuilder();
            foreach (var row in rows)
            {
                builder.AddRow(row);
            }

            components = builder.Build();
        }

        return RespondCoreAsync(content, embed, components, ephemeral);
    }

    /// <summary>
    /// Routes handler output to the right Discord call for the current
    /// state: direct response when nothing was sent yet, followup (with the
    /// handler's own ephemeral flag) when the registry already deferred, and
    /// followup for a late second reply. After a defer the placeholder
    /// "thinking..." response is deleted so no public spinner lingers and an
    /// ephemeral followup can never sit next to a public placeholder.
    /// </summary>
    private async Task RespondCoreAsync(
        string? content,
        Discord.Embed? embed,
        Discord.MessageComponent? components,
        bool ephemeral)
    {
        if (!_interaction.HasResponded)
        {
            await _interaction.RespondAsync(
                content,
                embed: embed,
                components: components,
                ephemeral: ephemeral).ConfigureAwait(false);
            return;
        }

        await _interaction.FollowupAsync(
            text: content,
            embed: embed,
            ephemeral: ephemeral,
            components: components).ConfigureAwait(false);

        if (_deferred && !_deferredFollowupSent)
        {
            _deferredFollowupSent = true;
            try
            {
                await _interaction.DeleteOriginalResponseAsync().ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                // Best-effort cleanup: the followup already delivered the
                // output; a lingering placeholder is cosmetic only.
            }
        }
    }
}
