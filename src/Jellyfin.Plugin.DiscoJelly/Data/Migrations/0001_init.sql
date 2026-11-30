-- M5.1 v1 — gamification core (issue #47).
-- Applied by Data/DiscoJellyMigrator as a single transactional migration.
-- v2 is reserved for M6 (accounts/SSO tables) and must never edit this file.

CREATE TABLE IF NOT EXISTS playback_sessions (
    id            INTEGER PRIMARY KEY AUTOINCREMENT,
    user_id       TEXT    NOT NULL,
    jellyfin_session_id TEXT NOT NULL,
    item_id       TEXT    NOT NULL,
    started_at    INTEGER NOT NULL,       -- unix seconds
    ended_at      INTEGER,
    counted_ticks INTEGER NOT NULL DEFAULT 0,
    speed         REAL    NOT NULL DEFAULT 1.0
);

CREATE TABLE IF NOT EXISTS playback_stats (
    user_id      TEXT NOT NULL,
    item_id      TEXT NOT NULL,
    play_count   INTEGER NOT NULL DEFAULT 0,
    total_ticks  INTEGER NOT NULL DEFAULT 0,
    last_played  INTEGER NOT NULL,
    PRIMARY KEY (user_id, item_id)
);

CREATE TABLE IF NOT EXISTS achievements (
    id TEXT PRIMARY KEY,
    name TEXT NOT NULL,
    description TEXT NOT NULL,
    metric TEXT NOT NULL,
    threshold INTEGER NOT NULL
);

CREATE TABLE IF NOT EXISTS achievement_unlocks (
    user_id TEXT NOT NULL,
    achievement_id TEXT NOT NULL,
    unlocked_at INTEGER NOT NULL,
    PRIMARY KEY (user_id, achievement_id)
);

CREATE TABLE IF NOT EXISTS leaderboard_prefs (
    user_id TEXT PRIMARY KEY,
    visibility TEXT NOT NULL DEFAULT 'public'  -- public|private|anonymous
);

-- Queue persistence: lifts the M4 in-memory-queue known limitation.
CREATE TABLE IF NOT EXISTS saved_queues (
    guild_id TEXT PRIMARY KEY,
    queue_json TEXT NOT NULL,
    updated_at INTEGER NOT NULL
);

CREATE INDEX IF NOT EXISTS idx_stats_last_played
    ON playback_stats(user_id, last_played);

CREATE INDEX IF NOT EXISTS idx_sessions_user_started
    ON playback_sessions(user_id, started_at);
