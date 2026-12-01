#!/usr/bin/env python3
"""Enforce that the release tag matches Directory.Build.props (M7.1 / #61).

Single source of truth for the version is the <Version> property in
Directory.Build.props — AssemblyVersion/FileVersion/InformationalVersion are
derived from it at build time, the manifest reads it, and package.py names
the zip from it. A git tag that disagrees with it must fail the release at
step 1, loudly.

Usage:
    scripts/check_version.py v1.2.3                 # validate a tag (exit 1 on error)
    scripts/check_version.py v1.2.3 --props P       # validate against a specific props file
    scripts/check_version.py --selftest             # run the unit tests (plain python, no deps)
"""

from __future__ import annotations

import argparse
import re
import sys
from pathlib import Path

REPO_ROOT = Path(__file__).resolve().parent.parent
TAG_RE = re.compile(r"^v(\d+\.\d+\.\d+)$")


def read_props_version(props_file: Path | None = None) -> str:
    """Parse <Version>x.y.z</Version> from Directory.Build.props."""
    props = props_file or (REPO_ROOT / "Directory.Build.props")
    match = re.search(r"<Version>([^<]+)</Version>", props.read_text(encoding="utf-8"))
    if not match:
        raise ValueError(f"No <Version> element found in {props}")
    return match.group(1).strip()


def check(tag: str, props_version: str) -> list[str]:
    """Return validation errors; empty list means the tag is acceptable."""
    errors: list[str] = []
    match = TAG_RE.fullmatch(tag)
    if not match:
        errors.append(f"malformed tag: {tag!r} (want vX.Y.Z)")
    elif match.group(1) != props_version:
        errors.append(
            f"tag {tag} != Directory.Build.props Version {props_version}")
    return errors


def selftest() -> int:
    """Plain-python unit tests (no test framework needed in CI)."""
    cases: list[tuple[str, str, bool]] = [
        ("v0.1.0", "0.1.0", True),    # matching tag passes
        ("v0.1.0", "0.0.1", False),   # mismatch fails
        ("0.1.0", "0.1.0", False),    # missing v prefix fails
        ("v0.1", "0.1", False),        # short-form semver fails (want X.Y.Z)
        ("v0.1.0-rc1", "0.1.0", False),  # pre-release suffix not allowed
        ("vX.Y.Z", "X.Y.Z", False),    # non-numeric fails
        ("", "", False),              # empty fails
    ]
    failures = 0
    for tag, version, expect_ok in cases:
        errors = check(tag, version)
        ok = not errors
        status = "ok" if ok == expect_ok else "FAIL"
        if ok != expect_ok:
            failures += 1
        print(f"  [{status}] check({tag!r}, {version!r}) -> {errors}")

    # read_props_version against the real file must yield a semver triple.
    real = read_props_version()
    if not TAG_RE.fullmatch(f"v{real}"):
        print(f"  [FAIL] read_props_version() = {real!r} is not X.Y.Z")
        failures += 1
    else:
        print(f"  [ok] read_props_version() = {real}")

    # A matching tag for the CURRENT props version must pass end-to-end.
    if check(f"v{real}", real):
        print(f"  [FAIL] current props version {real} rejects its own tag")
        failures += 1
    else:
        print(f"  [ok] v{real} matches current props")

    print(f"selftest: {'FAILED' if failures else 'passed'} "
          f"({len(cases) + 2} checks, {failures} failures)")
    return 1 if failures else 0


def main() -> None:
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("tag", nargs="?", help="release tag, e.g. v0.1.0")
    parser.add_argument("--props", type=Path, default=None,
                        help="props file (default: repo root Directory.Build.props)")
    parser.add_argument("--selftest", action="store_true",
                        help="run the embedded unit tests and exit")
    args = parser.parse_args()

    if args.selftest:
        sys.exit(selftest())

    if not args.tag:
        parser.error("tag is required (or use --selftest)")

    errors = check(args.tag, read_props_version(args.props))
    for error in errors:
        print(f"::error::{error}")
    if errors:
        sys.exit(1)
    print(f"OK: tag {args.tag} matches Directory.Build.props "
          f"({read_props_version(args.props)})")


if __name__ == "__main__":
    main()
