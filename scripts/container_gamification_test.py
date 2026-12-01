#!/usr/bin/env python3
"""M5.3 end-to-end verification for DiscoJelly (issue #49).

Runs against a fresh jellyfin/jellyfin:12 container with the packaged
release zip and proves the event -> session -> stats pipeline live:

  * plugin loads; migrations run at start (log line, schema_version>=1)
  * GamificationEnabled round-trips through the plugin config API
    (the tracking service reads it at host start, so the container is
    restarted after enabling — config persists in the state dir)
  * a real library item is created (generated mp4 + virtual folder)
  * client-style playback reports (POST /Sessions/Playing[/Progress|/Stopped])
    fire Jellyfin's in-proc ISessionManager events, which the tracking
    service must turn into:
      - one closed playback_sessions row (counted_ticks = honest total)
      - one playback_stats row (play_count=1, total_ticks=the credit)
  * log health: Tracking start/stop lines, no exceptions

Usage (repo root, after a Release build):
    python3 scripts/manifest.py --output dist/manifest.json
    python3 scripts/package.py
    python3 scripts/container_gamification_test.py
"""
from __future__ import annotations

import json
import re
import shutil
import sqlite3
import subprocess
import sys
import time
import urllib.error
import urllib.request
import zipfile
from pathlib import Path

BASE = "http://localhost:18100"
CONTAINER = "dj-m5"
STATE = Path.home() / ".hermes/cache/scratch/dj-m5"
REPO_ROOT = Path(__file__).resolve().parent.parent
_zip_candidates = sorted((REPO_ROOT / "dist").glob("DiscoJelly-*.zip"))
if not _zip_candidates:
    sys.exit("error: no dist/DiscoJelly-*.zip — run scripts/manifest.py + scripts/package.py first")
ZIP = _zip_candidates[-1]

ADMIN_USER = "admin"
ADMIN_PASS = "M5-Container-Test-Pw!"  # throwaway, generated for this test

# Fake playback: start(0) -> progress(2s) -> progress(4s) -> stop, each >= 2s
# apart so the wall-clock guard accepts every sample. Jellyfin ALSO advances
# the session position server-side (~1/s heartbeat), so the honest counted
# total lands between the last explicit report (4 s) and the wall time the
# session actually ran (~6.3 s). Exactness is unit-covered with a fake
# clock; live asserts the physical bounds + cross-table consistency.
MIN_TICKS = 40_000_000   # 4 s — every explicit progress report credited
MAX_TICKS = 70_000_000   # 7 s — never more than the session's wall life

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
        parts = ['Client="M5Test"', 'Device="curl"', 'DeviceId="m5test"', 'Version="1.0.0"']
        if token:
            parts.insert(0, f'Token="{token}"')
        req.add_header("Authorization", "MediaBrowser " + ", ".join(parts))
    elif token:
        req.add_header("X-Emby-Token", token)
    try:
        with urllib.request.urlopen(req, timeout=30) as resp:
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


def docker_logs(since: int | None = None) -> str:
    flag = f"--since {since}" if since is not None else ""
    return sh(f"docker logs {flag} {CONTAINER} 2>&1", check_rc=False).stdout


def db_path() -> Path:
    return STATE / "config" / "plugins" / "Jellyfin.Plugin.DiscoJelly" / "discojelly.db"


def db_query(sql: str, params: tuple = ()) -> list[tuple]:
    """Snapshot-copy the live DB (root-owned WAL) then query the copy.

    The container writes as root; a host-side mode=ro open of a live WAL
    database needs write access to the -shm file and can hit
    "attempt to write a readonly database". docker cp runs as the daemon
    (root), so the copies are hermes-owned and WAL recovery is safe.
    """
    snap_dir = STATE / ".dbsnap"
    if snap_dir.exists():
        shutil.rmtree(snap_dir, ignore_errors=True)
    snap_dir.mkdir(parents=True)
    container_db = "/config/plugins/Jellyfin.Plugin.DiscoJelly/discojelly.db"
    for suffix in ("", "-wal", "-shm"):
        r = sh(f"docker cp {CONTAINER}:{container_db}{suffix} "
               f"{snap_dir / ('discojelly.db' + suffix)}", check_rc=False)
        if r.returncode != 0 and not suffix:
            raise RuntimeError(f"docker cp failed: {r.stderr}")
    conn = sqlite3.connect(snap_dir / "discojelly.db", timeout=10)
    try:
        conn.execute("PRAGMA busy_timeout=5000")
        return conn.execute(sql, params).fetchall()
    finally:
        conn.close()


