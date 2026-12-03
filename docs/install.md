# Installing DiscoJelly

DiscoJelly ships as a **Jellyfin plugin zip** — `DiscoJelly-<version>.zip`
plus two JSON sidecars, published on every `vX.Y.Z` tag by the release
workflow:

| File | What it is |
|---|---|
| `repository.json` | **repository catalog** — paste this URL into Dashboard → Plugins → Repositories |
| `manifest.json` | **plugin descriptor** for one installed plugin (id, version, targetAbi, changelog) — *not* a repository catalog |

## Install via repository URL (catalog — recommended)

1. Dashboard → **Plugins → Repositories → Add Repository**
   - **Name:** `DiscoJelly Repository`
   - **URL** (always latest release):
     `https://github.com/5oCS/DiscoJelly/releases/latest/download/repository.json`
   - or pin a version:
     `https://github.com/5oCS/DiscoJelly/releases/download/v0.1.3/repository.json`
2. Dashboard → **Plugins → Catalog** → *DiscoJelly* → **Install**.
3. When Jellyfin prompts, **restart the server**.
4. Open **Dashboard → Plugins → DiscoJelly** and configure the Bot token
   and Discord application first ([discord-app-setup.md](discord-app-setup.md)).

### What `repository.json` is (and what it isn't)

`repository.json` is a JSON **array** — the schema Jellyfin's
`GET /Packages` endpoint fetches from your repository URL:

```json
[{
  "guid": "<plugin id>",
  "name": "DiscoJelly",
  "versions": [{
    "version": "0.1.3.0",
    "targetAbi": "12.0.0.0",
    "sourceUrl": ".../DiscoJelly-0.1.3.zip",
    "checksum": "<MD5 of the zip>",
    "timestamp": "..."
  }]
}]
```

The Jellyfin server downloads `sourceUrl`, verifies the **MD5 checksum**
server-side, and extracts into `plugins/DiscoJelly_<version>/`.

The `manifest.json` inside the zip (and attached to the release) is a
**different file**: a per-plugin descriptor used by the manual-upload
path and build tooling. Pasting *its* URL into Repositories yields an
empty catalog — that is the bug fixed in issue #91.

`scripts/make_repo_catalog.py` generates `repository.json` from the
release zip (wired into the release workflow), and
`scripts/validate_release_install.py --repository-url <url>` drives this
whole flow against a clean Jellyfin 12 container as a test.

## Quick install (manual zip)

1. Download `DiscoJelly-<version>.zip` from the
   [Releases page](https://github.com/5oCS/DiscoJelly/releases/latest).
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
| `manifest.json` | plugin descriptor (id, version, targetAbi, changelog) — *not* a repository catalog |
| `LICENSE` | GPL-3.0 |
| `THIRD-PARTY-NOTICES.txt` | attribution for shipped/derived components |
| `README.md` | usage, command reference, troubleshooting |

The packaging script asserts all five are present (`scripts/package.py`);
Jellyfin reads `manifest.json` from the plugin directory after upload.

## Private forks (why the URLs above work unauthenticated)

The repository is **public**, so the Jellyfin server can fetch
`repository.json` and the release zip without credentials — that is what
makes the repository flow work at all. If you fork DiscoJelly
**privately**, GitHub release-download URLs return 404 to unauthenticated
clients and the catalog flow breaks: serve `repository.json` + the zip
from your own static host (nginx, S3, …) instead, with `sourceUrl`
pointing at your copy, and add *that* URL as the repository. No plugin
code changes are involved — only where the two JSON/zip files are
hosted.

## Updating

1. **Repository URL (recommended):** your repository already points at
   `releases/latest/download/repository.json`, so the Catalog shows the
   new version automatically — Install it and restart.
2. **Manual zip:** download the new zip from Releases, Dashboard →
   Plugins → (+) → upload over the existing install → restart.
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
The v0.1.3 release was validated with it.
