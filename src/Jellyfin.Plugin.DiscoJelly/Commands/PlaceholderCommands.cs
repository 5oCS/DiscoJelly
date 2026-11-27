namespace Jellyfin.Plugin.DiscoJelly.Commands;

/// <summary>
/// M1 placeholder commands (issue #20): one ping plus one informational
/// stub per feature area, each answering with the milestone that delivers
/// the real implementation. Replaced feature-by-feature in M2–M7.
/// </summary>
public sealed class PlaceholderCommands
{
    /// <summary>
    /// Registers the ping and all feature placeholders.
    /// </summary>
    /// <param name="registry">Target registry.</param>
    public void RegisterAll(CommandRegistry registry)
    {
        ArgumentNullException.ThrowIfNull(registry);

        registry.Register(new CommandDefinition(
            "discojelly-ping",
            "Check that DiscoJelly is alive",
            interaction => interaction.RespondAsync("🏓 Pong! DiscoJelly is online.", ephemeral: true)));

        registry.Register(new CommandDefinition(
            "discojelly-music",
            "Play Jellyfin music in Discord voice",
            Placeholder("Music playback", "M4")));

        registry.Register(new CommandDefinition(
            "discojelly-presence",
            "Show what you are watching on Discord",
            Placeholder("Rich Presence", "M3")));

        registry.Register(new CommandDefinition(
            "discojelly-sso",
            "Sign in to Jellyfin with Discord",
            Placeholder("Discord SSO", "M2")));

        registry.Register(new CommandDefinition(
            "discojelly-gamification",
            "Leaderboards and achievements",
            Placeholder("Gamification", "M5")));

        registry.Register(new CommandDefinition(
            "discojelly-accounts",
            "Link your Jellyfin and Discord accounts",
            Placeholder("Accounts & onboarding", "M6")));
    }

    private static Func<IDiscoInteraction, Task> Placeholder(string feature, string milestone) =>
        interaction => interaction.RespondAsync(
            $"⚙️ {feature} lands in {milestone}.",
            ephemeral: true);
}
