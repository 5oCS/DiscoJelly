namespace Jellyfin.Plugin.DiscoJelly.Security;

/// <summary>
/// Scrubs known secret values out of log messages before they reach the
/// logger. Discord.Net's own log pipeline can echo connection details, so
/// every gateway log line passes through here (M1.3 exit criterion: no token
/// value in any log line).
/// </summary>
public static class LogScrubber
{
    /// <summary>
    /// Replaces every occurrence of each known secret with <c>[REDACTED]</c>.
    /// </summary>
    /// <param name="message">Raw log message.</param>
    /// <param name="secrets">Secret values currently in play (e.g. the bot token).</param>
    /// <returns>Scrubbed message; the original when nothing matches.</returns>
    public static string Scrub(string message, IEnumerable<string?>? secrets)
    {
        if (string.IsNullOrEmpty(message) || secrets is null)
        {
            return message;
        }

        foreach (var secret in secrets)
        {
            if (!string.IsNullOrEmpty(secret))
            {
                message = message.Replace(secret, "[REDACTED]", StringComparison.Ordinal);
            }
        }

        return message;
    }
}
