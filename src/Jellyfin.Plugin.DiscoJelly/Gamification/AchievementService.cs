using Jellyfin.Plugin.DiscoJelly.Configuration;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.DiscoJelly.Gamification;

/// <summary>
/// Achievement definitions + evaluation + unlock ledger (issue #50).
///
/// Evaluation runs on every stats write (the <see cref="IAchievementUnlockSink"/>
/// hook from M5.3): compute the candidate metrics once, then for each
/// definition that crosses its threshold and is not yet unlocked, commit the
/// ledger row first (INSERT OR IGNORE — PK (user_id, achievement_id) is the
/// no-double-announce guarantee) and announce second. Announcement failures
/// are swallowed by the announcer and can never roll back an unlock.
/// </summary>
public sealed class AchievementService : IAchievementUnlockSink
{
    private readonly AchievementStore _store;
    private readonly IGamificationItemInfo _items;
    private readonly IPluginConfigProvider _config;
    private readonly AchievementAnnouncer _announcer;
    private readonly TimeProvider _time;
    private readonly ILogger<AchievementService> _log;

    /// <summary>Initializes a new instance of the <see cref="AchievementService"/> class.</summary>
    /// <param name="store">Achievement persistence.</param>
    /// <param name="items">Item-kind resolver (library-backed in prod).</param>
    /// <param name="config">Plugin config (custom definitions).</param>
    /// <param name="announcer">Unlock announcer.</param>
    /// <param name="time">Clock (injectable for deterministic night/binge tests).</param>
    /// <param name="log">Logger.</param>
    public AchievementService(
        AchievementStore store,
        IGamificationItemInfo items,
        IPluginConfigProvider config,
        AchievementAnnouncer announcer,
        TimeProvider? time = null,
        ILogger<AchievementService>? log = null)
    {
        _store = store;
        _items = items;
        _config = config;
        _announcer = announcer;
        _time = time ?? TimeProvider.System;
        _log = log ?? Microsoft.Extensions.Logging.Abstractions.NullLogger<AchievementService>.Instance;
    }

    /// <summary>Hook called by the tracking service after every stats write.</summary>
    public Task OnStatsUpdatedAsync(StatsTotals totals)
        => EvaluateAsync(totals.UserId);

