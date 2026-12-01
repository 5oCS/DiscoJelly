-- M6 (v2): account linking, password tickets, onboarding, audit.
-- Applied by the versioned runner (issue #47): every migration runs in its
-- own transaction; existing v1 gamification tables are untouched.
-- Issue #54 (account_links/link_codes), #55 (password_tickets),
-- #56 (onboarding_requests), #59 (audit_log).

-- One Jellyfin <-> Discord link. discord_id is UNIQUE (both-direction
-- uniqueness, issue #54); jellyfin_user_id is the primary key (one link
-- per Jellyfin user, same posture as the M2 JSON store it replaces).
CREATE TABLE IF NOT EXISTS account_links (
    jellyfin_user_id TEXT NOT NULL PRIMARY KEY,
    discord_id       TEXT NOT NULL UNIQUE,
    discord_username TEXT NOT NULL DEFAULT '',
    original_provider_id TEXT,
    linked_at        TEXT NOT NULL
);

-- Hashed, single-use claim codes (issue #54). Only the SHA-256 hex of the
-- code is stored; the code itself is shown exactly once to the issuer.
CREATE TABLE IF NOT EXISTS link_codes (
    token_hash      TEXT NOT NULL PRIMARY KEY,
    jellyfin_user_id TEXT NOT NULL,
    issued_to       TEXT,
    created_at      TEXT NOT NULL,
    expires_at      TEXT NOT NULL
);
CREATE INDEX IF NOT EXISTS ix_link_codes_expires ON link_codes(expires_at);

-- Single-use password set/reset tickets (issue #55). attempts +
-- locked_until implement the failed-consume lockout; the primary key on
-- the hash makes concurrent consume-once a DB-level guarantee
-- (DELETE ... WHERE token_hash = ? RETURNING).
CREATE TABLE IF NOT EXISTS password_tickets (
    token_hash      TEXT NOT NULL PRIMARY KEY,
    user_id         TEXT NOT NULL,
    revoke_sessions INTEGER NOT NULL DEFAULT 1,
    created_at      TEXT NOT NULL,
    expires_at      TEXT NOT NULL,
    attempts        INTEGER NOT NULL DEFAULT 0,
    locked_until    TEXT
);
CREATE INDEX IF NOT EXISTS ix_password_tickets_expires ON password_tickets(expires_at);

-- Discord-native onboarding state machine (issue #56):
-- None -> Pending -> Approved | Rejected (cooldown) -> None.
-- Persisted so restarts never lose a pending request.
CREATE TABLE IF NOT EXISTS onboarding_requests (
    request_id      TEXT NOT NULL PRIMARY KEY,
    discord_id      TEXT NOT NULL,
    discord_username TEXT NOT NULL DEFAULT '',
    -- Guild the request came from: DM button clicks carry no guild
    -- context, so the clicker's roles are resolved against this (M6.3).
    guild_id        TEXT,
    state           TEXT NOT NULL,
    created_at      TEXT NOT NULL,
    decided_at      TEXT,
    decided_by      TEXT,
    reason          TEXT,
    cooldown_until  TEXT
);
-- Button clicks arrive with a fixed custom id, so the review message id
-- is the routing key back to its request (M6.3/#56).
CREATE TABLE IF NOT EXISTS onboarding_review_messages (
    message_id TEXT PRIMARY KEY,
    request_id TEXT NOT NULL
);
CREATE INDEX IF NOT EXISTS ix_review_msgs_request
    ON onboarding_review_messages(request_id);

CREATE INDEX IF NOT EXISTS ix_onboarding_discord ON onboarding_requests(discord_id);
CREATE INDEX IF NOT EXISTS ix_onboarding_state ON onboarding_requests(state);

-- Append-only audit trail (issue #59). details JSON is scrubbed by
-- AuditScrubber BEFORE insert — secrets cannot reach this table.
CREATE TABLE IF NOT EXISTS audit_log (
    id      INTEGER PRIMARY KEY AUTOINCREMENT,
    at      TEXT NOT NULL,
    actor   TEXT NOT NULL,
    action  TEXT NOT NULL,
    target  TEXT,
    details TEXT NOT NULL DEFAULT '{}'
);
CREATE INDEX IF NOT EXISTS ix_audit_at ON audit_log(at);
CREATE INDEX IF NOT EXISTS ix_audit_action ON audit_log(action);
