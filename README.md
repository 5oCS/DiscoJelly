# DiscoJelly

**Unified Discord integration for Jellyfin** — one plugin for music streaming in voice calls, Rich Presence, Discord SSO, gamification, account linking, onboarding, and administration.

[![build](https://github.com/5oCS/DiscoJelly/actions/workflows/build.yml/badge.svg)](https://github.com/5oCS/DiscoJelly/actions/workflows/build.yml)
![Jellyfin](https://img.shields.io/badge/Jellyfin-12.x-7289da?logo=jellyfin&logoColor=white)
![.NET](https://img.shields.io/badge/.NET-10.0-512bd4?logo=dotnet&logoColor=white)
[![License: GPL-3.0](https://img.shields.io/badge/License-GPL--3.0-blue.svg)](LICENSE)

> **Status: pre-alpha — M0 scaffold, M1 bot core, M2 Discord SSO, M3 Rich Presence, and M4 music in voice are shipped**; M5–M7 (gamification, accounts, release) are planned. See the [epic](https://github.com/5oCS/DiscoJelly/issues/1) for the full plan.

## Feature matrix

| # | Feature | Milestone | Status | Issue |
|---|---------|-----------|--------|-------|
| 1 | Discord bot for music streaming in voice calls | M4 | shipped | [#6](https://github.com/5oCS/DiscoJelly/issues/6) |
| 2 | Discord Rich Presence (what's playing, per-user privacy) | M3 | shipped | [#5](https://github.com/5oCS/DiscoJelly/issues/5) |
| 3 | Discord SSO login (OAuth2 + PKCE, role-based access) | M2 | shipped | [#4](https://github.com/5oCS/DiscoJelly/issues/4) |
| 4 | Leaderboards & achievements | M5 | planned | [#7](https://github.com/5oCS/DiscoJelly/issues/7) |
| 5 | User account management & Discord account linking | M6 | planned | [#8](https://github.com/5oCS/DiscoJelly/issues/8) |
| 6 | User onboarding | M6 | planned | [#8](https://github.com/5oCS/DiscoJelly/issues/8) |
| 7 | Administration & monitoring | M6 | planned | [#8](https://github.com/5oCS/DiscoJelly/issues/8) |
| 8 | Release pipeline (installable zip + manifest) | M7 | planned | [#9](https://github.com/5oCS/DiscoJelly/issues/9) |

Milestones: **M0** scaffold [#2](https://github.com/5oCS/DiscoJelly/issues/2) · **M1** bot core [#3](https://github.com/5oCS/DiscoJelly/issues/3) · **M2** SSO [#4](https://github.com/5oCS/DiscoJelly/issues/4) · **M3** presence [#5](https://github.com/5oCS/DiscoJelly/issues/5) · **M4** music/voice [#6](https://github.com/5oCS/DiscoJelly/issues/6) · **M5** gamification [#7](https://github.com/5oCS/DiscoJelly/issues/7) · **M6** accounts/onboarding/admin [#8](https://github.com/5oCS/DiscoJelly/issues/8) · **M7** release [#9](https://github.com/5oCS/DiscoJelly/issues/9)

## Design constraints

- **One plugin, not four.** Everything ships in `Jellyfin.Plugin.DiscoJelly`; features are gated by configuration toggles (see the config page's collapsible sections).
- **Rich Presence uses the Social SDK headless-sessions API** — a bot token cannot set a user's presence. The M3.1 spike verified the endpoint, device flow, and `sdk.social_layer_presence` scope live (2026-11-29, GO — see [docs/research/headless-sessions.md](docs/research/headless-sessions.md)).
- **Music runs in-process**: Jellyfin audio → ffmpeg → Opus → Discord voice, via Discord.Net's voice stack.
- **SSO is clean-room** — `EvanTrow/Jellyfin-Discord-Auth` has no license, so we implement from Discord's OAuth2 docs and copy no code.
- **Secrets never touch config files** — the bot token and client secret live in an AES-GCM SecretStore (M1.1).
- **Gamification/onboarding/admin designs derive from Jellix (GPL-3.0)**, which our GPL-3.0 license permits. See [THIRD-PARTY-NOTICES.txt](THIRD-PARTY-NOTICES.txt).

Architecture details: [docs/architecture.md](docs/architecture.md).

## Rich Presence (M3)

Playback on Jellyfin shows up on each **linked** user's Discord profile — series + episode
for TV, `Title (Year)` for movies, artist/album for music — with poster artwork when a
public server URL is configured.

**How it works**

- A per-user pipeline turns Jellyfin's `PlaybackStart/Progress/Stopped` events into a
  pure decision (publish vs. skip) and then into a Discord activity payload
  (`Presence/`, `Tracking/PlaybackTracker.cs`). One truth: `PresenceDecision`.
- Publishing uses the Social SDK **headless-sessions** endpoint
  (`POST /users/@me/headless-sessions`) with the user's own OAuth grant — throttled to
  5 sends/20 s with coalescing, 429-honoring backoff, and a session-token rotation.
  When the spike says GO is false, a bot-embed fallback keeps a degraded status line.
- **Users opt in themselves**: `/web/ConfigurationPage?name=DiscoJellyPresenceLink` →
  "Link Discord account" (OAuth consent, `openid sdk.social_layer_presence`).
  Unlinking clears live presence immediately.

**Privacy gates** (all deny-by-default): feature toggle, per-user link, per-user
opt-out list, media-kind allowlist (unknown kinds never publish), hidden/private
library items, configured private tags, hide-while-paused, and a payload allowlist
(`PrivacyFilter`) that strips anything that is not a Discord activity field — no tags,
ratings, library names, other-user data, or server name ever leave the plugin.

**Operator checklist**

1. Discord application: add the presence redirect URI (config page → Rich Presence → Copy)
   next to the SSO callback; the client secret is shared with SSO.
2. Public server URL: absolute, non-loopback — Discord fetches
   `/Items/{id}/Images/Primary` tokenless from it (loopback is rejected at save).
3. Clear delay (0–3600 s) controls how long an activity survives a stop; unlink always
   clears instantly.

## Music (M4)

Play Jellyfin's own audio in Discord voice channels, in-process:
**Jellyfin item → ffmpeg → Opus → Discord voice** via Discord.Net's voice stack.

### Requirements

- **ffmpeg** — auto-detected (`/usr/lib/jellyfin-ffmpeg/ffmpeg` in the
  official container, then distro paths, then `PATH`); override in the
  dashboard (Music section).
- **libsodium + libopus** — Discord voice natives; `libopus.so` and
  `libsodium.so` must resolve (Jellyfin's container ships libopus but NOT
  libsodium — install/deploy steps in [docs/voice-natives.md](docs/voice-natives.md)).
- The bot's Discord application **token** (M1) and the guild in the
  **allowlist** (M1).

### Commands

| Command | What it does |
| --- | --- |
| `/discojelly-play query:…` | Search the library and queue the first hits (auto-starts when idle) |
| `/discojelly-pause` / `/discojelly-resume` | Pause / resume (backpressure — no restart) |
| `/discojelly-skip` | Skip the current track |
| `/discojelly-stop` | Stop playback **and leave** the channel (queue kept) |
| `/discojelly-queue` | Show now-playing + next tracks |
| `/discojelly-remove position:` | Drop one queued track (1-based) |
| `/discojelly-move from: to:` | Reorder the queue |
| `/discojelly-shuffle` | Fisher-Yates shuffle of the upcoming queue |
| `/discojelly-summon` | Join (or move to) your voice channel |
| `/discojelly-disconnect clear:` | Leave the voice channel (optionally wipe the queue) |
| `/discojelly-random` | Queue a random library item |
| `/discojelly-volume percent:` | Set volume 0-100 (live transcode restart) |
| `/discojelly-playlist action:save\|load\|list name:…` | Named playlists (JSON file; survives restarts) |
| `/discojelly-playliked` | Queue your Jellyfin favorites (requires the M2 account link) |
| `/discojelly-nowplaying` / `/discojelly-status` | Now-playing + voice info |
| `/discojelly-bot-status` | Latency, voice, queue depth, ffmpeg health (embed) |
| `/discojelly-help` | Every command, generated live from the registry (embed) |

DJ gate: `DJ role` (config) — empty means any allowlisted member may
skip/stop/remove/move/shuffle; non-empty requires the role (or Manage Server).

### Behavior decisions (documented per the issues)

- **Duplicates are allowed** in the queue — remove by position instead.
- **Stop keeps the queue**; a later `/play` resumes where the party left
  off. `/disconnect clear:true` wipes it. Queue state is **in-memory** —
  a plugin restart loses the queue (known limitation; persistence is a
  post-M4 option).
- **Idle auto-leave**: no track + (empty channel or idle window elapsed,
  default 300 s) → the bot leaves voice.
- **Bridge**: `POST /DiscoJelly/api/music/enqueue {itemId}` (Jellyfin-auth)
  drops the item into the caller's guild queue when their Discord account
  is linked; the caller is then *remote-controlling*: Jellyfin-side
  pause/resume map onto the Discord queue and Jellyfin-side stop **skips**
  the current track (full stop stays Discord-side).
- **Scrobbling**: bot playback is reported into the caller's Jellyfin
  session (resume points / future stats), attributed via the linked
  requester (`MusicAttributeToUser`). Unlinked requesters: **skip**
  (default) or a configured **service** user — see `MusicScrobbleUnlinked`.

## Development

### Prerequisites

- .NET SDK 10.0 (Jellyfin 12 targets `net10.0`)

```bash
# Install the SDK without sudo (no system pollution):
curl -sSL https://dot.net/v1/dotnet-install.sh | bash -s -- --channel 10.0
export PATH="$HOME/.dotnet:$PATH"   # session-scoped; add to your shell rc if you want it permanent
dotnet --version                    # must print 10.0.x
```

`global.json` pins the SDK feature band with `rollForward: latestFeature`, so CI and local builds agree.

### Build & test

```bash
dotnet build DiscoJelly.sln -c Release   # warnings are errors
dotnet test  DiscoJelly.sln -c Release
```

### Layout

```
DiscoJelly.sln
Directory.Build.props            # net10.0, Nullable, warnings-as-errors, version single-source
src/Jellyfin.Plugin.DiscoJelly/ # the plugin (Web/ = dashboard config page assets)
tests/DiscoJelly.Tests/         # xUnit
scripts/                         # manifest.py, package.py (release packaging)
docs/                           # architecture + research findings
.github/workflows/              # build.yml (CI), release.yml (tags → draft release)
```

## Installing

Not published yet (M7). Once released: download `DiscoJelly-<version>.zip` from the GitHub release, then Jellyfin Dashboard → Plugins → *(install from catalog / manual upload)*.

## License

[GPL-3.0](LICENSE) — chosen deliberately so code derived from Jellix and Jellycord (both GPL-3.0) can be reused directly.

## Gamification (M5)

Persistent playback stats, achievements, and privacy-aware leaderboards —
designed from Jellix (GPL-3.0), ported clean-room against the issue specs.

### Commands (Discord)

| Command | What it does |
| --- | --- |
| `/discojelly-account` | Dashboard embed: lifetime watch time, session count, privacy state, continue-watching top 3. **Ephemeral.** Privacy buttons: Public / Private / Anonymous. |
| `/discojelly-leaderboard [metric] [period]` | Ranked board with medals and your rank footer. Metrics: `watch`/`movies`/`episodes`/`series` (default from config); periods: `today`/`week` (Monday-start)/`month`/`year`/`all`. Public unless `LeaderboardEphemeral`. Refresh button re-runs the same query. |
| `/discojelly-achievements` | Two-phase embed: unlocked with unlock dates, locked with progress bars (`42/50` ▰▰▰…). **Ephemeral.** |

Personal commands are always ephemeral; a 5 s per-user cooldown guards them
inline until M6.5 ships the shared one.

### How watch time is counted

`PlaybackTimeCalculator` turns position samples into honest media time:
paused samples give no credit, backward seeks reset the baseline, wall gaps
beyond the resume window start a new segment (no credit for the gap), a
stall longer than 30 s never inflates the total, and a wall-clock guard
clamps samples claiming more than 2× the plausible rate for three
consecutive samples (bounded inflation, documented in code). Credit is the
media-tick delta itself — speed-independent. The single-writer tracking
service stamps wall time at **event** time, persists sessions through a
`Channel` loop, recovers orphans at startup, and sweeps retention monthly.

### Periods and privacy

Bounded periods (today/week/month/year) aggregate `playback_sessions`
bucketed by end time; all-time reads cumulative `playback_stats` — their
totals are lifetime and cannot produce period numbers (documented
tradeoff). Privacy lives in `leaderboard_prefs`: **private** users are
invisible to everyone (including rankings — the gap shows), **anonymous**
users appear as `Anonymous` with no id, and your own row is always visible
to you. Ties break on earlier last activity.

### Achievements

Six seeds ship enabled: Film Fan (50 movies), Cineaste (250), Series
Junkie (500 episodes), Night Owl (session started 02:00–06:00 local),
Binge Watcher (3+ distinct episodes on 3 local days), No Life (1000 h).
Custom definitions from the config JSON merge over seeds by id — validated
on save (unique ids, known metrics, threshold > 0). Unlocks commit to the
ledger **before** announcing (DM / channel / log / disabled), so a failed
announcement can never roll one back, and the primary key guarantees
announce-once.

### Known limitations

- Retention is configured in **months** and swept monthly (the job and
  config follow the session-row lifetime; stats and unlocks are lifetime).
- Bounded-period sessions are bucketed whole by their end time — a session
  spanning midnight lands in the window where it closed.
- The per-user command cooldown is in-memory (resets on restart) until
  M6.5's shared cooldown.

## Accounts & Administration (M6)

Discord-native accounts: linking, password self-service, guided
onboarding, health monitoring and an audit trail — all configurable from
the dashboard's **DiscoJelly** page. Designed from Jellix (GPL-3.0).

### Linking (M6.1)

- `/discojelly-linkcode <user>` (Manage Server) — mints a one-time code
  for a Jellyfin user; valid `LinkCodeTtlMinutes` (default 10), shown
  once, stored only as a SHA-256 hash.
- `/discojelly-linkclaim <code>` — any Discord member claims a code,
  binding their identity to that Jellyfin account. Uniqueness is enforced
  in both directions; codes are consumed atomically (single use).
- `/discojelly-password [user]` — self (linked) or admin (Manage
  Server, with a username) issues a set-password link. The embedded page
  (`/DiscordAuth/PasswordPage?token=…`) applies it, revokes other sessions when
  *Revoke other sessions* is on (default), and locks a ticket after 5
  failed attempts. Links are hashed, single-use, valid
  `PasswordTicketTtlMinutes` (default 30).

### Onboarding (M6.3)

1. A member runs `/discojelly-request-access`.
2. The configured **owner roles** get a DM with ✅ Approve / ❌ Reject
   buttons (fallback: the **review channel** if DMs are closed).
3. Approve creates a non-admin Jellyfin user (username from Discord with
   a collision suffix), links it directly, applies the M2.6 role
   mapping, grants **Default library IDs** when the mapping grants none,
   and DMs the requester their password setup link.
4. Reject DMs the requester (optional reason) and starts the
   **rejection cooldown** (default 24 h). Pending requests expire after
   **expiry hours** (default 48) with a notice.

Every transition lands in the audit log; button clicks are spoof-guarded
(owner roles only) and idempotent.

### Health & audit (M6.4 / M6.6)

- **Health section** → *Refresh snapshot* shows per-subsystem probes
  (gateway + latency, voice, queue, playback recency, presence, database,
  ffmpeg, secrets), cached 30 s server-side.
- `/discojelly-health` — same snapshot, ephemeral, admin-only
  (admin role, onboarding-owner role, or Manage Server).
- **Outage alert**: when the gateway stays down past
  *Outage alert threshold* (default 120 s), one message is posted to
  *Outage alert channel* per incident.
- `/discojelly-audit [count]` — recent audit entries (admin-only).
  Every link, password, onboarding and config change is recorded;
  details pass a redaction filter (tokens, JWTs, key=value secrets) so
  secrets provably never reach the table. Retention:
  *Audit retention days* (default 365), purged at startup.

### Rate limits (M6.5)

One in-memory sliding-window limiter (single-node; HA deployments need a
shared store): `onboarding_request` 5/h, `link_claim` 3/10 min,
`password_issue` 5/h, `personal_command` 1/5 s per user — overridable in
the config JSON under `RateLimits`. In-flight Discord sends are capped by
`DiscordApiMaxConcurrency` (default 4).

### Admin notes

- `PublicBaseUrl` must be set for Discord commands to hand out absolute
  links (password pages); otherwise they send relative paths.
- Fail-closed defaults: empty owner roles = nobody can approve
  onboarding; the bot never grants admin through onboarding.
- `admin_config_change` audit rows record which properties changed
  (names only, never values).