    /// <summary>
    /// Evaluates every definition for one user. Idempotent: already-unlocked
    /// achievements are skipped, and a race between two evaluators resolves
    /// to exactly one INSERT (the loser gets false and stays silent).
    /// </summary>
    /// <param name="userId">Jellyfin user.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>Ids newly unlocked by this call.</returns>
    public async Task<IReadOnlyList<string>> EvaluateAsync(
        Guid userId,
        CancellationToken ct = default)
    {
        var defs = LoadDefinitions();
        _store.EnsureSeeded(SeedAchievements.All);

        var unlocked = _store.GetUnlocks(userId);
        var metrics = ComputeMetrics(userId);
        var newlyUnlocked = new List<string>();

        foreach (var def in defs)
        {
            ct.ThrowIfCancellationRequested();
            if (unlocked.Contains(def.Id))
            {
                continue;
            }

            if (!metrics.TryGetValue(def.Metric, out var value) || value < def.Threshold)
            {
                continue;
            }

            // Commit first, announce second (issue #50).
            if (!_store.TryInsertUnlock(userId, def.Id, _time.GetUtcNow().ToUnixTimeSeconds()))
            {
                continue; // another evaluator won the race — no double announce
            }

            newlyUnlocked.Add(def.Id);
            _log.LogInformation(
                "Achievement unlocked: {Id} by {User} ({Metric}={Value} >= {Threshold})",
                def.Id, userId, def.Metric, value, def.Threshold);

            try
            {
                await _announcer.AnnounceAsync(userId, def, value, ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                // Belt and braces: the announcer is already non-fatal, but a
                // lock must never be able to fail the stats-write hook.
                _log.LogWarning(ex, "Announcement threw for {Id} / {User}", def.Id, userId);
            }
        }

        return newlyUnlocked;
    }

    /// <summary>
    /// Admin recompute after definition changes (<c>/achievements recompute</c>,
    /// issue #50): same evaluation, reported with a summary line.
    /// </summary>
    /// <param name="userId">Jellyfin user.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>Ids newly unlocked.</returns>
    public async Task<IReadOnlyList<string>> RecomputeAsync(
        Guid userId,
        CancellationToken ct = default)
    {
        var unlocked = await EvaluateAsync(userId, ct).ConfigureAwait(false);
        _log.LogInformation(
            "Achievement recompute for {User}: {Count} new unlock(s), {Total} total",
            userId,
            unlocked.Count,
            _store.GetUnlocks(userId).Count);
        return unlocked;
    }

    /// <summary>
    /// Seed ∪ custom definitions: config JSON merged over the shipped seeds
    /// by id (custom wins). Invalid JSON logs a warning and is ignored.
    /// </summary>
    public IReadOnlyList<AchievementDefinition> LoadDefinitions()
    {
        var custom = SeedAchievements.ParseCustom(
            _config.Current.CustomAchievementsJson,
            message => _log.LogWarning("Custom achievements: {Reason}", message));
        var merged = SeedAchievements.Merge(SeedAchievements.All, custom);
        return merged;
    }

    /// <summary>
    /// Computes every candidate metric for one user in a single pass.
    /// Night window = session start in [02:00, 06:00) local (server time);
    /// a binge day = a local date with 3+ distinct watched episodes.
    /// </summary>
    internal Dictionary<AchievementMetric, long> ComputeMetrics(Guid userId)
    {
        var metrics = new Dictionary<AchievementMetric, long>
        {
            [AchievementMetric.WatchTicks] = _store.GetWatchTicks(userId),
        };

        var movieIds = new HashSet<Guid>();
        var episodeIds = new HashSet<Guid>();
        var seriesIds = new HashSet<Guid>();
        var kindCache = new Dictionary<Guid, AchievementItemKind>();
        var seriesCache = new Dictionary<Guid, Guid?>();

        foreach (var row in _store.GetItemStats(userId))
        {
            var kind = KindCached(kindCache, row.ItemId);
            switch (kind)
            {
                case AchievementItemKind.Movie:
                    movieIds.Add(row.ItemId);
                    break;
                case AchievementItemKind.Episode:
                    episodeIds.Add(row.ItemId);
                    if (SeriesCached(seriesCache, row.ItemId) is { } series)
                    {
                        seriesIds.Add(series);
                    }

                    break;
            }
        }

        metrics[AchievementMetric.MovieCount] = movieIds.Count;
        metrics[AchievementMetric.EpisodeCount] = episodeIds.Count;
        metrics[AchievementMetric.SeriesCount] = seriesIds.Count;

        var localZone = _time.LocalTimeZone;
        long nightSessions = 0;
        var bingeEpisodesByLocalDate = new Dictionary<DateTime, HashSet<Guid>>();

        foreach (var session in _store.GetSessions(userId))
        {
            var local = TimeZoneInfo.ConvertTime(
                DateTimeOffset.FromUnixTimeSeconds(session.StartedAtUnix),
                localZone);

            if (local.Hour is >= 2 and < 6)
            {
                nightSessions++;
            }

            // Episodes only — a movie marathon is not a binge (issue #50).
            if (KindCached(kindCache, session.ItemId) != AchievementItemKind.Episode)
            {
                continue;
            }

            var day = local.Date;
            if (!bingeEpisodesByLocalDate.TryGetValue(day, out var episodes))
            {
                episodes = new HashSet<Guid>();
                bingeEpisodesByLocalDate[day] = episodes;
            }

            episodes.Add(session.ItemId);
        }

        long bingeDays = 0;
        foreach (var episodes in bingeEpisodesByLocalDate.Values)
        {
            if (episodes.Count >= 3)
            {
                bingeDays++;
            }
        }

        metrics[AchievementMetric.NightSessions] = nightSessions;
        metrics[AchievementMetric.BingeDays] = bingeDays;
        return metrics;
    }

    private AchievementItemKind KindCached(
        Dictionary<Guid, AchievementItemKind> cache,
        Guid itemId)
    {
        if (!cache.TryGetValue(itemId, out var kind))
        {
            kind = _items.KindOf(itemId);
            cache[itemId] = kind;
        }

        return kind;
    }

    private Guid? SeriesCached(Dictionary<Guid, Guid?> cache, Guid itemId)
    {
        if (!cache.TryGetValue(itemId, out var series))
        {
            series = _items.SeriesIdOf(itemId);
            cache[itemId] = series;
        }

        return series;
    }
}
