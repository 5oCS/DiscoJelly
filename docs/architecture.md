# DiscoJelly architecture

One Jellyfin plugin, six feature domains, eight milestones. This document is
the orientation map: what lives where, why the shape is what it is, and which
issue owns each piece.

## Module table

| Folder / component | Milestone | Owning issue | Purpose |
|---|---|---|---|
| `src/Jellyfin.Plugin.DiscoJelly/Plugin.cs` | M0 | [#12](https://github.com/5oCS/DiscoJelly/issues/12) | Plugin identity (GUID `08c29809-f890-463d-8f6b-bcfc6a8216b3`), config page registration |
| `src/.../PluginServiceRegistrator.cs` | M0 | [#12](https://github.com/5oCS/DiscoJelly/issues/12) | DI registrations (grows each milestone) |
| `src/.../Configuration/` | M0 | [#13](https://github.com/5oCS/DiscoJelly/issues/13) | `PluginConfiguration` — feature toggles only, never secrets |
| `src/.../Web/` | M0 | [#13](https://github.com/5oCS/DiscoJelly/issues/13) | Dashboard config page (HTML + ES-module controller) |
| `src/.../Secrets/` (planned) | M1 | [#17](https://github.com/5oCS/DiscoJelly/issues/17) | AES-GCM encrypted SecretStore |
| `src/.../Bot/` (planned) | M1 | [#19](https://github.com/5oCS/DiscoJelly/issues/19) | `DiscordBotService` gateway lifecycle, backoff |
| `src/.../Commands/` (planned) | M1 | [#20](https://github.com/5oCS/DiscoJelly/issues/20) | Slash-command registry, guild allowlist |
| `src/.../Sso/` (planned) | M2 | [#23](https://github.com/5oCS/DiscoJelly/issues/23)–[#30](https://github.com/5oCS/DiscoJelly/issues/30) | OAuth2 + PKCE, `DiscordAuthenticationProvider`, role sync |
| `src/.../Presence/` (planned) | M3 | [#31](https://github.com/5oCS/DiscoJelly/issues/31)–[#38](https://github.com/5oCS/DiscoJelly/issues/38) | `PlaybackTracker` → `PresenceMapper` → `HeadlessSessionSink` |
| `src/.../Voice/` + `Music/` (planned) | M4 | [#39](https://github.com/5oCS/DiscoJelly/issues/39)–[#46](https://github.com/5oCS/DiscoJelly/issues/46) | `VoiceConnectionManager`, ffmpeg→Opus pipeline, `QueueService` |
| `src/.../Gamification/` (planned) | M5 | [#47](https://github.com/5oCS/DiscoJelly/issues/47)–[#53](https://github.com/5oCS/DiscoJelly/issues/53) | SQLite storage, achievements, leaderboards, `/account` pages |
| `src/.../Accounts/` (planned) | M6 | [#54](https://github.com/5oCS/DiscoJelly/issues/54)–[#60](https://github.com/5oCS/DiscoJelly/issues/60) | Account linking, onboarding state machine, audit log, rate limiting |
| `scripts/` | M0/M7 | [#16](https://github.com/5oCS/DiscoJelly/issues/16), [#62](https://github.com/5oCS/DiscoJelly/issues/62) | `manifest.py` (catalog JSON), `package.py` (zip) |
| `.github/workflows/build.yml` | M0 | [#15](https://github.com/5oCS/DiscoJelly/issues/15) | CI: restore/build/test on push + PR |
| `.github/workflows/release.yml` | M0/M7 | [#16](https://github.com/5oCS/DiscoJelly/issues/16), [#63](https://github.com/5oCS/DiscoJelly/issues/63) | Tag → draft release with zip + manifest |
| `docs/research/` | M2/M3 | [#23](https://github.com/5oCS/DiscoJelly/issues/23), [#31](https://github.com/5oCS/DiscoJelly/issues/31) | Findings land here as spikes complete |

## Data-flow summary

```
                         ┌──────────────── Jellyfin server ────────────────┐
                         │                                                │
  playback events ──────►│ PlaybackTracker (M3)                            │
                         │   │ PresenceDecision + PrivacyFilter            │
                         │   ▼                                             │
                         │ PresenceMapper ──► HeadlessSessionSink ──────────┼──► Discord
                         │                        (undocumented            │    headless
                         │                         sessions API)           │    sessions
                         │                                                │
  voice commands ───────►│ CommandRegistry (M1) ──► QueueService (M4)       │
                         │   guild allowlist        │                      │
                         │                          ▼                      │
                         │              ffmpeg (Jellyfin-shipped)          │
                         │              Jellyfin stream → 48kHz PCM → Opus  │
                         │                          │                      │
                         │                          ▼                      │
                         │              VoiceConnectionManager (M4) ────────┼──► Discord
                         │                                                 │    voice
  browser login ────────►│ DiscordAuthenticationProvider (M2)               │
                         │   OAuth2+PKCE ← Discord OAuth                   │
                         │   RoleSync: Discord roles → admin/libraries      │
                         │                                                │
  dashboard UI ─────────►│ config page (M0) ──► PluginConfiguration (XML)   │
                         │                 └──► SecretStore (AES-GCM, M1)  │
                         │                                                │
  playback time ────────►│ TrackingService (M5) ──► SQLite (WAL)           │
                         │   ├─ AchievementService                          │
                         │   └─ LeaderboardService ──► /account /leaderboard│
                         │                                                │
  discord events ───────►│ AccountLinkService (M6) ◄── AuditLog (redaction)│
                         │ OnboardingService  OperationRateLimiter         │
                         └────────────────────────────────────────────────┘
```

## Key design decisions

1. **Presence needs headless sessions.** A Discord *bot* token cannot set a
   *user's* presence. Jellycord's undocumented headless-sessions API is the
   only path — hence M3.1 is a **go/no-go spike** before any presence code is
   written. If the spike fails, presence degrades to "bot posts now-playing
   messages" and the rest of M3 is descoped.

2. **SSO is clean-room.** `EvanTrow/Jellyfin-Discord-Auth` ships no license
   (all rights reserved). We study *what* it does (behavioral spec, M2.1) and
   implement *how* from Discord's official OAuth2 docs. Zero lines copied.

3. **In-process music, not an external bot.** Discord.Net's voice stack
   (`IAudioClient` → `CreatePCMStream`) plus ffmpeg (already shipped inside
   Jellyfin) means no second process to deploy. Voice natives get a spike
   first (M4.1) because DAVE/encryption details vary by Discord release.

4. **Feature toggles in config, secrets in SecretStore.** `PluginConfiguration`
   is XML-serialized by Jellyfin and can leak through support bundles; tokens
   live in an AES-GCM file (M1.1) referenced only by a `BotTokenConfigured`
   flag. Enforced by the `Configuration_ContainsNoSecretValuedProperties` test.

5. **GPL-3.0 end to end.** Jellix (feature donor for M5/M6) and Jellycord
   (presence research) are GPL-3.0; Discord.Net and the music-bot design are
   MIT. GPL-3.0 permits all of these; the unlicensed SSO repo is referenced
   only behaviorally.

6. **Warnings are errors, tests gate every PR.** `Directory.Build.props`
   centralizes `net10.0`, `Nullable=enable`, `TreatWarningsAsErrors`, and the
   version (`0.0.1`) that release packaging reads — one source of truth.

## Reference & license analysis

| Reference | License | What we take | How |
|---|---|---|---|
| [DasEric/Jellix-for-Jellyfin](https://github.com/DasEric/Jellix-for-Jellyfin) | GPL-3.0 | Leaderboards, achievements, account management, onboarding, admin/monitoring designs | Direct reuse permitted (same license) |
| [hecker-01/jellycord](https://github.com/hecker-01/jellycord) | GPL-3.0 | Presence pipeline design, headless-sessions API knowledge | Direct reuse permitted |
| [manuel-rw/jellyfin-discord-music-bot](https://github.com/manuel-rw/jellyfin-discord-music-bot) | MIT | Command set, queue semantics, transcode pipeline design | Design port; permissive |
| [EvanTrow/Jellyfin-Discord-Auth](https://github.com/EvanTrow/Jellyfin-Discord-Auth) | **None** (all rights reserved) | Behavioral spec only (what SSO must do) | **Clean-room**: no code copied; implementation from Discord OAuth2 docs |
| [jellyfin/jellyfin-plugin-template](https://github.com/jellyfin/jellyfin-plugin-template) | GPL-3.0 | Plugin scaffolding conventions | Direct reuse permitted |
| [jellyfin/jellyfin-plugin-webhook](https://github.com/jellyfin/jellyfin-plugin-webhook) | GPL-3.0 | Config-page + controller (`data-controller`) pattern | Direct reuse permitted |

## Related documents

- [docs/research/README.md](research/README.md) — spike findings (M2.2, M3.1, M4.1)
- [Epic #1](https://github.com/5oCS/DiscoJelly/issues/1) — the full milestone plan
- [THIRD-PARTY-NOTICES.txt](../THIRD-PARTY-NOTICES.txt) — attribution ledger
