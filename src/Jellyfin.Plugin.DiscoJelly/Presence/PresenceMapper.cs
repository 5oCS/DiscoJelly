namespace Jellyfin.Plugin.DiscoJelly.Presence;

/// <summary>
/// Pure payload builder (M3.5/#35) — no Discord SDK, no I/O. Mapping
/// follows the settled prior-art shapes (Jellycord research doc, cited in
/// docs/research/headless-sessions.md):
/// Episode → details = series, state = "S02E05 · title"; Movie → details =
/// "Title (Year)"; Song → details = artist, state = album. Videos map to
/// type 3 (Watching), audio to type 2 (Listening). Timestamps are emitted
/// only while playing; paused appends "(paused)". Every string is padded to
/// at least 3 chars and truncated to 128 (Discord drops shorter strings and
/// caps longer ones).
/// </summary>
public static class PresenceMapper
{
    /// <summary>Discord activity type: Watching (video).</summary>
    public const int TypeWatching = 3;

    /// <summary>Discord activity type: Listening (audio).</summary>
    public const int TypeListening = 2;

    /// <summary>Discord status_display_type: "Details" (shows the title line).</summary>
    public const int StatusDisplayDetails = 2;

    /// <summary>Discord caps details/state at 128 characters.</summary>
    public const int MaxTextLength = 128;

    /// <summary>Discord caps large_text at 300 characters.</summary>
    public const int MaxLargeTextLength = 300;

    /// <summary>Discord caps asset URLs at 300 characters.</summary>
    public const int MaxAssetUrlLength = 300;

    /// <summary>Minimum length Discord will render for details/state.</summary>
    public const int MinTextLength = 3;

    /// <summary>
    /// Build the activity payload for a state.
    /// </summary>
    /// <param name="state">Playback snapshot.</param>
    /// <param name="poster">Resolved artwork URL, or null for no assets.</param>
    /// <param name="now">Current time (injected so snapshots are deterministic).</param>
    /// <returns>Allowlist-ready payload (still pass through <see cref="PrivacyFilter"/>).</returns>
    public static IReadOnlyDictionary<string, object?> ToActivity(
        PresenceState state, Uri? poster, DateTimeOffset now)
    {
        var audio = state.Kind == MediaKind.Song;
        var (details, stateLine) = Describe(state);

        if (state.Phase == PresencePhase.Paused)
        {
            // "(paused)" goes on the line that names the item; fall back to
            // details when there is no second line.
            if (stateLine is null)
            {
                details = Pad($"{details} (paused)");
            }
            else
            {
                stateLine = Pad($"{stateLine} (paused)");
            }
        }

        var payload = new Dictionary<string, object?>(StringComparer.Ordinal)
        {
            ["details"] = details,
            ["type"] = audio ? TypeListening : TypeWatching,
            ["status_display_type"] = StatusDisplayDetails,
        };

        if (stateLine is not null)
        {
            payload["state"] = stateLine;
        }

        if (state.Phase == PresencePhase.Playing && state.DurationTicks > 0)
        {
            var position = TimeSpan.FromTicks(Math.Max(0, state.PositionTicks));
            var duration = TimeSpan.FromTicks(state.DurationTicks);
            var start = now - position;
            payload["timestamps"] = new Dictionary<string, object?>(StringComparer.Ordinal)
            {
                ["start"] = start.ToUnixTimeMilliseconds(),
                ["end"] = (start + duration).ToUnixTimeMilliseconds(),
            };
        }

        if (poster is not null && poster.ToString().Length <= MaxAssetUrlLength)
        {
            payload["assets"] = new Dictionary<string, object?>(StringComparer.Ordinal)
            {
                ["large_image"] = poster.ToString(),
                ["large_text"] = Pad(state.Title, MaxLargeTextLength),
            };
        }

        return payload;
    }

    /// <summary>Serialize a payload deterministically (for snapshots/tests).</summary>
    /// <param name="payload">Payload from <see cref="ToActivity"/> after filtering.</param>
    /// <returns>Compact JSON.</returns>
    public static string Serialize(IReadOnlyDictionary<string, object?> payload)
    {
        return System.Text.Json.JsonSerializer.Serialize(payload);
    }

    /// <summary>
    /// Pad to at least 3 chars (Discord silently drops shorter strings)
    /// and truncate to the Discord cap.
    /// </summary>
    /// <param name="value">Raw text.</param>
    /// <param name="max">Length cap.</param>
    /// <returns>Normalized text.</returns>
    public static string Pad(string? value, int max = MaxTextLength)
    {
        var text = value ?? string.Empty;
        if (text.Length < MinTextLength)
        {
            text += new string('.', MinTextLength - text.Length);
        }

        return text.Length > max ? text[..max] : text;
    }

    private static (string Details, string? State) Describe(PresenceState state)
    {
        switch (state.Kind)
        {
            case MediaKind.Episode:
                var episodeLine = state.Season is null && state.Episode is null
                    ? Pad(state.Title)
                    : Pad(FormatEpisode(state));
                return (Pad(state.Series), episodeLine);

            case MediaKind.Movie:
                var title = state.Year is null
                    ? state.Title
                    : $"{state.Title} ({state.Year.Value})";
                return (Pad(title), null);

            case MediaKind.Song:
                return (Pad(state.Artist), Pad(state.Album));

            default:
                return (Pad(state.Title), null);
        }
    }

    private static string FormatEpisode(PresenceState state)
    {
        var prefix = state.Season is null
            ? string.Empty
            : $"S{state.Season.Value:00}";
        if (state.Episode is not null)
        {
            prefix += $"E{state.Episode.Value:00}";
        }

        return string.IsNullOrEmpty(prefix)
            ? state.Title
            : $"{prefix} · {state.Title}";
    }
}
