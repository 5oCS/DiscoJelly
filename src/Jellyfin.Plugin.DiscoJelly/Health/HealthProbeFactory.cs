using System.IO;
using Jellyfin.Plugin.DiscoJelly.Bot;
using Jellyfin.Plugin.DiscoJelly.Configuration;
using Jellyfin.Plugin.DiscoJelly.Data;
using Jellyfin.Plugin.DiscoJelly.Music;
using Jellyfin.Plugin.DiscoJelly.Music.Voice;
using Jellyfin.Plugin.DiscoJelly.Presence;
using Jellyfin.Plugin.DiscoJelly.Security;
using Jellyfin.Plugin.DiscoJelly.Sso;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.DiscoJelly.Health;

/// <summary>
/// Builds the default probe set for <see cref="HealthMonitoringService"/>
/// (M6.4, issue #57): gateway, voice, queue, playback recency, presence
/// sample, database, ffmpeg, secret store. Probes only read — none of
/// them can mutate subsystem state.
/// </summary>
public static class HealthProbeFactory
{
    /// <summary>Creates the production probe list.</summary>
    /// <param name="gateway">Discord gateway.</param>
    /// <param name="voice">Voice connection manager.</param>
    /// <param name="music">Music service (queue access).</param>
    /// <param name="database">Plugin database.</param>
    /// <param name="ffmpeg">ffmpeg locator.</param>
    /// <param name="secrets">Secret store.</param>
    /// <param name="presence">Presence link store.</param>
    /// <returns>Probe specs in panel order.</returns>
    public static IReadOnlyList<HealthProbeSpec> Create(
        IDiscordGateway gateway,
        VoiceConnectionManager voice,
        MusicService music,
        DiscoJellyDatabase database,
        FfmpegLocator ffmpeg,
        ISecretStore secrets,
        IPresenceLinkStore presence)
    {
        return new List<HealthProbeSpec>
        {
            new("gateway", _ =>
            {
                if (!gateway.IsConnected)
                {
                    return Task.FromResult(
                        (HealthStatus.Error, (string?) "disconnected"));
                }

                return Task.FromResult(
                    (HealthStatus.Healthy, (string?) $"connected, {gateway.LatencyMs} ms"));
            }),

            new("voice", _ =>
            {
                var guilds = voice.ConnectedGuilds;
                return Task.FromResult(
                    (HealthStatus.Healthy,
                     (string?) $"{voice.ConnectionCount} connection(s) in {guilds.Count} guild(s)"));
            }),

            new("queue", _ => Task.FromResult(
                (HealthStatus.Healthy, (string?) $"{music.Queue.TotalCount} track(s) queued"))),

            new("playback", async ct =>
            {
                var last = await LatestPlaybackAsync(database, ct).ConfigureAwait(false);
                if (last is null)
                {
                    return (HealthStatus.Disabled, (string?) "no playback recorded");
                }

                var age = DateTimeOffset.UtcNow - last.Value;
                return age < TimeSpan.FromHours(2)
                    ? (HealthStatus.Healthy, (string?) $"last event {age.TotalMinutes:0} min ago")
                    : (HealthStatus.Healthy, (string?) $"last event {age.TotalHours:0} h ago");
            }),

            new("presence", async ct =>
            {
                var links = await presence.ListAsync(ct).ConfigureAwait(false);
                return (HealthStatus.Healthy, (string?) $"{links.Count} linked user(s) sampled");
            }),

            new("database", async ct =>
            {
                var version = await LatestSchemaVersionAsync(database, ct)
                    .ConfigureAwait(false);
                long size = 0;
                try
                {
                    size = new FileInfo(database.DatabasePath).Length;
                }
                catch (IOException)
                {
                    // File may not exist yet before first write; report 0.
                }

                return (HealthStatus.Healthy,
                    (string?) $"schema v{version}, {size / 1024} KiB");
            }),

            new("ffmpeg", _ =>
            {
                try
                {
                    var path = ffmpeg.ResolveFfmpeg();
                    var ffprobe = ffmpeg.ResolveFfprobe() is null
                        ? ", ffprobe missing"
                        : string.Empty;
                    return Task.FromResult(
                        (HealthStatus.Healthy, (string?)(path + ffprobe)));
                }
                catch (FfmpegMissingException)
                {
                    return Task.FromResult(
                        (HealthStatus.Error, (string?) "ffmpeg not found"));
                }
            }),

            new("secrets", async ct =>
            {
                var readable = await secrets.ExistsAsync(
                    Bot.DiscordBotService.BotTokenSecretName, ct).ConfigureAwait(false);
                return readable
                    ? (HealthStatus.Healthy, (string?) "bot token readable")
                    : (HealthStatus.Degraded, (string?) "bot token not configured");
            })
        };
    }

    private static async Task<DateTimeOffset?> LatestPlaybackAsync(
        DiscoJellyDatabase database, CancellationToken ct)
    {
        await using var connection = database.Open();
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT MAX(last_played) FROM playback_stats;";
        var result = await command.ExecuteScalarAsync(ct).ConfigureAwait(false);
        return result is long unix && unix > 0
            ? DateTimeOffset.FromUnixTimeSeconds(unix)
            : null;
    }

    private static async Task<long> LatestSchemaVersionAsync(
        DiscoJellyDatabase database, CancellationToken ct)
    {
        await using var connection = database.Open();
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT COALESCE(MAX(version), 0) FROM schema_version;";
        var result = await command.ExecuteScalarAsync(ct).ConfigureAwait(false);
        return result is long version ? version : Convert.ToInt64(result);
    }
}
