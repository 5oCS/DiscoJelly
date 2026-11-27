# DiscoJelly

**Unified Discord integration for Jellyfin** — one plugin for music streaming in voice calls, Rich Presence, Discord SSO, gamification, account linking, onboarding, and administration.

[![build](https://github.com/5oCS/DiscoJelly/actions/workflows/build.yml/badge.svg)](https://github.com/5oCS/DiscoJelly/actions/workflows/build.yml)
![Jellyfin](https://img.shields.io/badge/Jellyfin-12.x-7289da?logo=jellyfin&logoColor=white)
![.NET](https://img.shields.io/badge/.NET-10.0-512bd4?logo=dotnet&logoColor=white)
[![License: GPL-3.0](https://img.shields.io/badge/License-GPL--3.0-blue.svg)](LICENSE)

> **Status: pre-alpha (M0 scaffold).** Every feature below is planned and tracked as a GitHub issue; nothing works end-to-end yet. See the [epic](https://github.com/5oCS/DiscoJelly/issues/1) for the full plan.

## Feature matrix

| # | Feature | Milestone | Status | Issue |
|---|---------|-----------|--------|-------|
| 1 | Discord bot for music streaming in voice calls | M4 | planned | [#6](https://github.com/5oCS/DiscoJelly/issues/6) |
| 2 | Discord Rich Presence (what's playing, per-user privacy) | M3 | planned | [#5](https://github.com/5oCS/DiscoJelly/issues/5) |
| 3 | Discord SSO login (OAuth2 + PKCE, role-based access) | M2 | planned | [#4](https://github.com/5oCS/DiscoJelly/issues/4) |
| 4 | Leaderboards & achievements | M5 | planned | [#7](https://github.com/5oCS/DiscoJelly/issues/7) |
| 5 | User account management & Discord account linking | M6 | planned | [#8](https://github.com/5oCS/DiscoJelly/issues/8) |
| 6 | User onboarding | M6 | planned | [#8](https://github.com/5oCS/DiscoJelly/issues/8) |
| 7 | Administration & monitoring | M6 | planned | [#8](https://github.com/5oCS/DiscoJelly/issues/8) |
| 8 | Release pipeline (installable zip + manifest) | M7 | planned | [#9](https://github.com/5oCS/DiscoJelly/issues/9) |

Milestones: **M0** scaffold [#2](https://github.com/5oCS/DiscoJelly/issues/2) · **M1** bot core [#3](https://github.com/5oCS/DiscoJelly/issues/3) · **M2** SSO [#4](https://github.com/5oCS/DiscoJelly/issues/4) · **M3** presence [#5](https://github.com/5oCS/DiscoJelly/issues/5) · **M4** music/voice [#6](https://github.com/5oCS/DiscoJelly/issues/6) · **M5** gamification [#7](https://github.com/5oCS/DiscoJelly/issues/7) · **M6** accounts/onboarding/admin [#8](https://github.com/5oCS/DiscoJelly/issues/8) · **M7** release [#9](https://github.com/5oCS/DiscoJelly/issues/9)

## Design constraints

- **One plugin, not four.** Everything ships in `Jellyfin.Plugin.DiscoJelly`; features are gated by configuration toggles (see the config page's collapsible sections).
- **Rich Presence uses the undocumented headless-sessions API** — a bot token cannot set a user's presence. Validated by a go/no-go spike first (M3.1).
- **Music runs in-process**: Jellyfin audio → ffmpeg → Opus → Discord voice, via Discord.Net's voice stack.
- **SSO is clean-room** — `EvanTrow/Jellyfin-Discord-Auth` has no license, so we implement from Discord's OAuth2 docs and copy no code.
- **Secrets never touch config files** — the bot token and client secret live in an AES-GCM SecretStore (M1.1).
- **Gamification/onboarding/admin designs derive from Jellix (GPL-3.0)**, which our GPL-3.0 license permits. See [THIRD-PARTY-NOTICES.txt](THIRD-PARTY-NOTICES.txt).

Architecture details: [docs/architecture.md](docs/architecture.md).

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
