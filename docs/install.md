# Installing DiscoJelly

DiscoJelly ships as a **Jellyfin plugin zip** — `DiscoJelly-<version>.zip`
plus a sibling `manifest.json`, published on every `vX.Y.Z` tag by the
release workflow.

## Quick install (manual zip — primary path)

1. Download `DiscoJelly-<version>.zip` from the
   [Releases page](https://github.com/5oCS/DiscoJelly/releases/latest)
   (the repo is private — you need GitHub access to the release, see
   *Catalog caveat* below).
2. Jellyfin Dashboard → **Plugins → (+)** → *Manual* → select the zip →
   upload.
3. When Jellyfin prompts, **restart the server** (plugins load their
   assembly at startup).
4. Open **Dashboard → Plugins → DiscoJelly** and configure the Bot token
   and Discord application first ([discord-app-setup.md](discord-app-setup.md)).

## Requirements

- **Jellyfin 12.x** — `manifest.json` sets `targetAbi` to the major version
  the zip was built against; a mismatched plugin will not load.
- **.NET 10 runtime** is part of the Jellyfin 12 server — nothing extra.
- **ffmpeg + libopus + libsodium** for the music module — see
  [voice-natives.md](voice-natives.md); everything else works without them.
- A **Discord application** (one does bot + SSO + presence).

## What's in the zip

| Path | Purpose |
|---|---|
| `Jellyfin.Plugin.DiscoJelly.dll` (+ deps) | the plugin assembly and shipped dependencies |
| `manifest.json` | Jellyfin catalog manifest (id, version, targetAbi, changelog) |
| `LICENSE` | GPL-3.0 |
| `THIRD-PARTY-NOTICES.txt` | attribution for shipped/derived components |
| `README.md` | usage, command reference, troubleshooting |

The packaging script asserts all five are present (`scripts/package.py`);
Jellyfin reads `manifest.json` from the plugin directory after upload.

## Catalog caveat (honest answer for a private repository)

The plugin is **not published to the public Jellyfin catalog**:

- A catalog URL like
  `https://<host>/Plugins/DiscoJelly/manifest.json` must be reachable by
  the Jellyfin server that installs from it — and for a **private GitHub
  repository**, unauthenticated `releases/latest` API calls and raw asset
  URLs return **404/401**. Jellyfin's catalog installer will therefore fail
  until either:
  - the repository (or at least the releases) is made public, **or**
  - the operator serves the zip+manifest from their own web server (any
    static host works: nginx, S3, a `file://`-free internal URL), pointing
    the catalog URL at it.
- For this reason the **manual zip upload above is the supported path**,
  and the release workflow attaches both `DiscoJelly-<version>.zip` and
  `manifest.json` to every GitHub release so they can be re-hosted anywhere.

When/if the repo goes public, no code change is needed: the same release
assets work as a catalog directly.

## Updating

1. Download the new zip from Releases (or point your self-hosted catalog
   at the new manifest).
2. Dashboard → Plugins → (+) → upload over the existing install → restart.
3. Config and the SQLite database survive updates — schema migrations run
   automatically at startup (`Data/Migrations/*.sql`, versioned).

## Uninstall

Dashboard → Plugins → DiscoJelly → **Uninstall**, then restart. To also
remove all data, delete the plugin data directory (config + SQLite DB) —
this removes account links, audit history, and gamification stats.

## Verifying an artifact

`scripts/validate_artifact.sh <zip> <manifest.json>` performs the
structural checks a broken release would trip (see issue #63): zip layout,
assembly present, manifest schema/version/ABI agreement with the zip
name, and the LICENSE/README/notices files Jellyfin and humans rely on.
The v0.1.0 release was validated with it.
