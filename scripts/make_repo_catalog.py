#!/usr/bin/env python3
"""Generate a Jellyfin *plugin repository catalog* from a release zip.

This is the file you paste into Dashboard -> Plugins -> Repositories.
It is NOT the plugin manifest.json that ships inside the zip — Jellyfin's
repository endpoint deserializes a JSON **array of packages**
(MediaBrowser.Model.Updates.PackageInfo), each with versions[] carrying
sourceUrl + an MD5 checksum of the zip (Emby.Server.Implementations.
Updates.InstallationManager verifies it with MD5 before extracting).

Schema reference: https://repo.jellyfin.org/files/plugin/manifest.json
(the official Jellyfin catalog) and MediaBrowser.Model/Updates/*.cs.

Usage:
    python3 scripts/make_repo_catalog.py \\
        --zip dist/DiscoJelly-0.1.0.zip \\
        --source-url https://github.com/5oCS/DiscoJelly/releases/download/v0.1.0/DiscoJelly-0.1.0.zip \\
        --output dist/repository.json
"""
from __future__ import annotations

import argparse
import hashlib
import json
import os
import re
import sys
import tempfile
import zipfile
from datetime import datetime, timezone
from pathlib import Path

GUID_RE = re.compile(r"^[0-9a-fA-F]{8}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-"
                     r"[0-9a-fA-F]{4}-[0-9a-fA-F]{12}$")


def four_part(version: str) -> str:
    """Pad a semver-ish version to the 4-part form Jellyfin catalogs use."""
    parts = version.split(".")
    if not 1 <= len(parts) <= 4 or not all(p.isdigit() for p in parts):
        raise ValueError(f"invalid version {version!r}")
    while len(parts) < 4:
        parts.append("0")
    return ".".join(parts)


def epoch_iso(epoch: int) -> str:
    return datetime.fromtimestamp(epoch, tz=timezone.utc).strftime("%Y-%m-%dT%H:%M:%SZ")


def read_manifest(zf: zipfile.ZipFile) -> dict:
    try:
        raw = zf.read("manifest.json")
    except KeyError:
        raise SystemExit("error: zip has no manifest.json at its root") from None
    manifest = json.loads(raw)
    for key in ("id", "name", "overview", "targetAbi", "versions"):
        if key not in manifest:
            raise SystemExit(f"error: manifest.json missing {key!r}")
    if not GUID_RE.match(str(manifest["id"])):
        raise SystemExit(f"error: manifest id {manifest['id']!r} is not a GUID")
    if not manifest["versions"] or "version" not in manifest["versions"][0]:
        raise SystemExit("error: manifest.json has no versions[0].version")
    return manifest


def build_catalog(zip_path: Path, source_url: str, owner: str, category: str,
                  description: str | None, changelog: str | None) -> list:
    md5 = hashlib.md5(zip_path.read_bytes()).hexdigest()
    with zipfile.ZipFile(zip_path) as zf:
        manifest = read_manifest(zf)

    # timestamp: SOURCE_DATE_EPOCH (reproducible builds) -> manifest -> zip mtime
    if os.environ.get("SOURCE_DATE_EPOCH"):
        timestamp = epoch_iso(int(os.environ["SOURCE_DATE_EPOCH"]))
    elif manifest.get("timestamp"):
        timestamp = str(manifest["timestamp"])
    else:
        timestamp = epoch_iso(int(zip_path.stat().st_mtime))

    base_version = str(manifest["versions"][0]["version"])
    version = four_part(base_version)
    overview = str(manifest["overview"])

    entry = {
        "guid": str(manifest["id"]).lower(),
        "name": str(manifest["name"]),
        "description": description or overview,
        "overview": overview,
        "owner": owner,
        "category": category,
        "versions": [{
            "version": version,
            "changelog": changelog or str(
                manifest["versions"][0].get("changelog") or ""),
            "targetAbi": str(manifest["targetAbi"]),
            "sourceUrl": source_url,
            "checksum": md5,
            "timestamp": timestamp,
        }],
    }
    return [entry]