def finish() -> int:
    failed = [r for r in results if not r[1]]
    print(f"\n== M5 live suite: {len(results) - len(failed)}/{len(results)} passed ==")
    for name, _, detail in failed:
        print(f"  FAILED: {name} — {detail}")
    if failed:
        logs = docker_logs()
        excerpt = [ln for ln in logs.splitlines()
                   if re.search(r"(?i)error|exception|DatabaseStartup|tracking|FATAL", ln)]
        print("  -- log excerpt --")
        for ln in excerpt[-15:]:
            print(f"    {ln[:200]}")
    sh(f"docker rm -f {CONTAINER} 2>/dev/null || true", check_rc=False)
    return 1 if failed else 0


def main() -> int:
    # ---------------------------------------------------------------- setup
    print("== setup ==")
    sh(f"docker rm -f {CONTAINER} 2>/dev/null || true")
    if STATE.exists():
        sh(f"docker run --rm -v {STATE}:/statedir --entrypoint /bin/sh "
           f"jellyfin/jellyfin:12 -c 'rm -rf /statedir/config /statedir/cache /statedir/media' || true",
           check_rc=False)
    (STATE / "config" / "plugins" / "DiscoJelly").mkdir(parents=True)
    (STATE / "media").mkdir(parents=True, exist_ok=True)
    with zipfile.ZipFile(ZIP) as zf:
        zf.extractall(STATE / "config" / "plugins" / "DiscoJelly")
    print(f"  extracted {ZIP.name}")

    # a real playable item: 10 s test clip, encoded with jellyfin-ffmpeg
    gen = sh(f"docker run --rm -v {STATE}/media:/out --entrypoint /usr/lib/jellyfin-ffmpeg/ffmpeg "
             f"jellyfin/jellyfin:12 -y -f lavfi -i testsrc=duration=10:size=320x240:rate=10 "
             f"-pix_fmt yuv420p -c:v libx264 -preset ultrafast /out/test.mp4",
             check_rc=False)
    if gen.returncode != 0:
        check("media generated", False, gen.stderr[-200:])
        return finish()
    check("media generated", (STATE / "media" / "test.mp4").exists())

    sh(f"docker run -d --name {CONTAINER} -p 18100:8096 "
       f"-v {STATE}/config:/config -v {STATE}/cache:/cache -v {STATE}/media:/media:ro jellyfin/jellyfin:12")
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
    auth = json.loads(text) if status == 200 else {}
    token = auth.get("AccessToken")
    admin_id = (auth.get("User") or {}).get("Id")
    check("admin authenticate", status == 200 and bool(token),
          f"HTTP {status}" + " token acquired" if token else f" {text[:120]}")
    if not token:
        return finish()

    # ---------------------------------------------------------------- plugin + migrations
    print("== plugin load + migrations ==")
    loaded = wait_for(lambda: "Loaded plugin: DiscoJelly" in docker_logs(), timeout=30)
    check("plugin loads from release zip", bool(loaded))
    logs0 = docker_logs()
    check("migration applied at start (log line)",
          "DatabaseStartupService" in logs0 and
          re.search(r"applied \d+ migration", logs0) is not None)
    check("plugin DB exists with v1 schema",
          db_query("SELECT COUNT(*) FROM schema_version WHERE version = 1") == [(1,)])
    check("no load-time exceptions",
          not re.search(r"Unhandled exception|FileNotFoundException|TypeLoadException", logs0))

    # ---------------------------------------------------------------- enable gamification
    print("== config: GamificationEnabled ==")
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

    # config page surface (M5.7 / #53)
    status, ctype, page = http("GET", "/web/ConfigurationPage?name=DiscoJelly")
    check("config page 200", status == 200 and "text/html" in ctype)
    for field_id in ("GamificationEnabled", "GamificationRetentionMonths",
                     "AnnouncementMode", "AnnouncementChannelId",
                     "DefaultLeaderboardMetric", "LeaderboardEphemeral",
                     "CustomAchievementsJson", "CustomAchievementsError"):
        check(f"UI field present: {field_id}", f'id="{field_id}"' in page)

    status, _, cfg = http("GET", f"/Plugins/{pid}/Configuration", token=token)
    current = json.loads(cfg) if status == 200 else {}
    custom_json = json.dumps([
        {"id": "first_watch", "name": "First Watch",
         "description": "Watch anything", "metric": "watch_ticks", "threshold": 1},
    ])
    current.update({
        "GamificationEnabled": True,
        "GamificationRetentionMonths": 6,
        "AnnouncementMode": "log",
        "AnnouncementChannelId": "123456789012345678",
        "DefaultLeaderboardMetric": "episodes",
        "LeaderboardEphemeral": True,
        "CustomAchievementsJson": custom_json,
    })
    status, _, _ = http("POST", f"/Plugins/{pid}/Configuration", token=token, body=current)
    check("config save accepted", status in (200, 204), f"HTTP {status}")

    status, _, cfg2_text = http("GET", f"/Plugins/{pid}/Configuration", token=token)
    cfg2 = json.loads(cfg2_text) if status == 200 else {}
    check("round-trip GamificationEnabled=True", cfg2.get("GamificationEnabled") is True)
    check("round-trip retention months=6",
          cfg2.get("GamificationRetentionMonths") == 6,
          repr(cfg2.get("GamificationRetentionMonths")))
    check("round-trip announcement mode=log",
          cfg2.get("AnnouncementMode") == "log", repr(cfg2.get("AnnouncementMode")))
    check("round-trip announcement channel (string, no precision loss)",
          str(cfg2.get("AnnouncementChannelId")) == "123456789012345678",
          repr(cfg2.get("AnnouncementChannelId")))
    check("round-trip default metric",
          cfg2.get("DefaultLeaderboardMetric") == "episodes",
          repr(cfg2.get("DefaultLeaderboardMetric")))
    check("round-trip leaderboard ephemeral", cfg2.get("LeaderboardEphemeral") is True)
    check("round-trip custom achievements JSON",
          cfg2.get("CustomAchievementsJson") == custom_json,
          repr(cfg2.get("CustomAchievementsJson"))[:80])

    # shipped validator probe — the exact file config.js imports (#53)
    validator = REPO_ROOT / "src/Jellyfin.Plugin.DiscoJelly/Web/validateAchievements.js"
    probe_script = (
        "import { validateCustomAchievements } from " + json.dumps(str(validator)) + ";"
        "const bad = validateCustomAchievements('{not json');"
        "const dup = validateCustomAchievements("
        "'[{\"id\":\"a\",\"name\":\"A\",\"metric\":\"movies\",\"threshold\":1},"
        "{\"id\":\"a\",\"name\":\"B\",\"metric\":\"movies\",\"threshold\":1}]');"
        "const good = validateCustomAchievements("
        "'[{\"id\":\"a\",\"name\":\"A\",\"metric\":\"binge_days\",\"threshold\":3}]');"
        "const ok = bad && bad.includes('invalid JSON')"
        " && dup && dup.includes('Duplicate achievement id')"
        " && good === null;"
        "console.log(ok ? 'PROBE_OK' : 'PROBE_FAIL');"
        "process.exit(ok ? 0 : 1);"
    )
    probe = sh(f"node --input-type=module -e {json.dumps(probe_script)}", check_rc=False)
    check("shipped validator: bad JSON rejected, good accepted (node probe)",
          probe.returncode == 0 and "PROBE_OK" in probe.stdout,
          (probe.stdout + probe.stderr).strip()[:200])

    # the tracking service reads the flag at host start — restart to pick it up
    print("== restart with gamification enabled ==")
    restart_ts = int(time.time())
    sh(f"docker restart {CONTAINER}")
    if not wait_ready(timeout=180):
        check("server ready after restart", False, "timeout")
        return finish()
    wait_for(lambda: "Loaded plugin: DiscoJelly" in docker_logs(since=restart_ts),
             timeout=60, interval=1)
    time.sleep(3)  # let hosted services start
    logs1 = docker_logs(since=restart_ts)
    check("tracking service active after restart",
          "Playback tracking active" in logs1,
          logs1[-400:] if "Playback tracking active" not in logs1 else "")
    check("tracking NOT disabled after restart",
          "gamification tracking is disabled" not in logs1)
    check("migration idempotent on restart (up to date)",
          "up to date" in logs1,
          [ln for ln in logs1.splitlines() if "DatabaseStartup" in ln][-1:]
          if "up to date" not in logs1 else "")

    # ---------------------------------------------------------------- library item
    print("== library item ==")
    status, body = 0, ""
    for attempt in range(5):  # server may still be settling after restart
        status, _, body = http(
            "POST",
            "/Library/VirtualFolders?name=M5Test&paths=/media&collectionType=movies"
            "&refreshLibrary=true",
            token=token)
        if status in (200, 204):
            break
        if status in (400, 404, 405):  # fall back to the body form
            status, _, body = http("POST", "/Library/VirtualFolders", token=token,
                                   body={"Name": "M5Test", "Locations": ["/media"]})
            if status in (200, 204):
                break
        time.sleep(3)
    check("virtual folder created", status in (200, 204), f"HTTP {status} {body[:150]}")

    def first_item():
        st, _, txt = http("GET", f"/Users/{admin_id}/Items?Recursive=true", token=token)
        if st != 200:
            return None
        items = json.loads(txt).get("Items") or []
        return items[0] if items else None

    item = wait_for(first_item, timeout=90, interval=2)
    check("library scanned an item", item is not None)
    if not item:
        return finish()
    item_id = item["Id"]
    print(f"  item: {item.get('Name')} ({item_id})")

    # ---------------------------------------------------------------- fake playback
    print("== playback reports (client-style) ==")
    playback = {
        "ItemId": item_id,
        "MediaSourceId": item_id,
        "CanSeek": True,
        "IsPaused": False,
        "IsMuted": False,
        "PlayMethod": "DirectPlay",
        "RepeatMode": "RepeatNone",
    }

    def fake_playback(label: str) -> bool:
        """One start/progress/progress/stop cycle with guard-friendly gaps."""
        ok = True
        for method, path, ticks, delay in (
            ("POST", "/Sessions/Playing", 0, 0.0),
            ("POST", "/Sessions/Playing/Progress", 20_000_000, 2.2),
            ("POST", "/Sessions/Playing/Progress", 40_000_000, 2.2),
            ("POST", "/Sessions/Playing/Stopped", 40_000_000, 1.2),
        ):
            if delay:
                time.sleep(delay)
            status, _, text = http(method, path, token=token,
                                   body={**playback, "PositionTicks": ticks})
            if status not in (200, 204):
                ok = False
                check(f"{label}: {path} accepted", False,
                      f"HTTP {status} {text[:120]}")
        return ok

    check("playback cycle 1 accepted", fake_playback("cycle1"))

    # ---------------------------------------------------------------- assertions
    print("== stats row in SQLite ==")
    stopped = wait_for(
        lambda: "Tracking stop" in docker_logs(), timeout=20, interval=1)
    check("Tracking start/stop logged (Information level)", bool(stopped))

    sessions = wait_for(
        lambda: (lambda rows: rows if rows and rows[0][0] > 0 else None)(
            db_query("SELECT COUNT(*), COUNT(ended_at), COALESCE(SUM(counted_ticks), 0) "
                     "FROM playback_sessions")),
        timeout=15, interval=1)
    total_rows, closed_rows, counted = sessions[0] if sessions else (0, 0, 0)
    check("one closed playback_sessions row",
          total_rows == 1 and closed_rows == 1, f"rows={total_rows} closed={closed_rows}")
    check("counted_ticks within physical bounds (4s..7s)",
          counted is not None and MIN_TICKS <= counted <= MAX_TICKS,
          f"counted={counted}")

    stats = db_query(
        "SELECT play_count, total_ticks FROM playback_stats")
    check("one playback_stats row", len(stats) == 1, repr(stats))
    if stats:
        play_count, total_ticks = stats[0]
        check("play_count == 1", play_count == 1, str(play_count))
        check("stats total_ticks matches session counted (consistency)",
              total_ticks == counted, f"stats={total_ticks} session={counted}")
        check("stats total_ticks within physical bounds",
              MIN_TICKS <= total_ticks <= MAX_TICKS, str(total_ticks))

    # ---------------------------------------------------------------- achievements (live, #50)
    print("== custom achievement announced exactly once ==")
    # custom JSON + announcement mode were configured in the setup phase
    check("achievement config already active",
          cfg2.get("AnnouncementMode") == "log"
          and cfg2.get("CustomAchievementsJson") == custom_json)

    # evaluation fires on the stats write at stop — run another playback
    check("playback cycle 2 accepted", fake_playback("cycle2"))
    unlocked = wait_for(
        lambda: (lambda rows: rows if rows and rows[0][0] == 1 else None)(
            db_query("SELECT COUNT(*) FROM achievement_unlocks "
                     "WHERE achievement_id = 'first_watch'")),
        timeout=20, interval=1)
    check("custom achievement unlocked in ledger",
          bool(unlocked), repr(unlocked))

    def announce_count() -> int:
        # announcer line only: "Achievement unlocked: first_watch (First Watch) …"
        # (the evaluator logs its own "Achievement unlocked: first_watch by …")
        return docker_logs().count("Achievement unlocked: first_watch (First Watch)")

    first_count = wait_for(lambda: announce_count() or None, timeout=15, interval=1)
    check("announced exactly once after unlock", first_count == 1,
          f"count={first_count}")

    # a later stats write must not announce again (PK + ledger skip)
    check("playback cycle 3 accepted", fake_playback("cycle3"))
    time.sleep(4)
    final_count = announce_count()
    check("still announced exactly once after more stats writes",
          final_count == 1, f"count={final_count}")
    still = db_query(
        "SELECT COUNT(*) FROM achievement_unlocks WHERE achievement_id = 'first_watch'")
    check("ledger still has exactly one unlock row", still == [(1,)], repr(still))

    # ---------------------------------------------------------------- log health
    print("== log health ==")
    logs = docker_logs()
    check("no unexpected load/runtime exceptions",
          not re.search(r"Unhandled exception|FileNotFoundException|TypeLoadException|StackOverflow", logs))
    tracking_errors = re.findall(r"(?im)^.*error.*(tracking|playback_stats|achievement).*", logs)
    check("no tracking-related ERROR lines", len(tracking_errors) == 0,
          tracking_errors[0][:120] if tracking_errors else "")

    return finish()


if __name__ == "__main__":
    sys.exit(main())
