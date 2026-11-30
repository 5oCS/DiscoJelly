/**
 * Custom achievement JSON validation (M5.7 / issue #53).
 *
 * DOM-free on purpose: config.js shows the returned message inline, and the
 * live suite probes THIS EXACT FILE with node — the shipped logic, not a
 * reimplementation.
 *
 * @param {string} raw textarea contents
 * @returns {string|null} error message, or null when valid (incl. empty)
 */
export function validateCustomAchievements(raw) {
    const knownMetrics = [
        'movies', 'episodes', 'series', 'watch_ticks', 'night_sessions', 'binge_days',
        'MovieCount', 'EpisodeCount', 'SeriesCount', 'WatchTicks', 'NightSessions', 'BingeDays'
    ];

    const text = String(raw || '').trim();
    if (!text) {
        return null;
    }

    let parsed;
    try {
        parsed = JSON.parse(text);
    } catch (err) {
        return 'Custom achievements: invalid JSON — ' + err.message;
    }

    if (!Array.isArray(parsed)) {
        return 'Custom achievements: must be a JSON array of definitions.';
    }

    const ids = new Set();
    for (let i = 0; i < parsed.length; i++) {
        const entry = parsed[i];
        const label = 'Entry ' + (i + 1);
        if (!entry || typeof entry !== 'object' || Array.isArray(entry)) {
            return label + ' must be an object like {"id","name","metric","threshold"}.';
        }
        if (typeof entry.id !== 'string' || !entry.id.trim()) {
            return label + ' needs a non-empty string id.';
        }
        if (ids.has(entry.id)) {
            return 'Duplicate achievement id "' + entry.id + '".';
        }
        ids.add(entry.id);
        if (typeof entry.name !== 'string' || !entry.name.trim()) {
            return 'Achievement "' + entry.id + '" needs a name.';
        }
        if (typeof entry.metric !== 'string' || !knownMetrics.includes(entry.metric)) {
            return 'Achievement "' + entry.id + '" has unknown metric "' +
                entry.metric + '" — use movies|episodes|series|watch_ticks|night_sessions|binge_days.';
        }
        if (typeof entry.threshold !== 'number' || !isFinite(entry.threshold) || entry.threshold <= 0) {
            return 'Achievement "' + entry.id + '" needs a threshold > 0.';
        }
    }

    return null;
}
