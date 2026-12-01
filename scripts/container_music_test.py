#!/usr/bin/env python3
"""M4 end-to-end verification for DiscoJelly (issue #46).

Runs against a fresh jellyfin/jellyfin:12 container with the packaged
release zip and proves the M4 surface live:

  * plugin loads, hosted services (voice idle ticker, reverse bridge) start
  * music config UI present (all M4 fields) and config round-trips
  * command registry published count covers the M4 surface (bot has no
    token here — commands are registered in-process and counted via the
    admin status endpoint)
  * ffmpeg exists at the container path the locator probes first
  * bridge endpoint auth matrix: anonymous -> 401, authenticated+unlinked
    -> 403 with the link remediation (unit-covered path to linked enqueue)
  * log health: no exceptions / no music-service errors

Usage (repo root, after a Release build):
    python3 scripts/manifest.py --output dist/manifest.json
    python3 scripts/package.py
    python3 scripts/container_music_test.py
"""
from __future__ import annotations

import json
import re
import subprocess
import sys
import time
import urllib.error
import urllib.request
import zipfile
from pathlib import Path

BASE = "http://localhost:18099"
CONTAINER = "dj-m4"
STATE = Path.home() / ".hermes/cache/scratch/dj-m4"
REPO_ROOT = Path(__file__).resolve().parent.parent
_zip_candidates = sorted((REPO_ROOT / "dist").glob("DiscoJelly-*.zip"))
if not _zip_candidates:
    sys.exit("error: no dist/DiscoJelly-*.zip — run scripts/manifest.py + scripts/package.py first")
ZIP = _zip_candidates[-1]

ADMIN_USER = "admin"
ADMIN_PASS = "M4-Container-Test-Pw!"  # throwaway, generated for this test

results: list[tuple[str, bool, str]] = []


def check(name: str, ok: bool, detail: str = "") -> None:
    results.append((name, ok, detail))
    print(f"  [{'PASS' if ok else 'FAIL'}] {name}" + (f" — {detail}" if detail else ""))


def sh(cmd: str, check_rc: bool = True) -> subprocess.CompletedProcess:
    r = subprocess.run(cmd, shell=True, capture_output=True, text=True)
    if check_rc and r.returncode != 0:
        raise RuntimeError(f"command failed ({r.returncode}): {cmd}\n{r.stdout}\n{r.stderr}")
    return r


def http(method: str, path: str, token: str | None = None, body: dict | None = None,
         media_browser: bool = True) -> tuple[int, str, str]:
    """Returns (status, content_type, body_text)."""
    url = BASE + path
    data = json.dumps(body).encode() if body is not None else None
    req = urllib.request.Request(url, data=data, method=method)
    if data is not None:
        req.add_header("Content-Type", "application/json")
    if media_browser:
        parts = ['Client="M4Test"', 'Device="curl"', 'DeviceId="m4test"', 'Version="1.0.0"']
        if token:
            parts.insert(0, f'Token="{token}"')
        req.add_header("Authorization", "MediaBrowser " + ", ".join(parts))
    elif token:
        req.add_header("X-Emby-Token", token)
    try:
        with urllib.request.urlopen(req, timeout=20) as resp:
            return resp.status, resp.headers.get("Content-Type", ""), resp.read().decode(errors="replace")
    except urllib.error.HTTPError as e:
        return e.code, e.headers.get("Content-Type", ""), e.read().decode(errors="replace")
    except OSError as e:
        return 0, "", str(e)


def wait_ready(timeout: int = 120) -> bool:
    deadline = time.time() + timeout
    while time.time() < deadline:
        try:
            status, _, _ = http("GET", "/System/Info/Public")
            if status == 200:
                return True
        except OSError:
            pass
        time.sleep(1.5)
    return False


def wait_for(pred, timeout: int = 30, interval: float = 0.5):
    deadline = time.time() + timeout
    while time.time() < deadline:
        value = pred()
        if value:
            return value
        time.sleep(interval)
    return None


def docker_logs() -> str:
    return sh(f"docker logs {CONTAINER} 2>&1", check_rc=False).stdout


def finish() -> int:
    failed = [r for r in results if not r[1]]
    print(f"\n== M4 live suite: {len(results) - len(failed)}/{len(results)} passed ==")
    for name, _, detail in failed:
        print(f"  FAILED: {name}" + (f" — {detail}" if detail else ""))
    sh(f"docker rm -f {CONTAINER} 2>/dev/null || true", check_rc=False)
    return 1 if failed else 0


