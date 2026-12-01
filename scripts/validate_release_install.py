#!/usr/bin/env python3
"""Validate a DiscoJelly release against a clean Jellyfin 12 container.

Two modes:

zip mode (install-load of the artifact itself):
    python3 scripts/validate_release_install.py --zip path/to/DiscoJelly-0.1.0.zip
    Extracts the zip into a fresh state dir, boots jellyfin/jellyfin:12,
    completes the wizard, and asserts the plugin loads, GET /Plugins reports
    the version from the zip name, migrations apply, the config page serves,
    and no load-time exceptions appear.

repository mode (the "add a plugin repository URL" flow — issue #91):
    python3 scripts/validate_release_install.py \\
        --repository-url https://github.com/5oCS/DiscoJelly/releases/download/v0.1.1/repository.json
    Boots clean, registers the repository via POST /Repositories (what the
    dashboard's "Add Repository" does), asserts the package shows up in
    GET /Packages (what the catalog page renders — the "installable"
    listing), installs through POST /Packages/Installed/{name} (the server
    downloads the zip, verifies its MD5 checksum, extracts it), restarts,
    and asserts the plugin loads with the catalog's version.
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
import urllib.parse
import urllib.request
import zipfile
from pathlib import Path

BASE = "http://localhost:18111"
CONTAINER = "dj-release"
STATE = Path.home() / ".hermes/cache/scratch/dj-release"
ADMIN_USER = "admin"
ADMIN_PASS = "Release-Install-Pw!"   # throwaway, container-local
PACKAGE_NAME = "DiscoJelly"
PLUGIN_GUID = "08c29809-f890-463d-8f6b-bcfc6a8216b3"

results: list[tuple[bool, str]] = []


def check(name: str, ok: bool, detail: str = "") -> None:
    results.append((bool(ok), name))
    print(f"  [{'PASS' if ok else 'FAIL'}] {name}" + (f" — {detail}" if detail else ""))


def sh(cmd: str) -> subprocess.CompletedProcess:
    return subprocess.run(cmd, shell=True, capture_output=True, text=True)


def http(method: str, path: str, token: str | None = None,
         body: dict | list | None = None,
         timeout: float = 15) -> tuple[int, str, str]:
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
        with urllib.request.urlopen(req, timeout=timeout) as resp:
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
    failed = [n for ok, n in results if not ok]
    if failed:
        # capture logs before the container is torn down
        logs = docker_logs()
        print("\n--- docker logs (last 80 lines) ---")
        print("\n".join(logs.splitlines()[-80:]))
        print("--- end logs ---")
    sh(f"docker rm -f {CONTAINER} 2>/dev/null || true")
    print(f"\n== release install: {len(results) - len(failed)}/{len(results)} passed ==")
    if failed:
        print("failed:")
        for n in failed:
            print(f"  - {n}")
    return 1 if failed else 0


def clean_state() -> None:
    sh(f"docker rm -f {CONTAINER} 2>/dev/null || true")
    if STATE.exists():
        # container files are root-owned; clear them from inside a container
        sh(f"docker run --rm -v {STATE}:/statedir --entrypoint /bin/sh "
           f"jellyfin/jellyfin:12 -c 'rm -rf /statedir/config /statedir/cache /statedir/media' "
           f"2>/dev/null || true")
        shutil.rmtree(STATE, ignore_errors=True)
    # NOTE: only the plugins ROOT is created. Pre-creating plugins/DiscoJelly
    # here would poison repository mode: Jellyfin's boot reconciliation treats
    # an empty <Name> dir as canonical and DELETEs the freshly installed
    # <Name>_<version>/ directory (verified — the install vanishes at boot).
    (STATE / "config" / "plugins").mkdir(parents=True)


def boot() -> bool:
    sh(f"docker run -d --name {CONTAINER} -p 18111:8096 "
       f"-v {STATE}/config:/config -v {STATE}/cache:/cache jellyfin/jellyfin:12")
    return wait_ready()


def wizard_and_auth() -> str | None:
    """Run the first-boot wizard and return an admin access token."""
    if not wait_for(lambda: http("GET", "/Startup/User")[0] == 200, timeout=90):
        check("startup API ready", False, "GET /Startup/User never reached 200")
        return None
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
    return token


def plugin_version(token: str) -> str | None:
    status, _, text = http("GET", "/Plugins", token=token)
    if status != 200:
        return None
    for p in json.loads(text):
        if p.get("Name") == PACKAGE_NAME:
            return p.get("Version")
    return None


def norm3(version: str) -> str:
    return ".".join(version.split(".")[:3])


def mode_zip(zip_path: Path, token: str) -> None:
    m = re.fullmatch(r"DiscoJelly-(\d+\.\d+\.\d+)\.zip", zip_path.name)
    if not m:
        check("zip name matches DiscoJelly-<version>.zip", False, zip_path.name)
        return
    expected = m.group(1)

    print("== plugin load ==")
    check("plugin loads from release zip",
          wait_for(lambda: "Loaded plugin: DiscoJelly" in docker_logs(), timeout=45))
    versions = []
    status, _, plugins_text = http("GET", "/Plugins", token=token)
    if status == 200:
        versions = [p.get("Version") for p in json.loads(plugins_text)
                    if p.get("Name") == PACKAGE_NAME]
    check("plugin listed in /Plugins", bool(versions), f"versions={versions}")
    # Jellyfin reports the 4-part assembly version (0.1.0.0); the zip name
    # carries the 3-part semver (0.1.0).
    normalized = [norm3(v) for v in versions if v]
    check("installed version matches zip name",
          normalized == [expected],
          f"got {versions}, want {expected}")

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


def mode_repository(repo_url: str, token: str) -> None:
    print("== register repository ==")
    status, _, text = http("POST", "/Repositories", token=token,
                           body=[{"name": "DiscoJelly Repository",
                                  "url": repo_url, "enabled": True}])
    check("POST /Repositories (dashboard 'Add Repository')", status in (204, 200),
          f"HTTP {status} {text[:120]}")

    status, _, text = http("GET", "/Repositories", token=token)
    repos = json.loads(text) if status == 200 else []

    def repo_url_of(r: dict) -> str:
        # this endpoint serializes PascalCase (Name/Url/Enabled); be liberal
        return str(r.get("Url") or r.get("url") or "")

    registered = [r for r in repos if repo_url_of(r) == repo_url
                  and bool(r.get("Enabled", r.get("enabled")))]
    check("repository listed + enabled", bool(registered),
          f"HTTP {status}, {len(repos)} repos, raw={text[:200]}")

    print("== catalog listing (the 'installable' proof) ==")
    status, _, text = http("GET", "/Packages", token=token)
    packages = json.loads(text) if status == 200 else []
    entry = next((p for p in packages if p.get("name") == PACKAGE_NAME), None)
    check("GET /Packages lists DiscoJelly", entry is not None,
          f"HTTP {status}, {len(packages)} packages from all repos")
    if not entry:
        return
    versions = entry.get("versions") or []
    latest = versions[0] if versions else {}
    catalog_version = latest.get("version", "")
    check("catalog entry has sourceUrl + MD5 checksum",
          bool(latest.get("sourceUrl")) and bool(latest.get("checksum")),
          f"sourceUrl={latest.get('sourceUrl')} checksum={latest.get('checksum')}")

    print("== install from catalog ==")
    q = (f"/Packages/Installed/{urllib.parse.quote(PACKAGE_NAME)}"
         f"?assemblyGuid={PLUGIN_GUID}"
         f"&version={urllib.parse.quote(catalog_version)}"
         f"&repositoryUrl={urllib.parse.quote(repo_url, safe='')}")
    status, _, text = http("POST", q, token=token, timeout=180)
    check("POST /Packages/Installed (server downloads + MD5-verifies)",
          status in (204, 200), f"HTTP {status} {text[:120]}")

    # InstallationManager extracts into plugins/<Name>_<version>/ (e.g.
    # DiscoJelly_0.1.0.0/) and writes meta.json alongside the dlls.
    plugins_dir = STATE / "config" / "plugins"

    def dll_extracted() -> bool:
        return any(plugins_dir.glob("DiscoJelly*/Jellyfin.Plugin.DiscoJelly.dll"))

    landed = wait_for(dll_extracted, timeout=90, interval=1)
    dirs = sorted(p.name for p in plugins_dir.glob("DiscoJelly*")) if plugins_dir.exists() else []
    check("package extracted into plugins/<name>_<version>/", landed,
          f"dirs={dirs}")

    print("== restart + verify ==")
    sh(f"docker restart {CONTAINER}")
    if not wait_ready(timeout=120):
        check("server ready after restart", False, "timeout")
        return
    check("server ready after restart", True)

    # the server can be slow to accept logins right after a restart
    # (plugin load + migrations); retry instead of failing on one timeout
    token2 = None
    status = 0
    for _ in range(5):
        status, _, text = http("POST", "/Users/AuthenticateByName",
                               body={"Username": ADMIN_USER, "Pw": ADMIN_PASS},
                               timeout=60)
        token2 = json.loads(text).get("AccessToken") if status == 200 else None
        if token2:
            break
        time.sleep(3)
    check("re-authenticate after restart", bool(token2), f"HTTP {status}")
    if not token2:
        return

    check("plugin loads after catalog install",
          wait_for(lambda: "Loaded plugin: DiscoJelly" in docker_logs(), timeout=60))
    version = plugin_version(token2)
    check("installed version matches catalog version",
          version is not None and norm3(version) == norm3(catalog_version),
          f"installed={version}, catalog={catalog_version}")

    migrated = wait_for(lambda: re.search(r"applied \d+ migration", docker_logs()) is not None,
                        timeout=60)
    check("versioned migrations applied", bool(migrated))

    status, ctype, _ = http("GET", "/web/ConfigurationPage?name=DiscoJelly", token=token2)
    check("config page serves", status == 200 and "text/html" in ctype, f"HTTP {status}")
    logs = docker_logs()
    check("no load-time exceptions",
          not re.search(r"Unhandled exception|FileNotFoundException|TypeLoadException", logs))
    check("plugin reported in logs", PACKAGE_NAME in logs)


def main() -> int:
    ap = argparse.ArgumentParser()
    ap.add_argument("--zip", type=Path, help="release zip to install (zip mode)")
    ap.add_argument("--repository-url",
                    help="Jellyfin repository catalog URL (repository mode, #91)")
    args = ap.parse_args()

    if bool(args.zip) == bool(args.repository_url):
        print("error: pass exactly one of --zip or --repository-url")
        return 2
    if args.zip:
        if not args.zip.is_file():
            print(f"error: {args.zip} not found")
            return 2
        m = re.fullmatch(r"DiscoJelly-(\d+\.\d+\.\d+)\.zip", args.zip.name)
        if not m:
            print(f"error: zip name {args.zip.name!r} does not match DiscoJelly-<version>.zip")
            return 2
        print(f"mode: zip — installing {args.zip} (expect plugin version {m.group(1)})")
    else:
        if not args.repository_url.startswith(("http://", "https://")):
            print("error: --repository-url must be http(s)")
            return 2
        print(f"mode: repository — {args.repository_url}")

    clean_state()
    if args.zip:
        target = STATE / "config" / "plugins" / "DiscoJelly"
        target.mkdir(parents=True, exist_ok=True)
        with zipfile.ZipFile(args.zip) as zf:
            zf.extractall(target)
        print("  extracted into clean state")

    if not boot():
        check("server ready", False, "timeout waiting for /System/Info/Public")
        return finish()

    token = wizard_and_auth()
    if not token:
        return finish()

    if args.zip:
        mode_zip(args.zip, token)
    else:
        mode_repository(args.repository_url, token)
    return finish()


if __name__ == "__main__":
    sys.exit(main())
