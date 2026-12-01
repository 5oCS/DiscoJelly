#!/usr/bin/env python3
"""Install a DiscoJelly release zip into a clean Jellyfin 12 container.

Validates the END-TO-END install path for a release artifact (not just
its structure — see scripts/validate_artifact.sh):

  * fresh jellyfin/jellyfin:12, wizard + admin auth
  * the zip extracts and the plugin LOADS ("Loaded plugin: DiscoJelly")
  * GET /Plugins reports DiscoJelly with the version from the zip name
  * the versioned migration runner applies every shipped migration
  * the config page serves; no load-time exceptions in the logs

Usage:
    python3 scripts/validate_release_install.py --zip path/to/DiscoJelly-0.1.0.zip
"""
from __future__ import annotations

import argparse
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

BASE = "http://localhost:18111"
CONTAINER = "dj-release"
STATE = Path.home() / ".hermes/cache/scratch/dj-release"
ADMIN_USER = "admin"
ADMIN_PASS = "Release-Install-Pw!"   # throwaway, container-local

results: list[tuple[bool, str]] = []


def check(name: str, ok: bool, detail: str = "") -> None:
    results.append((bool(ok), name))
    print(f"  [{'PASS' if ok else 'FAIL'}] {name}" + (f" — {detail}" if detail else ""))


def sh(cmd: str) -> subprocess.CompletedProcess:
    return subprocess.run(cmd, shell=True, capture_output=True, text=True)


def http(method: str, path: str, token: str | None = None,
         body: dict | None = None) -> tuple[int, str, str]:
    req = urllib.request.Request(BASE + path,
                                 data=json.dumps(body).encode() if body is not None else None,
                                 method=method)
    req.add_header("Content-Type", "application/json")
    parts = ['Client="ReleaseInstallTest"', 'Device="curl"',
             'DeviceId="release-install"', 'Version="1.0.0"']
    if token:
        parts.insert(0, f'Token="{token}"')
    req.add_header("Authorization", "MediaBrowser " + ", ".join(parts))
    try:
        with urllib.request.urlopen(req, timeout=15) as resp:
            return resp.status, resp.headers.get("Content-Type", ""), resp.read().decode(errors="replace")
    except urllib.error.HTTPError as e:
        return e.code, e.headers.get("Content-Type", ""), e.read().decode(errors="replace")
    except Exception as e:  # noqa: BLE001
        return 0, "", str(e)


def wait_ready(timeout: int = 120) -> bool:
    deadline = time.time() + timeout
    while time.time() < deadline:
        if http("GET", "/System/Info/Public")[0] == 200:
            return True
        time.sleep(2)
    return False


def wait_for(pred, timeout: int = 30, interval: float = 0.5) -> bool:
    deadline = time.time() + timeout
    while time.time() < deadline:
        if pred():
            return True
        time.sleep(interval)
    return False


def docker_logs() -> str:
    return sh(f"docker logs {CONTAINER} 2>&1").stdout


def finish() -> int:
    sh(f"docker rm -f {CONTAINER} 2>/dev/null || true")
    failed = [n for ok, n in results if not ok]
    print(f"\n== release install: {len(results) - len(failed)}/{len(results)} passed ==")
    if failed:
        print("failed:")
        for n in failed:
            print(f"  - {n}")
    return 1 if failed else 0


def main() -> int:
    ap = argparse.ArgumentParser()
    ap.add_argument("--zip", required=True, type=Path, help="release zip to install")
    args = ap.parse_args()

    if not args.zip.is_file():
        print(f"error: {args.zip} not found")
        return 2

    # expected version from the zip file name: DiscoJelly-<ver>.zip
    m = re.fullmatch(r"DiscoJelly-(\d+\.\d+\.\d+)\.zip", args.zip.name)
    if not m:
        print(f"error: zip name {args.zip.name!r} does not match DiscoJelly-<version>.zip")
        return 2
    expected_version = m.group(1)
    print(f"installing {args.zip} (expect plugin version {expected_version})")

    # ---------------------------------------------------------------- fresh state + extract
    sh(f"docker rm -f {CONTAINER} 2>/dev/null || true")
    if STATE.exists():
        # container files are root-owned; clear them from inside a container
        sh(f"docker run --rm -v {STATE}:/statedir --entrypoint /bin/sh "
           f"jellyfin/jellyfin:12 -c 'rm -rf /statedir/config /statedir/cache /statedir/media' "
           f"2>/dev/null || true")
        shutil.rmtree(STATE, ignore_errors=True)
    (STATE / "config" / "plugins" / "DiscoJelly").mkdir(parents=True)
    with zipfile.ZipFile(args.zip) as zf:
        zf.extractall(STATE / "config" / "plugins" / "DiscoJelly")
    print("  extracted into clean state")

    sh(f"docker run -d --name {CONTAINER} -p 18111:8096 "
       f"-v {STATE}/config:/config -v {STATE}/cache:/cache jellyfin/jellyfin:12")
    if not wait_ready():
        check("server ready", False, "timeout waiting for /System/Info/Public")
        return finish()

    # ---------------------------------------------------------------- wizard + auth
    if not wait_for(lambda: http("GET", "/Startup/User")[0] == 200, timeout=90):
        check("startup API ready", False, "GET /Startup/User never reached 200")
        return finish()
    status = None
    for _ in range(10):
        status, _, _ = http("POST", "/Startup/User",
                            body={"Name": ADMIN_USER, "Password": ADMIN_PASS})
        if status != 503:
            break
        time.sleep(2)
    check("wizard POST", status in (204, 200), f"HTTP {status}")

    status, _, text = http("POST", "/Users/AuthenticateByName",
                           body={"Username": ADMIN_USER, "Pw": ADMIN_PASS})
    token = json.loads(text).get("AccessToken") if status == 200 else None
    check("admin authenticate", bool(token), f"HTTP {status}")
    if not token:
        return finish()

    # ---------------------------------------------------------------- plugin load + version
    print("== plugin load ==")
    check("plugin loads from release zip",
          wait_for(lambda: "Loaded plugin: DiscoJelly" in docker_logs(), timeout=45))

    status, _, plugins_text = http("GET", "/Plugins", token=token)
    versions = []
    if status == 200:
        for p in json.loads(plugins_text):
            if p.get("Name") == "DiscoJelly":
                versions.append(p.get("Version"))
    check("plugin listed in /Plugins", bool(versions), f"versions={versions}")
    # Jellyfin reports the 4-part assembly version (0.1.0.0); the zip name
    # carries the 3-part semver (0.1.0).
    normalized = [".".join(v.split(".")[:3]) for v in versions]
    check("installed version matches zip name",
          normalized == [expected_version],
          f"got {versions}, want {expected_version}")

    # ---------------------------------------------------------------- migrations + config page + logs
    print("== migrations, config page, logs ==")
    migrated = wait_for(lambda: re.search(r"applied \d+ migration", docker_logs()) is not None,
                        timeout=60)
    check("versioned migrations applied", bool(migrated))

    status, ctype, page = http("GET", "/web/ConfigurationPage?name=DiscoJelly", token=token)
    check("config page serves", status == 200 and "text/html" in ctype, f"HTTP {status}")

    logs = docker_logs()
    check("no load-time exceptions",
          not re.search(r"Unhandled exception|FileNotFoundException|TypeLoadException", logs))
    check("plugin reported in logs",
          "DiscoJelly" in logs and "error" not in logs.lower().split("DiscoJelly")[0][-400:])

    return finish()


if __name__ == "__main__":
    sys.exit(main())
