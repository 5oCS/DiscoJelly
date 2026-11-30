using System.Text.Json;

namespace Jellyfin.Plugin.DiscoJelly.Gamification;

/// <summary>
/// Metric an achievement is evaluated against (issue #50).
/// </summary>
public enum AchievementMetric
{
    /// <summary>Distinct movies watched.</summary>
    MovieCount,

    /// <summary>Distinct episodes watched.</summary>
    EpisodeCount,

    /// <summary>Distinct series with at least one watched episode.</summary>
    SeriesCount,

    /// <summary>Lifetime counted watch ticks.</summary>
    WatchTicks,

    /// <summary>Sessions that started in the night window (02:00–05:59 local).</summary>
    NightSessions,

    /// <summary>Local days on which 3+ distinct episodes were watched.</summary>
    BingeDays,
}

/// <summary>
/// One achievement (id, name, description, metric, threshold) — the shape
/// stored in the <c>achievements</c> table and parsed from config JSON.
/// </summary>
public sealed record AchievementDefinition(
    string Id,
    string Name,
    string Description,
    AchievementMetric Metric,
    long Threshold);

/// <summary>
/// Seed definitions shipped with the plugin (issue #50). Custom definitions
/// from config merge over these by id.
/// </summary>
public static class SeedAchievements
{
    /// <summary>1000 hours in ticks (100 ns): 1000 × 3600 × 10^7.</summary>
    public const long NoLifeTicks = 36_000_000_000_000L;

    /// <summary>The six shipped definitions.</summary>
    public static IReadOnlyList<AchievementDefinition> All { get; } = new[]
    {
        new AchievementDefinition(
            "film_fan", "Film Fan", "Watch 50 different movies",
            AchievementMetric.MovieCount, 50),
        new AchievementDefinition(
            "cineaste", "Cineaste", "Watch 250 different movies",
            AchievementMetric.MovieCount, 250),
        new AchievementDefinition(
            "series_junkie", "Series Junkie", "Watch 500 different episodes",
            AchievementMetric.EpisodeCount, 500),
        new AchievementDefinition(
            "night_owl", "Night Owl", "Start a session after 02:00 local time",
            AchievementMetric.NightSessions, 1),
        new AchievementDefinition(
            "binge_watcher", "Binge Watcher", "Watch 3+ episodes in one day on 3 different days",
            AchievementMetric.BingeDays, 3),
        new AchievementDefinition(
            "no_life", "No Life", "Watch 1000 hours in total",
            AchievementMetric.WatchTicks, NoLifeTicks),
    };

    /// <summary>
    /// Parses custom definitions from config JSON — an array of
    /// <c>{"id","name","description","metric","threshold"}</c> objects.
    /// Metric accepts the issue's slugs (movies, episodes, series,
    /// watch_ticks, night_sessions, binge_days) as well as the enum names.
    /// Invalid entries are skipped with a warning — one bad row must not
    /// break evaluation.
    /// </summary>
    public static IReadOnlyList<AchievementDefinition> ParseCustom(
        string json,
        Action<string>? onInvalid = null)
    {
        if (string.IsNullOrWhiteSpace(json))
        {
            return Array.Empty<AchievementDefinition>();
        }

        JsonDocument document;
        try
        {
            document = JsonDocument.Parse(
                json,
                new JsonDocumentOptions
                {
                    CommentHandling = JsonCommentHandling.Skip,
                    AllowTrailingCommas = true,
                });
        }
        catch (JsonException ex)
        {
            onInvalid?.Invoke($"custom achievements JSON is invalid: {ex.Message}");
            return Array.Empty<AchievementDefinition>();
        }

        using (document)
        {
            if (document.RootElement.ValueKind != JsonValueKind.Array)
            {
                onInvalid?.Invoke("custom achievements JSON must be an array");
                return Array.Empty<AchievementDefinition>();
            }

            var valid = new List<AchievementDefinition>();
            var index = 0;
            foreach (var element in document.RootElement.EnumerateArray())
            {
                index++;
                if (element.ValueKind != JsonValueKind.Object)
                {
                    onInvalid?.Invoke($"entry {index} is not an object — skipped");
                    continue;
                }

                string? id = ReadString(element, "id");
                string? name = ReadString(element, "name");
                var description = ReadString(element, "description") ?? string.Empty;
                var metricRaw = ReadString(element, "metric");
                long threshold = 0;
                if (element.TryGetProperty("threshold", out var thresholdElement)
                    && thresholdElement.TryGetInt64(out var parsedThreshold))
                {
                    threshold = parsedThreshold;
                }

                if (string.IsNullOrWhiteSpace(id)
                    || string.IsNullOrWhiteSpace(name)
                    || threshold <= 0
                    || metricRaw is null
                    || !TryParseMetric(metricRaw, out var metric))
                {
                    onInvalid?.Invoke(
                        $"entry {index} ('{id}') needs id, name, a known metric and a positive threshold — skipped");
                    continue;
                }

                valid.Add(new AchievementDefinition(id, name, description, metric, threshold));
            }

            return valid;
        }
    }

    private static string? ReadString(JsonElement element, string property)
        => element.TryGetProperty(property, out var value)
           && value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : null;

    /// <summary>
    /// Accepts issue slugs (watch_ticks, movies, …) and enum names
    /// (WatchTicks, MovieCount, …), case-insensitively.
    /// </summary>
    public static bool TryParseMetric(string raw, out AchievementMetric metric)
    {
        var slugMap = new Dictionary<string, AchievementMetric>(StringComparer.OrdinalIgnoreCase)
        {
            ["movies"] = AchievementMetric.MovieCount,
            ["movie_count"] = AchievementMetric.MovieCount,
            ["episodes"] = AchievementMetric.EpisodeCount,
            ["episode_count"] = AchievementMetric.EpisodeCount,
            ["series"] = AchievementMetric.SeriesCount,
            ["series_count"] = AchievementMetric.SeriesCount,
            ["watch_ticks"] = AchievementMetric.WatchTicks,
            ["night_sessions"] = AchievementMetric.NightSessions,
            ["binge_days"] = AchievementMetric.BingeDays,
        };

        if (slugMap.TryGetValue(raw, out metric))
        {
            return true;
        }

        return Enum.TryParse(raw, ignoreCase: true, out metric);
    }

    /// <summary>
    /// Seed ∪ custom: custom definitions override seeds with the same id.
    /// </summary>
    public static IReadOnlyList<AchievementDefinition> Merge(
        IReadOnlyList<AchievementDefinition> seeds,
        IReadOnlyList<AchievementDefinition> custom)
    {
        var byId = new Dictionary<string, AchievementDefinition>(StringComparer.Ordinal);
        foreach (var def in seeds)
        {
            byId[def.Id] = def;
        }

        foreach (var def in custom)
        {
            byId[def.Id] = def;
        }

        return byId.Values.OrderBy(d => d.Id, StringComparer.Ordinal).ToList();
    }
}
