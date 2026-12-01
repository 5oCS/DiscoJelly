#!/usr/bin/env python3
"""End-to-end smoke test for DiscoJelly against a fresh Jellyfin container.

Verifies, against jellyfin/jellyfin:12 with the packaged release zip:

  * plugin loads, config page + config.js serve with correct MIME
  * bot status API auth matrix (401 anonymous / 200 admin / 403 non-admin)
  * token lifecycle: set -> live gateway backoff loop -> value absent from
    logs -> clear -> Stopped
  * M0 regressions: config round-trip (incl. 19-digit guild snowflake as
    string), restart persistence, re-auth after restart
  * log health: no unexpected error lines, no secrets in logs

Usage (from the repo root, after a Release build):
    python3 scripts/manifest.py --output dist/manifest.json
    python3 scripts/package.py
    python3 scripts/container_smoke_test.py

Requires: docker with jellyfin/jellyfin:12 available, python3.
Teardown: the container is removed on exit (also on failure).
"""
from __future__ import annotations

import json
import re
import shutil
import subprocess
import sys
import time
import urllib.error
import urllib.request
import zipfile
from pathlib import Path

BASE = "http://localhost:18098"
CONTAINER = "dj-m1"
STATE = Path.home() / ".hermes/cache/scratch/dj-m1"
REPO_ROOT = Path(__file__).resolve().parent.parent
_zip_candidates = sorted((REPO_ROOT / "dist").glob("DiscoJelly-*.zip"))
if not _zip_candidates:
    sys.exit("error: no dist/DiscoJelly-*.zip — run scripts/manifest.py "
             "--output dist/manifest.json and scripts/package.py first")
ZIP = _zip_candidates[-1]
FAKE_TOKEN = "FAKE-TOKEN-LEAK-CHECK-987654321"

ADMIN_USER = "admin"
ADMIN_PASS = "M1-Container-Test-Pw!" # throwaway, generated for this test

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
    # Jellyfin 12 requires the MediaBrowser Authorization header even for
    # unauthenticated calls (request.App comes from header context — M0
    # lesson); Token is only present when we have one.
    if media_browser:
        parts = ['Client="M1Test"', 'Device="curl"', 'DeviceId="m1test"', 'Version="1.0.0"']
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
        # Connection resets happen while the server is still initializing.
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


