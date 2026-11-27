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

    public DiscoInteraction(SocketInteraction interaction)
    {
        _interaction = interaction;
    }

    /// <inheritdoc />
    public string CommandName =>
        (_interaction.Data as IApplicationCommandInteractionData)?.Name ?? string.Empty;

    /// <inheritdoc />
    public ulong? GuildId => _interaction.GuildId;

    /// <inheritdoc />
    public SocketInteraction Raw => _interaction;

    /// <inheritdoc />
    public Task RespondAsync(string content, bool ephemeral) =>
        _interaction.RespondAsync(content, ephemeral: ephemeral);
}