def selftest() -> int:
    failures: list[str] = []

    # An ambient SOURCE_DATE_EPOCH (exported for a release build) would leak
    # into every build_catalog() call and flip the timestamp assertions.
    ambient_epoch = os.environ.pop("SOURCE_DATE_EPOCH", None)

    def expect(cond: bool, msg: str) -> None:
        if not cond:
            failures.append(msg)

    expect(four_part("0.1.0") == "0.1.0.0", "pad 3-part")
    expect(four_part("1.2") == "1.2.0.0", "pad 2-part")
    expect(four_part("1.2.3.4") == "1.2.3.4", "keep 4-part")
    try:
        four_part("abc")
        expect(False, "reject non-numeric version")
    except ValueError:
        pass

    with tempfile.TemporaryDirectory() as tmp:
        tmp_path = Path(tmp)
        zip_path = tmp_path / "DiscoJelly-9.9.9.zip"
        manifest = {
            "id": "08c29809-f890-463d-8f6b-bcfc6a8216b3",
            "name": "DiscoJelly",
            "overview": "Unified Discord integration for Jellyfin",
            "targetAbi": "12.0.0.0",
            "timestamp": "2026-12-01T00:00:00Z",
            "versions": [{"version": "9.9.9", "changelog": "test"}],
        }
        with zipfile.ZipFile(zip_path, "w") as zf:
            zf.writestr("manifest.json", json.dumps(manifest))
            zf.writestr("Jellyfin.Plugin.DiscoJelly.dll", b"\x4d\x5a fake")

        catalog = build_catalog(zip_path, "https://example.invalid/DiscoJelly-9.9.9.zip",
                                owner="5oCS", category="General",
                                description=None, changelog=None)
        expect(isinstance(catalog, list), "top level is an array")
        pkg = catalog[0]
        expect(pkg["guid"] == "08c29809-f890-463d-8f6b-bcfc6a8216b3", "guid passthrough")
        for key in ("name", "description", "overview", "owner", "category", "versions"):
            expect(key in pkg, f"package key {key}")
        ver = pkg["versions"][0]
        for key in ("version", "changelog", "targetAbi", "sourceUrl", "checksum", "timestamp"):
            expect(key in ver, f"version key {key}")
        expect(ver["version"] == "9.9.9.0", "4-part version in catalog")
        expect(ver["checksum"] == hashlib.md5(zip_path.read_bytes()).hexdigest(),
               "checksum is md5 of the zip")
        expect(ver["sourceUrl"] == "https://example.invalid/DiscoJelly-9.9.9.zip",
               "sourceUrl passthrough")
        expect(ver["timestamp"] == "2026-12-01T00:00:00Z", "manifest timestamp fallback")

        # SOURCE_DATE_EPOCH wins over the manifest timestamp
        os.environ["SOURCE_DATE_EPOCH"] = "1700000000"
        try:
            cat2 = build_catalog(zip_path, "https://x.invalid/z.zip",
                                 owner="o", category="c",
                                 description=None, changelog="cl")
            expect(cat2[0]["versions"][0]["timestamp"] == "2023-11-14T22:13:20Z",
                   "SOURCE_DATE_EPOCH wins")
            expect(cat2[0]["versions"][0]["changelog"] == "cl", "changelog override")
        finally:
            del os.environ["SOURCE_DATE_EPOCH"]

        # a zip without manifest.json must fail loudly
        bad_zip = tmp_path / "bad.zip"
        with zipfile.ZipFile(bad_zip, "w") as zf:
            zf.writestr("readme.txt", "no manifest")
        try:
            with zipfile.ZipFile(bad_zip) as zf:
                read_manifest(zf)
            expect(False, "missing manifest must raise")
        except SystemExit:
            pass

        # output must be stable (same inputs -> same bytes)
        out1 = json.dumps(catalog, indent=4) + "\n"
        out2 = json.dumps(build_catalog(zip_path, "https://example.invalid/DiscoJelly-9.9.9.zip",
                                        owner="5oCS", category="General",
                                        description=None, changelog=None), indent=4) + "\n"
        expect(out1 == out2, "deterministic output")

    for f in failures:
        print(f"FAIL: {f}")
    print(f"make_repo_catalog selftest: {'OK' if not failures else f'{len(failures)} FAILURES'}")
    if ambient_epoch is not None:
        os.environ["SOURCE_DATE_EPOCH"] = ambient_epoch
    return 1 if failures else 0


def main() -> int:
    if "--selftest" in sys.argv:
        return selftest()

    ap = argparse.ArgumentParser(description=__doc__)
    ap.add_argument("--zip", required=True, type=Path, help="release zip (DiscoJelly-<ver>.zip)")
    ap.add_argument("--source-url", required=True,
                    help="public URL the server will download this exact zip from")
    ap.add_argument("--output", required=True, type=Path)
    ap.add_argument("--owner", default="5oCS")
    ap.add_argument("--category", default="General")
    ap.add_argument("--description", default=None)
    ap.add_argument("--changelog", default=None)
    args = ap.parse_args()

    if not args.zip.is_file():
        print(f"error: {args.zip} not found", file=sys.stderr)
        return 2
    if not args.source_url.startswith(("http://", "https://")):
        print("error: --source-url must be http(s)", file=sys.stderr)
        return 2

    catalog = build_catalog(args.zip, args.source_url, args.owner, args.category,
                            args.description, args.changelog)
    args.output.parent.mkdir(parents=True, exist_ok=True)
    args.output.write_text(json.dumps(catalog, indent=4) + "\n")
    pkg = catalog[0]
    ver = pkg["versions"][0]
    print(f"wrote {args.output}: {pkg['name']} {ver['version']} "
          f"md5={ver['checksum']} targetAbi={ver['targetAbi']}")
    return 0


if __name__ == "__main__":
    sys.exit(main())
