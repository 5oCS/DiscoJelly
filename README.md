# DiscoJelly

**Unified Discord integration for Jellyfin** — one plugin for music streaming in voice calls, Rich Presence, Discord SSO, gamification, account linking, onboarding, and administration.

[![build](https://github.com/5oCS/DiscoJelly/actions/workflows/build.yml/badge.svg)](https://github.com/5oCS/DiscoJelly/actions/workflows/build.yml)
![Jellyfin](https://img.shields.io/badge/Jellyfin-12.x-7289da?logo=jellyfin&logoColor=white)
![.NET](https://img.shields.io/badge/.NET-10.0-512bd4?logo=dotnet&logoColor=white)
[![License: GPL-3.0](https://img.shields.io/badge/License-GPL--3.0-blue.svg)](LICENSE)

> **Status: v0.1.0 — all milestones M0–M6 shipped; M7 is the release milestone.** Music, Rich Presence, SSO, gamification, accounts, onboarding, and admin tooling are functional and covered by unit + live container tests. See the [epic](https://github.com/5oCS/DiscoJelly/issues/1) for the full plan.

## Feature matrix

| # | Feature | Milestone | Status | Issue |
|---|---------|-----------|--------|-------|
| 1 | Discord bot for music streaming in voice calls | M4 | ✅ shipped | [#6](https://github.com/5oCS/DiscoJelly/issues/6) |
| 2 | Discord Rich Presence (what's playing, per-user privacy) | M3 | ✅ shipped | [#5](https://github.com/5oCS/DiscoJelly/issues/5) |
| 3 | Discord SSO login (OAuth2 + PKCE, role-based access) | M2 | ✅ shipped | [#4](https://github.com/5oCS/DiscoJelly/issues/4) |
| 4 | Leaderboards & achievements | M5 | ✅ shipped | [#7](https://github.com/5oCS/DiscoJelly/issues/7) |
| 5 | User account management & Discord account linking | M6 | ✅ shipped | [#8](https://github.com/5oCS/DiscoJelly/issues/8) |
| 6 | User onboarding | M6 | ✅ shipped | [#8](https://github.com/5oCS/DiscoJelly/issues/8) |
| 7 | Administration & monitoring | M6 | ✅ shipped | [#8](https://github.com/5oCS/DiscoJelly/issues/8) |
| 8 | Release pipeline (installable zip + manifest) | M7 | ✅ shipped | [#9](https://github.com/5oCS/DiscoJelly/issues/9) |

Milestones: **M0** scaffold [#2](https://github.com/5oCS/DiscoJelly/issues/2) · **M1** bot core [#3](https://github.com/5oCS/DiscoJelly/issues/3) · **M2** SSO [#4](https://github.com/5oCS/DiscoJelly/issues/4) · **M3** presence [#5](https://github.com/5oCS/DiscoJelly/issues/5) · **M4** music/voice [#6](https://github.com/5oCS/DiscoJelly/issues/6) · **M5** gamification [#7](https://github.com/5oCS/DiscoJelly/issues/7) · **M6** accounts/onboarding/admin [#8](https://github.com/5oCS/DiscoJelly/issues/8) · **M7** release [#9](https://github.com/5oCS/DiscoJelly/issues/9)

## Design constraints

- **One plugin, not four.** Everything ships in `Jellyfin.Plugin.DiscoJelly`; features are gated by configuration toggles (see the config page's collapsible sections).
- **Rich Presence uses the Social SDK headless-sessions API** — a bot token cannot set a user's presence. The M3.1 spike verified the endpoint, device flow, and `sdk.social_layer_presence` scope live (2026-11-29, GO — see [docs/research/headless-sessions.md](docs/research/headless-sessions.md)).
- **Music runs in-process**: Jellyfin audio → ffmpeg → Opus → Discord voice, via Discord.Net's voice stack.
- **SSO is clean-room** — `EvanTrow/Jellyfin-Discord-Auth` has no license, so we implement from Discord's OAuth2 docs and copy no code.
- **Secrets never touch config files** — the bot token and client secret live in an AES-GCM SecretStore (M1.1).
- **Gamification/onboarding/admin designs derive from Jellix (GPL-3.0)**, which our GPL-3.0 license permits. See [THIRD-PARTY-NOTICES.txt](THIRD-PARTY-NOTICES.txt).

## Install

**Recommended: repository URL.** Dashboard → **Plugins → Repositories → Add Repository** → name `DiscoJelly Repository`, URL:

```
https://github.com/5oCS/DiscoJelly/releases/latest/download/repository.json
```

then **Plugins → Catalog → DiscoJelly → Install** → restart.

**Or manual zip:**

1. Download `DiscoJelly-<version>.zip` from the [Releases page](https://github.com/5oCS/DiscoJelly/releases).
2. Jellyfin Dashboard → **Plugins → (+)** → select the zip → restart Jellyfin when prompted.
3. Open **Dashboard → Plugins → DiscoJelly** and configure (below).
4. Create a Discord application for the bot token (next section).

Full walkthrough incl. `repository.json` vs `manifest.json`: **[docs/install.md](docs/install.md)**.

## Discord application setup (one application does everything)

One Discord application provides the bot, the OAuth2 SSO client, and the presence device flow. Complete walkthrough: **[docs/discord-app-setup.md](docs/discord-app-setup.md)** — the checklist:

- [ ] **Bot** → create, copy the **bot token** (goes into the plugin's SecretStore — never a config file).
- [ ] **OAuth2** → copy **Client ID** + **Client Secret** (SecretStore), add redirect `https://<your-jellyfin>/DiscordAuth/Callback` (plus the presence redirect from the config page).
- [ ] **Bot → Privileged Gateway Intents**: enable **Server Members Intent** and **Message Content Intent**; the plugin uses **Guilds**, **GuildMembers**, and **GuildVoiceStates** — **Presence intent is NOT required** (Rich Presence publishes through the Social SDK headless-sessions API, not the bot).
- [ ] Invite the bot with `bot applications.commands` scopes to the guilds in your allowlist.

## Configuration

Everything is configured from **Dashboard → Plugins → DiscoJelly** (collapsible per-module sections). Highlights:

- **Bot** — token (SecretStore), guild allowlist, command scope (`guild` = allowlisted guilds only, `global` = everywhere with publishing still gated), DJ role.
- **Presence** — per-user opt-in link, media-kind allowlist, private-tag exclusions, artwork **public server URL** (required for thumbnails — Discord fetches them anonymously), clear delay.
- **SSO** — enable, role mapping (Discord role → Jellyfin access), `PublicBaseUrl` (absolute callback/password URLs when Jellyfin cannot report its own).
- **Music** — ffmpeg path, transcoding bitrate, queue/voice settings, idle auto-leave.
- **Gamification** — custom achievements JSON, announcement mode (`dm`/`channel`/`log`/`disabled`), leaderboard default metric, retention (months).
- **Onboarding** — owner roles (**fail-closed** if unset), review channel, request expiry, rejection cooldown, default library IDs.
- **Health & limits** — alert channel, outage threshold, per-operation rate-limit overrides (`RateLimits` JSON).
- **Advanced** — audit retention days (default 365).

## Commands

Slash commands publish to Discord subject to scope/allowlist; admin commands fail closed without authorization (Manage Server, an onboarding-owner role, or the configured admin role).

### Music

| Command | Description |
|---|---|
| `/discojelly-play` | Search the library and queue the first hits (auto-starts when idle) |
| `/discojelly-pause` | Pause music playback |
| `/discojelly-resume` | Resume music playback |
| `/discojelly-skip` | Skip the current track |
| `/discojelly-stop` | Stop playback and leave the voice channel |
| `/discojelly-remove` | Drop one queued track (1-based position) |
| `/discojelly-move` | Move a queued track to a new position |
| `/discojelly-shuffle` | Shuffle the upcoming queue |
| `/discojelly-queue` | Show the music queue |
| `/discojelly-disconnect` | Leave the voice channel (optionally wipe the queue) |
| `/discojelly-volume` | Set volume 0-100 (live transcode restart) |
| `/discojelly-playlist` | Named playlists (save / load / list; JSON file survives restarts) |
| `/discojelly-random` | Queue a random track from the library |
| `/discojelly-playliked` | Play your Jellyfin favorites |
| `/discojelly-summon` | Join (or move to) your voice channel |
| `/discojelly-nowplaying` | What is playing right now (with voice info) |
| `/discojelly-status` | Alias of nowplaying with voice channel info |
| `/discojelly-bot-status` | Music bot health: latency, voice, queue, ffmpeg |
| `/discojelly-help` | Show every command (generated from the registry) |

### Accounts & SSO

| Command | Description |
|---|---|
| `/discojelly-sso` | Sign in to Jellyfin with Discord |
| `/discojelly-accounts` | Link your Jellyfin and Discord accounts |
| `/discojelly-linkcode` | Issue a one-time code linking a Jellyfin user to Discord (admin) |
| `/discojelly-linkclaim` | Claim a link code to connect your Discord account to Jellyfin |
| `/discojelly-password` | Get a link to set your Jellyfin password (admin: pass a username) |
| `/discojelly-request-access` | Ask for a Jellyfin account (reviewed by the server owners) |

### Gamification

| Command | Description |
|---|---|
| `/discojelly-account` | Your stats dashboard |
| `/discojelly-leaderboard` | Ranked stats |
| `/discojelly-achievements` | Your achievements |
| `/discojelly-gamification` | Leaderboards and achievements |

### Presence

| Command | Description |
|---|---|
| `/discojelly-presence` | Show what you are watching on Discord |

### Status & administration

| Command | Description |
|---|---|
| `/discojelly-ping` | Check that DiscoJelly is alive |
| `/discojelly-health` | DiscoJelly health snapshot (admin) |
| `/discojelly-audit` | Recent DiscoJelly audit entries (admin) |

Component routes are dispatched but never published as slash commands: the onboarding review buttons `dj-onb-approve` / `dj-onb-reject`, the leaderboard refresh `discojelly:lb:refresh:<metric>:<period>`, and the privacy buttons `discojelly:privacy:public`, `discojelly:privacy:private`, `discojelly:privacy:anonymous`.

CI enforces that these tables match the registry exactly (`scripts/check_readme_commands.py`).

## Module usage notes

### Rich Presence (M3)

Playback on Jellyfin shows up on each **linked** user's Discord profile — series + episode for TV, `Title (Year)` for movies, artist/album for music — with poster artwork when a public server URL is configured.

**How it works**

- A per-user pipeline turns Jellyfin's `PlaybackStart/Progress/Stopped` events into a pure decision (publish vs. skip) and then into a Discord activity payload (`Presence/`, `Tracking/PlaybackTracker.cs`). One truth: `PresenceDecision`.
- Publishing uses the Social SDK **headless-sessions** endpoint (`POST /users/@me/headless-sessions`) with the user's own OAuth grant — throttled to 5 sends/20 s with coalescing, 429-honoring backoff, and session-token rotation.
- **Users opt in themselves**: the presence link on the config page (OAuth consent, `openid sdk.social_layer_presence`). Unlinking clears live presence immediately.

**Privacy gates** (all deny-by-default): feature toggle, per-user link, per-user opt-out list, media-kind allowlist (unknown kinds never publish), hidden/private library items, configured private tags, hide-while-paused, and a payload allowlist (`PrivacyFilter`) that strips anything that is not a Discord activity field — ratings, library names, other-user data, and server name never leave the plugin.

**Operator checklist**

1. Discord application: add the presence redirect URI (config page → Rich Presence → Copy) next to the SSO callback; the client secret is shared with SSO.
2. Public server URL: absolute, non-loopback — Discord fetches `/Items/{id}/Images/Primary` tokenless from it (loopback is rejected at save).
3. Clear delay (0–3600 s) controls how long an activity survives a stop; unlink always clears instantly.

### Music (M4)

Play Jellyfin's own audio in Discord voice channels, in-process: **Jellyfin item → ffmpeg → Opus → Discord voice** via Discord.Net's voice stack.

**Requirements**

- **ffmpeg** — auto-detected (`/usr/lib/jellyfin-ffmpeg/ffmpeg` in the official container, then distro paths, then `PATH`); override in the dashboard (Music section).
- **libsodium + libopus** — Discord voice natives; Jellyfin's container ships libopus but NOT libsodium — deploy steps in [docs/voice-natives.md](docs/voice-natives.md).
- The bot's Discord application **token** and the guild in the **allowlist**.

**Behavior decisions**

- **Duplicates are allowed** in the queue — remove by position instead.
- **Stop keeps the queue**; a later `/discojelly-play` resumes where the party left off. `/discojelly-disconnect clear:true` wipes it. Queue state is **in-memory** — a plugin restart loses the queue (known limitation).
- **Idle auto-leave**: no track + (empty channel or idle window elapsed, default 300 s) → the bot leaves voice.
- **Bridge**: `POST /DiscoJelly/api/music/enqueue {itemId}` (Jellyfin-auth) drops the item into the caller's guild queue when their Discord account is linked; Jellyfin-side pause/resume map onto the Discord queue and stop **skips** the current track.
- **Scrobbling**: bot playback is reported into the caller's Jellyfin session, attributed via the linked requester (`MusicAttributeToUser`). Unlinked requesters: **skip** (default) or a configured **service** user (`MusicScrobbleUnlinked`).
- DJ gate: empty DJ role = any allowlisted member may skip/stop/remove/move/shuffle; non-empty requires the role (or Manage Server).

### SSO & account linking (M2/M6)

- `/discojelly-sso` runs OAuth2 + PKCE with Discord; role mapping grants Jellyfin access by Discord role (M2.6).
- `/discojelly-linkcode <user>` (Manage Server) mints a one-time code for a Jellyfin user — valid `LinkCodeTtlMinutes` (default 10), shown once, stored only as a SHA-256 hash.
- `/discojelly-linkclaim <code>` — any Discord member claims a code, binding their identity to that Jellyfin account. Uniqueness is enforced in both directions; codes are consumed atomically (single use).
- `/discojelly-password [user]` — self (linked) or admin (Manage Server, with a username) issues a set-password link. The embedded page (`/DiscordAuth/PasswordPage?token=…`) applies it, revokes other sessions when enabled (default), and locks a ticket after 5 failed attempts. Links are hashed, single-use, valid `PasswordTicketTtlMinutes` (default 30).
- The M2 `/admin-link` stopgap endpoint is **retired** (404) — linking is SQLite-backed through the M6.1 service.

### Onboarding (M6)

1. A member runs `/discojelly-request-access`.
2. The configured **owner roles** get a DM with `dj-onb-approve` / `dj-onb-reject` buttons (fallback: the **review channel** if DMs are closed).
3. Approve creates a non-admin Jellyfin user (username from Discord with a collision suffix), links it directly, applies the role mapping, grants **Default library IDs** when the mapping grants none, and DMs the requester their password setup link.
4. Reject DMs the requester (optional reason) and starts the **rejection cooldown** (default 24 h). Pending requests expire after **expiry hours** (default 48) with a notice.

One pending request per Discord user; every transition lands in the audit log; button clicks are spoof-guarded (owner roles only, DM clicker resolved through the stored guild) and idempotent.

### Gamification (M5)

- Watch time via `PlaybackTimeCalculator`: paused samples give no credit, backward seeks reset the baseline, wall gaps beyond the resume window start a new segment, stalls > 30 s never inflate totals, and a wall-clock guard clamps > 2× rate samples (three consecutive). Credit is media-tick delta — speed-independent. Sessions persist through a single-writer `Channel` loop, orphans recover at startup, retention sweeps monthly.
- Periods: `today`/`week`/`month`/`year` bucket `playback_sessions` by end time; `all` reads cumulative `playback_stats` (lifetime, documented tradeoff). Ties break on earlier last activity.
- Privacy in `leaderboard_prefs`: **private** users invisible everywhere, **anonymous** users appear as `Anonymous` with no id, your own row is always visible to you.
- Six seed achievements ship enabled (Film Fan, Cineaste, Series Junkie, Night Owl, Binge Watcher, No Life); custom definitions from config JSON merge over seeds (validated: unique ids, known metrics, threshold > 0). Unlocks commit to the ledger **before** announcing (DM / channel / log / disabled) — announce-once is guaranteed by the primary key.
- Known limits: retention in **months** swept monthly; sessions spanning midnight bucket where they closed.

### Health & audit (M6)

- **Health section** → *Refresh snapshot* shows per-subsystem probes (gateway + latency, voice, queue, playback recency, presence, database, ffmpeg, secrets), cached 30 s server-side; `/discojelly-health` returns the same snapshot (admin-only, ephemeral).
- **Outage alert**: gateway down past *Outage alert threshold* (default 120 s) → one message per incident to *Outage alert channel*.
- `/discojelly-audit [count]` — recent audit entries (admin-only). Link, password, onboarding and config changes are recorded; a redaction filter (tokens, JWTs, key=value secrets) keeps secrets out of the table. Retention: *Audit retention days* (default 365), purged at startup.

### Rate limits (M6)

One in-memory sliding-window limiter (single-node; HA deployments need a shared store): `onboarding_request` 5/h, `link_claim` 3/10 min, `password_issue` 5/h, `personal_command` 1/5 s per user — overridable in the config JSON under `RateLimits`. In-flight Discord sends are capped by `DiscordApiMaxConcurrency` (default 4).

### Admin notes

- `PublicBaseUrl` must be set for Discord commands to hand out absolute links (password pages); otherwise they send relative paths.
- Fail-closed defaults: empty owner roles = nobody can approve onboarding; the bot never grants admin through onboarding.
- `admin_config_change` audit rows record which properties changed (names only, never values).

## Troubleshooting

| Symptom | Fix |
|---|---|
| Voice won't connect / `opus` errors | Native libs missing — follow [docs/voice-natives.md](docs/voice-natives.md) |
| `/discojelly-bot-status` shows ffmpeg missing | Install `ffmpeg` or set the path in Music config (the container ships `jellyfin-ffmpeg`) |
| Gateway shows disconnected | Check the bot token (SecretStore, not a config file) and the intents checklist above; live state: config page Health panel or `/discojelly-health` |
| Presence never appears | Confirm the user completed the presence link, the toggle is on, and a public artwork URL is set; check opt-out lists |
| Commands refused outside your server | Command scope must be `global` or the guild must be in the allowlist |
| Rate-limit replies (`retryAfter`) | Per-operation windows live under `RateLimits`; Discord REST fan-out is bounded by `DiscordApiMaxConcurrency` |
| Plugin won't load after update | Jellyfin must restart to load the new assembly; the zip's `manifest.json` `targetAbi` must match your Jellyfin major version |

<!-- Screenshots (placeholders until the public demo server):
![Dashboard config](docs/screenshots/dashboard-config.png)
![Presence in Discord](docs/screenshots/presence-discord.png)
![Onboarding review embed](docs/screenshots/onboarding-embed.png)
-->

## Development

### Prerequisites

- .NET SDK 10.0 (Jellyfin 12 targets `net10.0`)

```bash
# Install the SDK without sudo (no system pollution):
curl -sSL https://dot.net/v1/dotnet-install.sh | bash -s -- --channel 10.0
export PATH="$HOME/.dotnet:$PATH"   # session-scoped; add to your shell rc for permanence
dotnet --version                    # must print 10.0.x
```

`global.json` pins the SDK feature band with `rollForward: latestFeature`, so CI and local builds agree.

### Build & test

```bash
dotnet build DiscoJelly.sln -c Release   # warnings are errors
dotnet test  DiscoJelly.sln -c Release   # unit suite
python3 scripts/manifest.py --output dist/manifest.json
python3 scripts/package.py  --output dist   # → dist/DiscoJelly-<version>.zip
```

Live container suites: `scripts/container_*_test.py` (Docker required).

### Layout

```
DiscoJelly.sln
Directory.Build.props            # net10.0, Nullable, warnings-as-errors, version single-source
src/Jellyfin.Plugin.DiscoJelly/ # the plugin (Web/ = dashboard config page assets)
tests/DiscoJelly.Tests/         # xUnit
scripts/                         # manifest/package, check_version, changelog, README proof
docs/                           # architecture, install, setup guides, research findings
.github/workflows/              # build.yml (CI), release.yml (tags → draft release)
```

### Release process

`Directory.Build.props` `<Version>` is the single source of truth (assembly, manifest, and zip name derive from it). To release: bump `<Version>` in a PR, merge, then tag `vX.Y.Z` — `scripts/check_version.py` runs first in the release workflow and fails loudly if the tag disagrees with the props file. The draft release body is generated from issues closed since the previous tag (`scripts/changelog.py`), the manifest is schema-validated (`scripts/manifest.py --validate`), and the zip is byte-reproducible (fixed timestamps via `SOURCE_DATE_EPOCH`).

## License

[GPL-3.0](LICENSE) — chosen deliberately so code derived from Jellix and Jellycord (both GPL-3.0) can be reused directly. Attribution: [THIRD-PARTY-NOTICES.txt](THIRD-PARTY-NOTICES.txt).

## Project links

- Architecture: [docs/architecture.md](docs/architecture.md)
- Install (repository URL vs manual zip): [docs/install.md](docs/install.md)
- Discord app setup: [docs/discord-app-setup.md](docs/discord-app-setup.md)
- Voice natives: [docs/voice-natives.md](docs/voice-natives.md)
- Release notes: [docs/release-notes.md](docs/release-notes.md)
