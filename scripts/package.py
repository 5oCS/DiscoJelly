#!/usr/bin/env python3
"""Package the DiscoJelly build output into a Jellyfin-installable zip.

Produces dist/DiscoJelly-<version>.zip containing:
  - Jellyfin.Plugin.DiscoJelly.dll (+ satellite deps NOT provided by Jellyfin)
  - meta.json, manifest.json (if present), LICENSE, README.md

Excludes anything the Jellyfin host already provides (Jellyfin.*, System.*,
Microsoft.* except our own deps) so the plugin zip stays minimal and cannot
shadow host assemblies.

Usage:
    scripts/package.py --output dist
"""

from __future__ import annotations

import argparse
import os
import sys
import time
import zipfile
from pathlib import Path

REPO_ROOT = Path(__file__).resolve().parent.parent
BUILD_OUTPUT = REPO_ROOT / "src" / "Jellyfin.Plugin.DiscoJelly" / "bin" / "Release" / "net10.0"

# Assemblies the Jellyfin host already loads — never ship these.
HOST_PROVIDED_PREFIXES = (
    "Jellyfin.",
    "MediaBrowser.",
    "System.",
    "Microsoft.Extensions.",
    "Microsoft.AspNetCore.",
    "Microsoft.Data.Sqlite",  # native SQLite comes from the host (M5)
    "netstandard",
    "mscorlib",
    "WindowsBase",
)

# Always ship, regardless of prefix rules.
ALWAYS_SHIP = (
    "Jellyfin.Plugin.DiscoJelly.dll",
    "Jellyfin.Plugin.DiscoJelly.pdb",
)

# Top-level repo files bundled into every zip.
DOC_FILES = ("LICENSE", "README.md", "THIRD-PARTY-NOTICES.txt")
# Plugin metadata bundled if present.
META_FILES = ("meta.json", "manifest.json")


def read_version() -> str:
    import re

    props = REPO_ROOT / "Directory.Build.props"
    match = re.search(r"<Version>([^<]+)</Version>", props.read_text(encoding="utf-8"))
    if not match:
        raise ValueError(f"No <Version> element found in {props}")
    return match.group(1).strip()


def should_ship(name: str) -> bool:
    """Decide whether a build-output file belongs in the plugin zip."""
    if name in ALWAYS_SHIP:
        return True
    if not name.endswith((".dll", ".pdb", ".json")):
        return False
    if name.endswith(".deps.json") or name.endswith(".runtimeconfig.json"):
        return False
    return not name.startswith(HOST_PROVIDED_PREFIXES)


def collect_files(build_dir: Path) -> list[tuple[Path, str]]:
    """Return (source_path, arcname) pairs for the zip."""
    if not build_dir.is_dir():
        raise SystemExit(f"error: build output not found: {build_dir} (run dotnet build -c Release first)")

    entries: list[tuple[Path, str]] = []
    seen: set[str] = set()

    def add(source: Path, arcname: str) -> None:
        if arcname not in seen:
            seen.add(arcname)
            entries.append((source, arcname))

    for path in sorted(build_dir.iterdir()):
        if path.is_file() and should_ship(path.name):
            add(path, path.name)

    for name in META_FILES:
        # manifest.json is generated into dist/ by manifest.py before packaging.
        for candidate in (build_dir / name, REPO_ROOT / "dist" / name):
            if candidate.is_file():
                add(candidate, name)
                break

    missing_docs = [name for name in DOC_FILES if not (REPO_ROOT / name).is_file()]
    if missing_docs:
        # M7.5 compliance: LICENSE / README / THIRD-PARTY-NOTICES are
        # requirements, not best-effort extras — refuse to ship without them.
        raise SystemExit(f"error: required documentation missing: {missing_docs}")
    for name in DOC_FILES:
        add(REPO_ROOT / name, name)

    if not any(arcname == "Jellyfin.Plugin.DiscoJelly.dll" for _, arcname in entries):
        raise SystemExit("error: Jellyfin.Plugin.DiscoJelly.dll missing from build output")

    return entries


def zip_date_time(entry: Path) -> tuple[int, ...]:
    """Entry timestamp: SOURCE_DATE_EPOCH when set (reproducible builds,
    M7.2), otherwise the source file's mtime (local convenience)."""
    epoch = os.environ.get("SOURCE_DATE_EPOCH")
    if epoch:
        return time.gmtime(int(epoch))[:6]
    return time.localtime(entry.stat().st_mtime)[:6]


def build_zip(entries: list[tuple[Path, str]], dest: Path) -> Path:
    dest.parent.mkdir(parents=True, exist_ok=True)
    with zipfile.ZipFile(dest, "w", compression=zipfile.ZIP_DEFLATED) as zf:
        for source, arcname in entries:
            info = zipfile.ZipInfo(arcname, date_time=zip_date_time(source))
            info.compress_type = zipfile.ZIP_DEFLATED
            info.external_attr = 0o644 << 16
            zf.writestr(info, source.read_bytes())
    return dest


def main() -> None:
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--output", type=Path, default=REPO_ROOT / "dist", help="output directory")
    parser.add_argument("--build-dir", type=Path, default=BUILD_OUTPUT, help="build output to package")
    args = parser.parse_args()

    version = read_version()
    entries = collect_files(args.build_dir)
    dest = args.output / f"DiscoJelly-{version}.zip"
    build_zip(entries, dest)

    print(f"wrote {dest}")
    print(f"  version:  {version}")
    print(f"  entries:  {len(entries)}")
    for _, arcname in entries:
        print(f"    - {arcname}")


if __name__ == "__main__":
    main()