def main() -> int:
    # ---------------------------------------------------------------- setup
    print("== setup ==")
    sh(f"docker rm -f {CONTAINER} 2>/dev/null || true")
    if STATE.exists():
        # Container runs as root; its files outlive the container and are
        # not deletable by the host user (M0 lesson) — wipe via a root
        # container instead.
        sh(f"docker run --rm -v {STATE}:/statedir --entrypoint /bin/sh "
           f"jellyfin/jellyfin:12 -c 'rm -rf /statedir/config /statedir/cache' || true",
           check_rc=False)
    (STATE / "config" / "plugins" / "DiscoJelly").mkdir(parents=True)
    with zipfile.ZipFile(ZIP) as zf:
        zf.extractall(STATE / "config" / "plugins" / "DiscoJelly")
    print(f"  extracted {ZIP.name} ({len(list((STATE / 'config' / 'plugins' / 'DiscoJelly').iterdir()))} files)")

    sh(f"docker run -d --name {CONTAINER} -p 18098:8096 "
       f"-v {STATE}/config:/config -v {STATE}/cache:/cache jellyfin/jellyfin:12")
    if not wait_ready():
        check("server ready", False, "timeout waiting for /System/Info/Public")
        return finish()

    # ---------------------------------------------------------------- wizard + auth
    print("== wizard + auth ==")

    # /System/Info/Public answers before startup finishes (503s on wizard
    # routes) — wait until the startup API itself is live.
    wizard_ready = wait_for(lambda: http("GET", "/Startup/User")[0] == 200, timeout=90)
    if not wizard_ready:
        check("startup API ready", False, "GET /Startup/User never reached 200")
        return finish()
    http("GET", "/Startup/User")  # initializes the user manager (M0 lesson)

    status = None
    for _ in range(10):  # 503 retry while the last subsystems come up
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

    # ---------------------------------------------------------------- plugin load
    print("== plugin load (regression) ==")
    loaded = wait_for(lambda: "Loaded plugin: DiscoJelly" in docker_logs(), timeout=30)
    check("plugin loads from release zip", bool(loaded))
    logs0 = docker_logs()
    check("hosted bot service started (no crash)",
          "Bot token not configured; gateway idle" in logs0
          and not re.search(r"Unhandled exception|FileNotFoundException|TypeLoadException",
                            logs0))

    # ---------------------------------------------------------------- web surface
    print("== web surface (M0 regression) ==")
    status, ctype, body = http("GET", "/web/ConfigurationPage?name=DiscoJelly")
    check("config page 200 text/html",
          status == 200 and "text/html" in ctype and "DiscoJelly" in body,
          f"HTTP {status} {ctype}")

    js_url = None
    for candidate in ("/web/ConfigurationPage?name=DiscoJelly.js",
                      "/web/ConfigurationPage?name=DiscoJelly&file=config.js"):
        status, ctype, _ = http("GET", candidate)
        if status == 200 and "javascript" in ctype:
            js_url = candidate
            break
    check("config.js 200 application/javascript", bool(js_url), js_url or "no URL form worked")

    # ---------------------------------------------------------------- status API auth matrix
    print("== status API auth matrix (#21) ==")
    status, _, _ = http("GET", "/DiscoJelly/api/bot/status")
    check("unauthenticated -> 401", status == 401, f"HTTP {status}")

    status, _, text = http("GET", "/DiscoJelly/api/bot/status", token=token)
    try:
        admin_status = json.loads(text)
    except json.JSONDecodeError:
        admin_status = {}
    check("admin -> 200 with status shape",
          status == 200 and set(admin_status) >= {"State", "LatencyMs", "GuildCount", "RegisteredCommands"},
          f"HTTP {status} {text[:160]}")
    check("state is Stopped before token set", admin_status.get("State") == "Stopped",
          str(admin_status.get("State")))
    # M1 shipped 6 placeholders; M2-M6 registered the real command set —
    # assert the floor, not the M1-era exact count.
    check("commands registered (>= M1's 6)",
          (admin_status.get("RegisteredCommands") or 0) >= 6,
          str(admin_status.get("RegisteredCommands")))

    # ---------------------------------------------------------------- token lifecycle
    print("== token lifecycle (#19/#21) ==")
    status, _, text = http("POST", "/DiscoJelly/api/bot/token",
                           token=token, body={"value": FAKE_TOKEN})
    check("POST token -> configured true",
          status == 200 and json.loads(text).get("Configured") is True, f"HTTP {status} {text[:80]}")

    status, _, text = http("GET", "/DiscoJelly/api/bot/token", token=token)
    check("GET token -> configured true (never echoes value)",
          status == 200 and json.loads(text).get("Configured") is True and FAKE_TOKEN not in text,
          f"HTTP {status} {text[:80]}")

    # The loop should now attempt a real Discord login with the fake token.
    def attempt_seen():
        s = http("GET", "/DiscoJelly/api/bot/status", token=token)[2]
        try:
            state = json.loads(s)["State"]
        except Exception:
            return None
        return state if state in ("Connecting", "Reconnecting", "Connected") else None

    state = wait_for(attempt_seen, timeout=25)
    check("bot leaves Stopped after token set (live backoff loop)", bool(state), f"state={state}")

    time.sleep(3)
    logs = docker_logs()
    check("fake token NEVER appears in container logs", FAKE_TOKEN not in logs)
    check("gateway retry logged", "Gateway attempt failed" in logs or "attempt" in logs.lower())

    status, _, text = http("DELETE", "/DiscoJelly/api/bot/token", token=token)
    check("DELETE token -> configured false",
          status == 200 and json.loads(text).get("Configured") is False, f"HTTP {status} {text[:80]}")

    def stopped():
        s = http("GET", "/DiscoJelly/api/bot/status", token=token)[2]
        try:
            return json.loads(s)["State"] == "Stopped"
        except Exception:
            return False

    check("state returns to Stopped after token clear", bool(wait_for(stopped, timeout=20)))

    # ---------------------------------------------------------------- non-admin 403
    print("== non-admin 403 (#21) ==")
    # NOTE: the create-user route is POST /Users/New. A bare POST /Users
    # hits the update-current-user path and would RENAME the admin (found
    # the hard way — same user Id, name overwritten).
    status, _, text = http("POST", "/Users/New", token=token, body={
        "Name": "guest",
        "Password": "GuestPw123!",
    })
    check("create guest user", status in (200, 204), f"HTTP {status} {text[:200]}")

    status, _, text = http("POST", "/Users/AuthenticateByName",
                           body={"Username": "guest", "Pw": "GuestPw123!"})
    guest_token = json.loads(text).get("AccessToken") if status == 200 else None
    if guest_token is None:
        print(f"  (guest auth failed: HTTP {status} {text[:150]})")
    if guest_token:
        status, _, _ = http("GET", "/DiscoJelly/api/bot/status", token=guest_token)
        check("non-admin -> 403", status == 403, f"HTTP {status}")
    else:
        check("non-admin -> 403", False, "could not authenticate guest user")

    # ---------------------------------------------------------------- config round-trip (M0 regression)
    print("== config round-trip regression (#13) ==")
    status, _, text = http("GET", "/Plugins", token=token)
    plugins = json.loads(text)
    plugin = next((p for p in plugins
                   if p.get("Name") == "DiscoJelly" or p.get("name") == "DiscoJelly"), None)
    check("plugin listed in /Plugins", plugin is not None)
    if plugin:
        pid = plugin.get("Id") or plugin.get("id")
        payload = {"MusicEnabled": True, "SsoEnabled": False, "PresenceEnabled": True,
                   "GamificationEnabled": False, "AccountsEnabled": False,
                   "BotTokenConfigured": False, "ApplicationId": "",
                   "GuildAllowlist": ["12345678901234567890"], "CommandScope": 0,
                   "ConfigVersion": 1}
        status, _, _ = http("POST", f"/Plugins/{pid}/Configuration",
                            token=token, body=payload)
        check("config POST", status in (204, 200), f"HTTP {status}")
        status, _, text = http("GET", f"/Plugins/{pid}/Configuration", token=token)
        cfg = json.loads(text) if status == 200 else {}
        check("config GET reflects save (MusicEnabled + snowflake ID intact)",
              cfg.get("MusicEnabled") is True
              and cfg.get("GuildAllowlist") == ["12345678901234567890"],
              f"HTTP {status} allowlist={cfg.get('GuildAllowlist')}")

    # ---------------------------------------------------------------- restart persistence
    print("== restart persistence ==")
    sh(f"docker restart {CONTAINER}")
    if not wait_ready(timeout=90):
        check("server ready after restart", False)
        return finish()
    wait_for(lambda: http("GET", "/Startup/User")[0] == 200, timeout=90)
    wait_for(lambda: docker_logs().count("Loaded plugin: DiscoJelly") >= 2, timeout=30)
    token2 = None
    for attempt in range(15):  # startup race: 503s while subsystems come up
        status, _, text = http("POST", "/Users/AuthenticateByName",
                               body={"Username": ADMIN_USER, "Pw": ADMIN_PASS})
        if status == 200:
            token2 = json.loads(text).get("AccessToken")
            break
        print(f"  (re-auth attempt {attempt + 1}: HTTP {status} {text[:100]})")
        time.sleep(3)
    check("re-auth after restart", bool(token2))
    if token2:
        status, _, text = http("GET", "/DiscoJelly/api/bot/status", token=token2)
        check("status alive after restart",
              status == 200 and (json.loads(text).get("RegisteredCommands") or 0) >= 6,
              f"HTTP {status} {text[:120]}")
        # token was cleared pre-restart -> must stay Stopped
        check("stays Stopped after restart (no token)",
              json.loads(text).get("State") == "Stopped", json.loads(text).get("State"))

    # ---------------------------------------------------------------- log health
    print("== log health ==")
    logs = docker_logs()
    error_lines = [ln for ln in logs.splitlines()
                   if re.search(r"\b(error|exception|fatal)\b", ln, re.I)
                   and "Gateway attempt failed" not in ln
                   and FAKE_TOKEN not in ln]
    # Discord auth rejections for the fake token are expected; classify them.
    expected = [ln for ln in error_lines if "401" in ln or "unauthorized" in ln.lower()
                or "Invalid" in ln or "login" in ln.lower()]
    unexpected = [ln for ln in error_lines if ln not in expected]
    check("no unexpected error lines in logs", not unexpected,
          f"{len(unexpected)} unexpected" + (f"; first: {unexpected[0][:160]}" if unexpected else ""))
    check("admin password never logged", ADMIN_PASS not in logs)

    return finish()


def finish() -> int:
    print("\n== summary ==")
    failed = [name for name, ok, _ in results if not ok]
    print(f"  {len(results) - len(failed)}/{len(results)} passed")
    for name, _, detail in results:
        if not detail:
            continue
    if failed:
        print("  FAILED:")
        for name in failed:
            print(f"    - {name}")
    logs = docker_logs()
    interesting = [ln for ln in logs.splitlines()
                   if re.search(r"discojelly|discord|gateway|secret|Loaded plugin|hosted|background service",
                                ln, re.I)]
    if interesting or failed:
        print("  -- log lines matching plugin/bot keywords --")
        for ln in interesting[-40:]:
            print("    " + ln[:220])
    sh(f"docker rm -f {CONTAINER} 2>/dev/null || true", check_rc=False)
    return 1 if failed else 0


if __name__ == "__main__":
    sys.exit(main())
