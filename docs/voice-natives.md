# Voice natives & deployment (M4)

Voice in Discord.Net needs three **native** libraries at runtime. The plugin
cannot ship them (they are platform code); the Jellyfin host/container must
provide them. This document records what was verified on 2026-11-29 by
`tools/spike/voice_probe` (issue #39) on two targets.

## What Discord.Net actually P/Invokes

Resolved from the assembly metadata (`DllImport` strings in
`Discord.Net.WebSocket.dll` / `Discord.Net.Dave.dll`):

| DllImport name | Provides   | Debian trixie package | File on disk                |
| -------------- | ---------- | --------------------- | --------------------------- |
| `libsodium`    | encryption (voice UDP) | `libsodium23` | `/usr/lib/x86_64-linux-gnu/libsodium.so.23` |
| `opus`         | Opus codec | `libopus0` (preinstalled in jellyfin image) | `.../libopus.so.0` |
| `libdave`      | DAVE (end-to-end voice encryption, Discord-specific) | **not packaged in Debian** — fetch from [discord/libdave](https://github.com/discord/libdave) releases | `libdave.so.0` |

**The `.so` name matters.** .NET's default probing tries `libsodium`,
`libsodium.so`, `liblibsodium.so` — it does *not* probe versioned sonames.
Debian ships only the versioned file unless the `-dev` package is installed,
so a **symlink is required**:

```sh
ln -sf libsodium.so.23 /usr/lib/x86_64-linux-gnu/libsodium.so
ln -sf libopus.so.0    /usr/lib/x86_64-linux-gnu/libopus.so
```

## What was verified

Spike: `tools/spike/voice_probe` (Phase A — no credentials needed).

**A. Host (Debian 13, x86_64)** — `libsodium.so.23` and `libopus.so.0`
present; symlinks created under `tools/spike/voice_probe/native/` (no root).
Result: `sodium_init() = 0`, **25 Opus frames encoded** from a 440 Hz sine
(48 kHz/16-bit/mono), decode round-trip 960 samples/frame, peak |sample| =
3430 → **GO**.

**B. jellyfin/jellyfin:12 container (deployment target)** — same spike,
self-contained publish, inside the image after:

```sh
apt-get update && apt-get install -y libsodium23
ln -sf libsodium.so.23 /usr/lib/x86_64-linux-gnu/libsodium.so   # libopus ships as .so.0 → symlink too
ln -sf libopus.so.0    /usr/lib/x86_64-linux-gnu/libopus.so
```

Result: identical **GO** (natives load, Opus codec encodes/decodes).

The container image **does not ship libsodium** (`Installed: (none)`) — this
is a hard prerequisite for M4 music. It already ships `libopus0` and
**ffmpeg at `/usr/lib/jellyfin-ffmpeg/ffmpeg`** (not on `$PATH`; the
pipeline must probe that path).

## libdave (DAVE)

Both probe targets reported `libdave MISSING`. Non-DAVE voice works without
it; guilds/devices that negotiate DAVE need `libdave.so.0` loadable. Discord
ships it at <https://github.com/discord/libdave/releases>. When the library
is absent Discord.Net cannot start a DAVE handshake — the M4 bridge handles
that as a connection failure with a clear log line rather than a crash
(see issue #46 failure taxonomy).

## Container deployment snippet

Derived from the verified run above — the minimum for M4 voice + music:

```dockerfile
FROM jellyfin/jellyfin:12
RUN apt-get update && apt-get install -y --no-install-recommends \
        libsodium23 libopus0 \
    && ln -sf /usr/lib/x86_64-linux-gnu/libsodium.so.23 /usr/lib/x86_64-linux-gnu/libsodium.so \
    && ln -sf /usr/lib/x86_64-linux-gnu/libopus.so.0    /usr/lib/x86_64-linux-gnu/libopus.so \
    && rm -rf /var/lib/apt/lists/*
# optional, for DAVE-enabled guilds:
#   COPY libdave.so.0 /usr/lib/x86_64-linux-gnu/
```

## What the spike cannot prove without credentials

`DISCORD_BOT_TOKEN` + a real guild/voice channel are required for the
*audible* half (login → `ConnectAsync` → stream 5 s sine → leave). The
spike does that phase when `DISCORD_BOT_TOKEN`, `DISCORD_VOICE_GUILD_ID` and
`DISCORD_VOICE_CHANNEL_ID` are set:

```sh
DISCORD_BOT_TOKEN=... DISCORD_VOICE_GUILD_ID=... DISCORD_VOICE_CHANNEL_ID=... \
  LD_LIBRARY_PATH=$PWD/native dotnet run --project tools/spike/voice_probe
```

Without them it reports `[skip] ... live sine-in-channel phase SKIPPED`
and exits 0 (GO for natives). This is the standing credential ask (bot
token) — everything network-independent is verified.

## Re-run

```sh
cd tools/spike/voice_probe
mkdir -p native && ln -sf /usr/lib/x86_64-linux-gnu/libsodium.so.23 native/libsodium.so \
    && ln -sf /usr/lib/x86_64-linux-gnu/libopus.so.0 native/libopus.so
LD_LIBRARY_PATH=$PWD/native dotnet run
```

Exit 0 = GO.