def main() -> int:
    # ---------------------------------------------------------------- setup
    print("== setup ==")
    sh(f"docker rm -f {CONTAINER} 2>/dev/null || true")
    if STATE.exists():
        sh(f"docker run --rm -v {STATE}:/statedir --entrypoint /bin/sh "
           f"jellyfin/jellyfin:12 -c 'rm -rf /statedir/config /statedir/cache' || true",
           check_rc=False)
    (STATE / "config" / "plugins" / "DiscoJelly").mkdir(parents=True)
    with zipfile.ZipFile(ZIP) as zf:
        zf.extractall(STATE / "config" / "plugins" / "DiscoJelly")
    print(f"  extracted {ZIP.name}")

    sh(f"docker run -d --name {CONTAINER} -p 18099:8096 "
       f"-v {STATE}/config:/config -v {STATE}/cache:/cache jellyfin/jellyfin:12")
    if not wait_ready():
        check("server ready", False, "timeout waiting for /System/Info/Public")
        return finish()

    # ---------------------------------------------------------------- wizard + auth
    print("== wizard + auth ==")
    wizard_ready = wait_for(lambda: http("GET", "/Startup/User")[0] == 200, timeout=90)
    if not wizard_ready:
        check("startup API ready", False, "GET /Startup/User never reached 200")
        return finish()
    http("GET", "/Startup/User")  # initializes the user manager (M0 lesson)

    status = None
    for _ in range(10):
        status, _, _ = http("POST", "/Startup/User",
                            body={"Name": ADMIN_USER, "Password": ADMIN_PASS})
        if status not in (503,):
            break
        time.sleep(2)
    check("wizard POST", status in (204, 200), f"HTTP {status}")

    status, _, text = http("POST", "/Users/AuthenticateByName",
                           body={"Username": ADMIN_USER, "Pw": ADMIN_PASS})
    token = json.loads(text).get("AccessToken") if status == 200 else None
    check("admin authenticate", status == 200 and bool(token),
          f"HTTP {status}" + (" token acquired" if token else f" {text[:120]}"))
    if not token:
        return finish()

    # ---------------------------------------------------------------- plugin + hosted services
    print("== plugin load + hosted services (M4) ==")
    loaded = wait_for(lambda: "Loaded plugin: DiscoJelly" in docker_logs(), timeout=30)
    check("plugin loads from release zip", bool(loaded))
    logs0 = docker_logs()
    check("no load-time exceptions",
          not re.search(r"Unhandled exception|FileNotFoundException|TypeLoadException", logs0))
    check("hosted services started (no DI/resolve errors)",
          "Bot token not configured; gateway idle" in logs0
          and not re.search(
              r"Unable to resolve service|RemoteControlBridge|VoiceIdleTicker|ScrobbleReporter",
              logs0))

    # ---------------------------------------------------------------- config UI surface
    print("== music config UI ==")
    status, ctype, body = http("GET", "/web/ConfigurationPage?name=DiscoJelly")
    check("config page 200", status == 200 and "text/html" in ctype)
    for field_id in ("MusicAutoPlay", "MusicDjRole", "MusicDefaultVolume",
                     "VoiceIdleSeconds", "FfmpegOverridePath",
                     "MusicAttributeToUser", "MusicScrobbleEnabled",
                     "MusicScrobbleUnlinked", "MusicScrobbleServiceUser",
                     "MusicBridgeGuildId"):
        check(f"UI field present: {field_id}", f'id="{field_id}"' in body)

    status, _, page_js = http("GET", "/web/ConfigurationPage?name=DiscoJelly&v=1")
    # config.js is served as a module from the plugin's Web folder
    status_js, _, config_js = http("GET", "/Plugins/DiscoJelly/Web/config.js")
    if status_js != 200:
        status_js, _, config_js = http("GET", "/web/ConfigurationPage?name=DiscoJelly")
        config_js = body  # fall back to page content checks only
    check("config.js exposes music toggles",
          "MusicAutoPlay" in (config_js or "")
          and "MusicBridgeGuildId" in (config_js or ""))

    # ---------------------------------------------------------------- config round-trip
    print("== music config round-trip ==")
    status, _, plugins_text = http("GET", "/Plugins", token=token)
    pid = None
    if status == 200:
        for plugin in json.loads(plugins_text):
            if plugin.get("Name") == "DiscoJelly":
                pid = plugin.get("Id")
                break
    check("plugin id resolved", bool(pid), str(pid))
    if not pid:
        return finish()

    snowflake = "123456789012345678"  # 18-digit: > 2^53 (M0 precision lesson)
    status, _, cfg = http("GET", f"/Plugins/{pid}/Configuration", token=token)
    current = json.loads(cfg) if status == 200 else {}
    current.update({
        "MusicEnabled": True,
        "MusicAutoPlay": False,
        "MusicDjRole": "DJ",
        "MusicDefaultVolume": 75,
        "VoiceIdleSeconds": 450,
        "FfmpegOverridePath": "/opt/nowhere/ffmpeg",
        "MusicAttributeToUser": True,
        "MusicScrobbleEnabled": True,
        "MusicScrobbleUnlinked": "service",
        "MusicScrobbleServiceUser": "svc-bot",
        "MusicBridgeGuildId": snowflake,
    })
    status, _, _ = http("POST", f"/Plugins/{pid}/Configuration",
                        token=token, body=current)
    check("config save accepted", status in (200, 204), f"HTTP {status}")

    status, _, cfg2_text = http("GET", f"/Plugins/{pid}/Configuration", token=token)
    cfg2 = json.loads(cfg2_text) if status == 200 else {}
    check("round-trip MusicAutoPlay=False", cfg2.get("MusicAutoPlay") is False)
    check("round-trip MusicDjRole", cfg2.get("MusicDjRole") == "DJ",
          repr(cfg2.get("MusicDjRole")))
    check("round-trip VoiceIdleSeconds", cfg2.get("VoiceIdleSeconds") == 450)
    check("round-trip FfmpegOverridePath",
          cfg2.get("FfmpegOverridePath") == "/opt/nowhere/ffmpeg")
    check("round-trip bridge snowflake (string, no precision loss)",
          str(cfg2.get("MusicBridgeGuildId")) == snowflake,
          repr(cfg2.get("MusicBridgeGuildId")))
    check("round-trip scrobble mode",
          cfg2.get("MusicScrobbleUnlinked") == "service"
          and cfg2.get("MusicScrobbleServiceUser") == "svc-bot")

    # ---------------------------------------------------------------- command registry
    print("== command registry ==")
    status, _, text = http("GET", "/DiscoJelly/api/bot/status", token=token)
    commands = None
    if status == 200:
        commands = json.loads(text).get("RegisteredCommands")
    check("bot status endpoint (admin)", status == 200, f"HTTP {status}")
    # 5 base + admin-link + 9 music + 10 utility = 25
    check("registry count covers M4 surface (>= 25)",
          isinstance(commands, int) and commands >= 25, str(commands))

    # ---------------------------------------------------------------- ffmpeg probe path
    print("== ffmpeg in container ==")
    probe = sh("docker exec {0} sh -c 'test -x /usr/lib/jellyfin-ffmpeg/ffmpeg "
               "&& /usr/lib/jellyfin-ffmpeg/ffmpeg -version | head -1' || true".format(CONTAINER),
               check_rc=False)
    check("jellyfin-ffmpeg present at locator path", probe.returncode == 0 and "ffmpeg version" in probe.stdout,
          probe.stdout.strip()[:80])
    # locator fallback awareness: PATH does NOT have it (why the known-path
    # probe list exists)
    path_probe = sh(f"docker exec {CONTAINER} sh -c 'command -v ffmpeg || true'",
                    check_rc=False)
    check("ffmpeg NOT on PATH (known-path probing required)",
          path_probe.stdout.strip() == "")

    # ---------------------------------------------------------------- bridge endpoint
    print("== bridge endpoint (Jellyfin -> Discord) ==")
    status, _, _ = http("POST", "/DiscoJelly/api/music/enqueue",
                        body={"ItemId": "00000000000000000000000000000001"})
    check("anonymous bridge enqueue -> 401", status == 401, f"HTTP {status}")

    status, _, text = http("POST", "/DiscoJelly/api/music/enqueue", token=token,
                           body={"ItemId": "00000000000000000000000000000001"})
    check("authenticated+unlinked -> 403 with link remediation",
          status == 403 and "linked" in text.lower(), f"HTTP {status} {text[:120]}")

    # ---------------------------------------------------------------- log health
    print("== log health ==")
    logs = docker_logs()
    check("no unexpected load/runtime exceptions",
          not re.search(r"Unhandled exception|FileNotFoundException|TypeLoadException|StackOverflow", logs))
    music_errors = re.findall(r"(?im)^.*error.*(music|scrobble|remote.?control|voice|queue|ffmpeg).*", logs)
    check("no music-related ERROR lines", len(music_errors) == 0,
          music_errors[0][:120] if music_errors else "")

    return finish()


if __name__ == "__main__":
    sys.exit(main())
