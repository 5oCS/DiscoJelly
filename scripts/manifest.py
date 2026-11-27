#!/usr/bin/env python3
"""Generate or validate the DiscoJelly catalog manifest.json.

The manifest is the JSON document a Jellyfin plugin repository serves to
clients. Single source of truth for the version is Directory.Build.props —
the same file the release workflow checks the git tag against.

Usage:
    scripts/manifest.py --output dist/manifest.json     # generate
    scripts/manifest.py --check dist/manifest.json      # validate existing
"""

from __future__ import annotations

import argparse
import json
import re
import sys
from datetime import datetime, timezone
from pathlib import Path

# Jellyfin catalog schema: top-level keys a manifest must carry.
REQUIRED = {"id", "name", "targetAbi", "timestamp", "versions"}

PLUGIN_ID = "08c29809-f890-463d-8f6b-bcfc6a8216b3"
PLUGIN_NAME = "DiscoJelly"
PLUGIN_OVERVIEW = "Unified Discord integration for Jellyfin"
TARGET_ABI = "12.0.0.0"

REPO_ROOT = Path(__file__).resolve().parent.parent
VERSION_RE = re.compile(r"^\d+\.\d+\.\d+$")


def read_version(props_file: Path | None = None) -> str:
    """Parse <Version>x.y.z</Version> from Directory.Build.props."""
    props = props_file or (REPO_ROOT / "Directory.Build.props")
    match = re.search(r"<Version>([^<]+)</Version>", props.read_text(encoding="utf-8"))
    if not match:
        raise ValueError(f"No <Version> element found in {props}")
    return match.group(1).strip()


def build_manifest(plugin_id: str, name: str, version: str, changelog: str) -> dict:
    """Build the manifest document (pure function — unit-testable)."""
    return {
        "id": plugin_id,
        "name": name,
        "overview": PLUGIN_OVERVIEW,
        "targetAbi": TARGET_ABI,
        "timestamp": datetime.now(timezone.utc).strftime("%Y-%m-%dT%H:%M:%SZ"),
        "versions": [
            {
                "version": version,
                "changelog": changelog,
                "targetAbi": TARGET_ABI,
            }
        ],
    }


def validate(manifest: dict) -> list[str]:
    """Return a list of problems; empty list means valid (pure function)."""
    problems: list[str] = []

    missing = REQUIRED - manifest.keys()
    for key in sorted(missing):
        problems.append(f"missing key: {key}")

    if manifest.get("id") != PLUGIN_ID:
        problems.append(f"bad id: {manifest.get('id')!r} (expected {PLUGIN_ID})")

    if manifest.get("name") != PLUGIN_NAME:
        problems.append(f"bad name: {manifest.get('name')!r}")

    versions = manifest.get("versions")
    if not isinstance(versions, list) or not versions:
        problems.append("versions must be a non-empty array")
        return problems

    for entry in versions:
        if not isinstance(entry, dict):
            problems.append(f"bad version entry: {entry!r}")
            continue
        version = entry.get("version", "")
        if not VERSION_RE.fullmatch(version):
            problems.append(f"bad version: {version!r} (want major.minor.patch)")
        if not entry.get("changelog"):
            problems.append(f"version {version}: missing changelog")
        if entry.get("targetAbi") != TARGET_ABI:
            problems.append(f"version {version}: bad targetAbi {entry.get('targetAbi')!r}")

    return problems


def generate(output: Path, changelog: str) -> dict:
    manifest = build_manifest(
        plugin_id=PLUGIN_ID,
        name=PLUGIN_NAME,
        version=read_version(),
        changelog=changelog,
    )
    problems = validate(manifest)
    if problems:
        for problem in problems:
            print(f"error: {problem}", file=sys.stderr)
        raise SystemExit(1)

    output.parent.mkdir(parents=True, exist_ok=True)
    output.write_text(json.dumps(manifest, indent=2) + "\n", encoding="utf-8")
    print(f"wrote {output} (version {manifest['versions'][0]['version']})")
    return manifest


def check(path: Path) -> None:
    manifest = json.loads(path.read_text(encoding="utf-8"))
    problems = validate(manifest)
    if problems:
        for problem in problems:
            print(f"error: {problem}", file=sys.stderr)
        raise SystemExit(1)
    print(f"OK: {path} is a valid {PLUGIN_NAME} manifest")


def main() -> None:
    parser = argparse.ArgumentParser(description=__doc__)
    group = parser.add_mutually_exclusive_group(required=True)
    group.add_argument("--output", type=Path, help="generate manifest to this path")
    group.add_argument("--check", type=Path, help="validate an existing manifest")
    parser.add_argument(
        "--changelog",
        default="See https://github.com/5oCS/DiscoJelly/releases",
        help="changelog text for the generated version entry",
    )
    args = parser.parse_args()

    if args.output:
        generate(args.output, args.changelog)
    else:
        check(args.check)


if __name__ == "__main__":
    main()
