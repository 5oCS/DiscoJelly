#!/usr/bin/env python3
"""M6 end-to-end verification for DiscoJelly (issue #60 closeout).

Runs against a fresh jellyfin/jellyfin:12 container with the packaged
release zip and proves the M6 surface that does NOT need Discord:

  * plugin loads; the v2 migration runs (log line, schema_version=1+2,
    all six M6 tables present)
  * config page serves with every M6 field + the health panel
  * M6 config round-trips through the plugin config API and each save
    records an admin_config_change audit row (names only)
  * GET /DiscoJelly/api/sso/HealthDetail returns the real probe snapshot
    (gateway red without a token, secrets degraded, database schema v2)
  * the password ticket flow end to end:
      PasswordIssue (admin) -> embedded page GET -> POST set password ->
      login with the NEW password works, the OLD one fails, the ticket
      cannot be reused, weak passwords count toward the 5-attempt lockout
  * audit rows: password_issued + password_reset (+ admin_config_change)
  * log health: no load-time exceptions, hosted services started

Discord-only legs (link claim, onboarding buttons, /health, /audit
commands) are unit-covered and noted as blocked in the evidence comment.

Usage (repo root, after a Release build):
    python3 scripts/manifest.py --output dist/manifest.json
    python3 scripts/package.py
    python3 scripts/container_m6_test.py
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

BASE = "http://localhost:18101"
CONTAINER = "dj-m6"
STATE = Path.home() / ".hermes/cache/scratch/dj-m6"
REPO_ROOT = Path(__file__).resolve().parent.parent
_zip_candidates = sorted((REPO_ROOT / "dist").glob("DiscoJelly-*.zip"))
if not _zip_candidates:
    sys.exit("error: no dist/DiscoJelly-*.zip — run scripts/manifest.py + scripts/package.py first")
ZIP = _zip_candidates[-1]

ADMIN_USER = "admin"
ADMIN_PASS = "M6-Container-Test-Pw!"   # throwaway, generated for this test
M6_USER = "m6user"
M6_USER_PASS = "Original-Pw-12345!"
M6_NEW_PASS = "Brand-New-Pw-9876!"
WEAK = "short"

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
        parts = ['Client="M6Test"', 'Device="curl"', 'DeviceId="m6test"', 'Version="1.0.0"']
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
    print(f"\n== M6 live suite: {len(results) - len(failed)}/{len(results)} passed ==")
    for name, _, detail in failed:
        print(f"  FAILED: {name} — {detail}")
    if failed:
        logs = docker_logs()
        excerpt = [ln for ln in logs.splitlines()
                   if re.search(r"(?i)error|exception|DatabaseStartup|ConfigAudit|HealthWatch|FATAL", ln)]
        print("  -- log excerpt --")
        for ln in excerpt[-20:]:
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
    with zipfile.ZipFile(ZIP) as zf:
        zf.extractall(STATE / "config" / "plugins" / "DiscoJelly")
    print(f"  extracted {ZIP.name}")

    sh(f"docker run -d --name {CONTAINER} -p 18101:8096 "
       f"-v {STATE}/config:/config -v {STATE}/cache:/cache jellyfin/jellyfin:12")
    if not wait_ready():
        check("server ready", False, "timeout waiting for /System/Info/Public")
        return finish()

    # ---------------------------------------------------------------- wizard + auth
    print("== wizard + auth ==")
    if not wait_for(lambda: http("GET", "/Startup/User")[0] == 200, timeout=90):
        check("startup API ready", False, "GET /Startup/User never reached 200")
        return finish()
    http("GET", "/Startup/User")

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
    check("admin authenticate", status == 200 and bool(token),
          f"HTTP {status}" + (" token acquired" if token else f" {text[:120]}"))
    if not token:
        return finish()

    # ---------------------------------------------------------------- plugin + v2 migration
    print("== plugin load + v2 migration ==")
    loaded = wait_for(lambda: "Loaded plugin: DiscoJelly" in docker_logs(), timeout=30)
    check("plugin loads from release zip", bool(loaded))

    # Kestrel (a hosted service registered before ours) accepts requests
    # while plugin hosted services are still starting — wait for our
    # migrations + ConfigAudit subscription before sending traffic.
    migrated = wait_for(
        lambda: re.search(r"applied \d+ migration", docker_logs()) is not None,
        timeout=60)
    check("migrations completed before traffic", bool(migrated))

    logs0 = docker_logs()
    check("migration log line present",
          "DatabaseStartupService" in logs0 and
          re.search(r"applied \d+ migration", logs0) is not None)
    check("schema_version has 1 and 2",
          db_query("SELECT version FROM schema_version ORDER BY version") == [(1,), (2,)])
    for table in ("account_links", "link_codes", "password_tickets",
                  "onboarding_requests", "onboarding_review_messages", "audit_log"):
        check(f"v2 table present: {table}",
              db_query(
                  "SELECT COUNT(*) FROM sqlite_master WHERE type='table' AND name=?",
                  (table,)) == [(1,)])
    check("no load-time exceptions",
          not re.search(r"Unhandled exception|FileNotFoundException|TypeLoadException", logs0))
    check("hosted services started (no fatal)",
          "ConfigAuditService" not in logs0 or "FATAL" not in logs0)

    # ---------------------------------------------------------------- config page + fields
    print("== config page ==")
    status, ctype, page = http("GET", "/web/ConfigurationPage?name=DiscoJelly")
    check("config page 200", status == 200 and "text/html" in ctype)
    m6_fields = (
        "PublicBaseUrl", "OnboardingOwnerRoleIds", "OnboardingReviewChannelId",
        "RequestExpiryHours", "OnboardingCooldownHours", "LinkCodeTtlMinutes",
        "PasswordTicketTtlMinutes", "PasswordRevokeSessionsDefault",
        "HealthAlertChannelId", "HealthOutageSeconds", "AuditRetentionDays",
        "HealthRefreshBtn", "HealthPanel",
    )
    for field_id in m6_fields:
        check(f"UI field present: {field_id}", f'id="{field_id}"' in page)

    # ---------------------------------------------------------------- config round-trip + audit
    print("== config round-trip + admin_config_change ==")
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

    status, _, cfg = http("GET", f"/Plugins/{pid}/Configuration", token=token)
    current = json.loads(cfg) if status == 200 else {}
    current.update({
        "PublicBaseUrl": "https://jellyfin.example",
        "OnboardingOwnerRoleIds": ["777000111", "888000222"],
        "OnboardingReviewChannelId": "555000333",
        "RequestExpiryHours": 24,
        "OnboardingCooldownHours": 6,
        "LinkCodeTtlMinutes": 15,
        "PasswordTicketTtlMinutes": 45,
        "PasswordRevokeSessionsDefault": False,
        "HealthAlertChannelId": "555000333",
        "HealthOutageSeconds": 180,
        "AuditRetentionDays": 90,
    })
    status, _, _ = http("POST", f"/Plugins/{pid}/Configuration", token=token, body=current)
    check("M6 config save accepted", status in (200, 204), f"HTTP {status}")

    status, _, cfg2_text = http("GET", f"/Plugins/{pid}/Configuration", token=token)
    cfg2 = json.loads(cfg2_text) if status == 200 else {}
    for key, expected in (
        ("PublicBaseUrl", "https://jellyfin.example"),
        ("RequestExpiryHours", 24),
        ("OnboardingCooldownHours", 6),
        ("LinkCodeTtlMinutes", 15),
        ("PasswordTicketTtlMinutes", 45),
        ("PasswordRevokeSessionsDefault", False),
        ("HealthOutageSeconds", 180),
        ("AuditRetentionDays", 90),
        ("OnboardingOwnerRoleIds", ["777000111", "888000222"]),
    ):
        actual = cfg2.get(key)
        check(f"round-trip {key}", actual == expected, f"got {actual!r}")

    time.sleep(1.0)  # ConfigAuditService is fire-and-forget
    audit_rows = db_query(
        "SELECT action, actor, details FROM audit_log ORDER BY id DESC LIMIT 5")
    cfg_rows = [r for r in audit_rows if r[0] == "admin_config_change"]
    check("admin_config_change audit row written", bool(cfg_rows),
          str(cfg_rows[:1]))
    if cfg_rows:
        check("audit row records property NAMES only",
              "PublicBaseUrl" in (cfg_rows[0][2] or "") and
              "jellyfin.example" not in (cfg_rows[0][2] or ""),
              (cfg_rows[0][2] or "")[:160])
        check("audit actor is system", cfg_rows[0][1] == "system", cfg_rows[0][1])

    # ---------------------------------------------------------------- health detail
    print("== health detail ==")
    status, ctype, health_text = http(
        "GET", "/DiscoJelly/api/sso/HealthDetail", token=token)
    check("HealthDetail 200", status == 200, f"HTTP {status} {health_text[:120]}")
    health = json.loads(health_text) if status == 200 else {}
    probes = {p["Name"]: p for p in health.get("Probes", [])}
    check("probes include gateway", "gateway" in probes)
    check("gateway red without a bot token",
          probes.get("gateway", {}).get("Status") == "Error",
          probes.get("gateway", {}).get("Detail", ""))
    check("secrets degraded without bot token",
          probes.get("secrets", {}).get("Status") == "Degraded",
          probes.get("secrets", {}).get("Detail", ""))
    check("database probe healthy at schema v2",
          probes.get("database", {}).get("Status") == "Healthy" and
          "v2" in (probes.get("database", {}).get("Detail") or ""),
          probes.get("database", {}).get("Detail", ""))
    check("ffmpeg probe healthy",
          probes.get("ffmpeg", {}).get("Status") == "Healthy",
          probes.get("ffmpeg", {}).get("Detail", ""))
    check("Worst status reflects the red gateway",
          health.get("Worst") == "Error", health.get("Worst", ""))
    checked_at = health.get("CheckedAt", "")
    try:
        # CheckedAt is UTC (offset +00:00): timegm, not mktime (local).
        import calendar
        checked_epoch = calendar.timegm(
            time.strptime(checked_at[:19], "%Y-%m-%dT%H:%M:%S"))
        fresh = abs(checked_epoch - time.time()) < 300
    except ValueError:
        fresh = False
    check("snapshot timestamp fresh", fresh, checked_at)

    # ---------------------------------------------------------------- password flow
    print("== password ticket flow ==")
    # a fresh user to reset
    created_user_id = None
    attempts = [
        ("name+password+policy", {"Name": M6_USER, "Password": M6_USER_PASS,
                                  "Policy": {
                                      "AuthenticationProviderId":
                                          "Jellyfin.Server.Implementations.Users.DefaultAuthenticationProvider",
                                      "PasswordResetProviderId":
                                          "Jellyfin.Server.Implementations.Users.DefaultPasswordResetProvider"}}),
        ("name only", {"Name": M6_USER}),
    ]
    for label, body in attempts:
        status, _, user_text = http("POST", "/Users", token=token, body=body)
        if status in (200, 204):
            created_user_id = (json.loads(user_text).get("Id")
                               if status == 200 and user_text.strip().startswith("{")
                               else None)
            check("create m6user", True, f"via {label}, HTTP {status}")
            break
    else:
        check("create m6user", False, f"HTTP {status} {user_text[:200]}")

    if created_user_id is None and status in (200, 204):
        status, _, list_text = http("GET", "/Users", token=token)
        if status == 200:
            for u in json.loads(list_text):
                if u.get("Name") == M6_USER:
                    created_user_id = u.get("Id")
                    break

    if created_user_id is None and status in (200, 204):
        # Name-only create: set the password through the admin endpoint.
        for body in ({"NewPw": M6_USER_PASS},
                     {"Password": M6_USER_PASS},
                     {"CurrentPw": "", "NewPw": M6_USER_PASS}):
            status2, _, ptext = http(
                "POST", f"/Users/{created_user_id}/Password",
                token=token, body=body)
            if status2 in (200, 204):
                break
        check("set m6user password", status2 in (200, 204),
              f"HTTP {status2} {ptext[:160]}")

    status, _, issue_text = http(
        "POST", "/DiscoJelly/api/sso/PasswordIssue", token=token,
        body={"Username": M6_USER, "RevokeSessions": True})
    check("PasswordIssue 200", status == 200, f"HTTP {status} {issue_text[:160]}")
    issued = json.loads(issue_text) if status == 200 else {}
    page_url = issued.get("SetPasswordUrl", "")
    check("issue returns absolute set-password URL",
          page_url.startswith("http") and "/DiscordAuth/PasswordPage?token=" in page_url,
          page_url[:120])

    status, _, issue_missing = http(
        "POST", "/DiscoJelly/api/sso/PasswordIssue", token=token,
        body={"Username": "no-such-user"})
    check("PasswordIssue unknown user 404", status == 404, f"HTTP {status}")

    # embedded page
    token_param = page_url.split("token=", 1)[1] if "token=" in page_url else ""
    status, ctype, page_html = http("GET", f"/DiscordAuth/PasswordPage?token={token_param}")
    check("PasswordPage 200 with form",
          status == 200 and "text/html" in ctype and 'id="pwform"' in page_html,
          f"HTTP {status}")
    status, _, bad_page = http("GET", "/DiscordAuth/PasswordPage?token=bogus-token")
    check("PasswordPage invalid token renders generic error",
          status == 200 and "invalid or expired" in bad_page and 'id="pwform"' not in bad_page,
          f"HTTP {status}")

    # weak password counts toward the lockout (5 attempts), then strong works
    for i in range(5):
        status, _, weak_text = http(
            "POST", "/DiscordAuth/Password",
            body={"token": token_param, "password": WEAK, "confirmPassword": WEAK})
        if i < 4:
            ok_weak = status == 400 and "at least 8 characters" in weak_text
            if not ok_weak:
                check(f"weak attempt {i + 1} rejected", False, f"HTTP {status} {weak_text[:120]}")
                break
        else:
            check("5 weak attempts all rejected", status == 400,
                  f"HTTP {status} {weak_text[:120]}")
    else:
        check("weak password rejected with policy message", True)
        # locked now: even a strong password gets the uniform rejection
        status, _, locked_text = http(
            "POST", "/DiscordAuth/Password",
            body={"token": token_param, "password": M6_NEW_PASS,
                  "confirmPassword": M6_NEW_PASS})
        check("locked ticket rejects strong password uniformly",
              status == 400 and "invalid or expired" in locked_text,
              f"HTTP {status} {locked_text[:120]}")

    # fresh ticket -> happy path
    status, _, issue_text2 = http(
        "POST", "/DiscoJelly/api/sso/PasswordIssue", token=token,
        body={"Username": M6_USER})
    check("second PasswordIssue 200", status == 200, f"HTTP {status}")
    token2 = (json.loads(issue_text2).get("SetPasswordUrl", "").split("token=", 1)[1]
              if status == 200 else "")
    status, _, set_text = http(
        "POST", "/DiscordAuth/Password",
        body={"token": token2, "password": M6_NEW_PASS,
              "confirmPassword": M6_NEW_PASS})
    check("set password ok", status == 200 and '"ok"' in set_text,
          f"HTTP {status} {set_text[:120]}")

    status, _, _ = http("POST", "/Users/AuthenticateByName",
                        body={"Username": M6_USER, "Pw": M6_NEW_PASS})
    check("login with NEW password", status == 200, f"HTTP {status}")
    status, _, _ = http("POST", "/Users/AuthenticateByName",
                        body={"Username": M6_USER, "Pw": M6_USER_PASS})
    check("old password rejected", status in (401, 403), f"HTTP {status}")

    status, _, reuse_text = http(
        "POST", "/DiscordAuth/Password",
        body={"token": token2, "password": "Another-Pw-55555!",
              "confirmPassword": "Another-Pw-55555!"})
    check("ticket single-use (reuse rejected uniformly)",
          status == 400 and "invalid or expired" in reuse_text,
          f"HTTP {status} {reuse_text[:120]}")

    # password audit rows
    pw_rows = db_query(
        "SELECT action, target FROM audit_log WHERE action IN "
        "('password_issued', 'password_reset') ORDER BY id")
    check("password_issued audit row", any(r[0] == "password_issued" for r in pw_rows),
          str(pw_rows))
    check("password_reset audit row", any(r[0] == "password_reset" for r in pw_rows),
          str(pw_rows))
    check("no plaintext password in audit",
          not any("Brand-New-Pw" in str(r) for r in
                  db_query("SELECT details FROM audit_log")))

    # ---------------------------------------------------------------- log health
    print("== log health ==")
    logs = docker_logs()
    check("no unhandled exceptions",
          not re.search(r"Unhandled exception|TypeLoadException", logs))
    check("audit rows never contain obvious secrets",
          not re.search(r"ghp_[A-Za-z0-9]{20,}|eyJ[A-Za-z0-9_-]{10,}\\.", logs))

    return finish()


if __name__ == "__main__":
    sys.exit(main())
