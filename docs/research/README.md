# Research findings

This directory collects go/no-go spike results and integration research that
de-risks the later milestones. Each file is written by the issue that owns the
spike and linked back from it.

| File | Spike issue | Status | Question answered |
|---|---|---|---|
| *(planned)* `presence-headless-sessions.md` | [#31 — M3.1](https://github.com/5oCS/DiscoJelly/issues/31) | pending | Can the undocumented headless-sessions API set a user's Rich Presence? **(go/no-go for M3)** |
| *(planned)* `oauth2-discord-sso.md` | [#23 — M2.1](https://github.com/5oCS/DiscoJelly/issues/23) | pending | Exact Discord OAuth2 scopes, PKCE flow, and role-fetch endpoints |
| *(planned)* `discord-voice-natives.md` | [#39 — M4.1](https://github.com/5oCS/DiscoJelly/issues/39) | pending | Discord.Net voice + DAVE compatibility; ffmpeg→Opus framing |

## Standing facts (verified during planning, 2026-11-27)

- **A Discord bot token cannot set a user's presence.** Presence is per-user;
  the bot can only act on behalf of an authorized user session. This is why
  M3.1 exists as a spike before any presence code is written (source:
  jellycord `docs/research.md`).
- **Discord.Net has full voice support**: `IAudioClient`, `CreatePCMStream`,
  `AudioOutStream`, ffmpeg→Opus pipeline, DAVE (docs on `dev` branch,
  `docs/guides/voice/sending-voice.md`).
- **Jellyfin 12 ships ffmpeg**, so the music pipeline needs no external
  binary: Jellyfin stream → ffmpeg → 48 kHz PCM → Opus → Discord voice.
- **`EvanTrow/Jellyfin-Discord-Auth` has no LICENSE file.** Behavioral
  reference only; SSO is implemented clean-room from Discord's OAuth2 docs.
- **Jellyfin serves any registered `PluginPageInfo`** at
  `/web/ConfigurationPage?name=<Name>` with MIME type derived from the
  embedded resource path, and the dashboard loads `data-controller`
  references as ES modules — which is how `Web/config.js` runs.
