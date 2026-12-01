#!/usr/bin/env python3
"""Generate the release body from issues closed since the previous tag (M7.2 / #62).

Reads closed issues + merged pull requests opened after `--since` (or all of
them for the first release) and renders a markdown changelog grouped by the
milestone tag found in the title ([Mn] prefix) — falling back to an
"Other changes" bucket.

Usage:
    scripts/changelog.py v0.1.0                       # issues since v0.0.1 (needs GITHUB_TOKEN)
    scripts/changelog.py v0.1.0 --since ""            # first release: everything
    scripts/changelog.py --selftest                  # plain-python unit tests

Environment:
    GITHUB_TOKEN / GH_TOKEN   API auth (needed for private repos)
    GITHUB_REPOSITORY        owner/repo (default 5oCS/DiscoJelly)
"""

from __future__ import annotations

import argparse
import json
import os
import re
import sys
import urllib.request
from pathlib import Path

REPO_ROOT = Path(__file__).resolve().parent.parent
DEFAULT_REPO = "5oCS/DiscoJelly"

MILESTONE_RE = re.compile(r"\[M(\d+)(?:\.\d+)?\]")
MILESTONE_NAMES = {
    0: "M0 — Scaffold", 1: "M1 — Bot core", 2: "M2 — Discord SSO",
    3: "M3 — Rich Presence", 4: "M4 — Music in voice", 5: "M5 — Gamification",
    6: "M6 — Accounts & onboarding", 7: "M7 — Release engineering",
}


def render(issues: list[dict], version: str) -> str:
    """Pure function: closed issue dicts -> markdown release body."""
    lines = [f"## DiscoJelly {version}", ""]
    if not issues:
        lines += ["_No issues recorded for this release._", ""]
        return "\n".join(lines)

    buckets: dict[int, list[dict]] = {}
    other: list[dict] = []
    for issue in issues:
        title = issue.get("title", "").strip()
        match = MILESTONE_RE.search(title)
        if match:
            buckets.setdefault(int(match.group(1)), []).append(issue)
        else:
            other.append(issue)

    for number in sorted(buckets):
        name = MILESTONE_NAMES.get(number, f"M{number}")
        lines.append(f"### {name}")
        lines.append("")
        for issue in buckets[number]:
            lines.append(f"- {title_of(issue)} (#{issue['number']})")
        lines.append("")
    if other:
        lines.append("### Other changes")
        lines.append("")
        for issue in other:
            lines.append(f"- {title_of(issue)} (#{issue['number']})")
        lines.append("")
    return "\n".join(lines)


def title_of(issue: dict) -> str:
    """Strip the [Mn.x] prefix noise for the changelog line, keep it human."""
    title = issue.get("title", "").strip()
    return re.sub(r"^\[M\d+(?:\.\d+)?\]\s*", "", title)


def fetch(repo: str, token: str | None, since_tag: str) -> list[dict]:
    """Fetch issues+PRs closed after `since_tag` (empty string = all closed)."""
    headers = {"Accept": "application/vnd.github+json",
               "User-Agent": "discojelly-changelog"}
    if token:
        headers["Authorization"] = f"Bearer {token}"

    since_ts = tag_timestamp(repo, since_tag, token) if since_tag else None

    results: list[dict] = []
    page = 1
    while True:
        url = (f"https://api.github.com/repos/{repo}/issues"
               f"?state=closed&per_page=100&page={page}")
        req = urllib.request.Request(url, headers=headers)
        with urllib.request.urlopen(req) as response:
            batch = json.load(response)
        if not batch:
            break
        for item in batch:
            if "pull_request" in item:
                continue  # changelog covers issues; merges ride the PR title
            closed = item.get("closed_at") or ""
            if since_ts and closed <= since_ts:
                continue
            results.append(item)
        page += 1
    return results


def tag_timestamp(repo: str, tag: str, token: str | None) -> str | None:
    """ISO timestamp of the tag's commit, or None if the tag doesn't exist."""
    headers = {"Accept": "application/vnd.github+json", "User-Agent": "discojelly-changelog"}
    if token:
        headers["Authorization"] = f"Bearer {token}"
    try:
        url = f"https://api.github.com/repos/{repo}/git/ref/tags/{tag}"
        req = urllib.request.Request(url, headers=headers)
        with urllib.request.urlopen(req) as response:
            ref = json.load(response)
        sha = ref["object"]["sha"]
        if ref["object"]["type"] == "tag":  # annotated tag: dereference
            req = urllib.request.Request(
                f"https://api.github.com/repos/{repo}/git/tags/{sha}", headers=headers)
            with urllib.request.urlopen(req) as response:
                sha = json.load(response)["object"]["sha"]
        req = urllib.request.Request(
            f"https://api.github.com/repos/{repo}/git/commits/{sha}", headers=headers)
        with urllib.request.urlopen(req) as response:
            commit = json.load(response)
        return commit["committer"]["date"]
    except Exception as error:  # noqa: BLE001 — unknown tag = first release
        print(f"note: no timestamp for {tag} ({error}); changelog covers all closed issues",
              file=sys.stderr)
        return None


def selftest() -> int:
    failures = 0

    def expect(condition: bool, label: str) -> None:
        nonlocal failures
        if not condition:
            failures += 1
            print(f"  [FAIL] {label}")
        else:
            print(f"  [ok] {label}")

    body = render([], "v0.1.0")
    expect("_No issues recorded for this release._" in body,
           "empty issue list renders placeholder")

    issues = [
        {"number": 61, "title": "[M7.1] Central versioning + tag enforcement"},
        {"number": 54, "title": "[M6.1] SQLite account linking"},
        {"number": 99, "title": "Unrelated chore"},
    ]
    body = render(issues, "v0.1.0")
    expect("M7 — Release engineering" in body, "M7 bucket exists")
    expect("M6 — Accounts & onboarding" in body, "M6 bucket exists")
    expect("Central versioning + tag enforcement" in body and "[M7.1]" not in body,
           "milestone prefix stripped from entry")
    expect("Unrelated chore" in body, "unprefixed issue lands in Other changes")
    # Order: milestone buckets ascending, "Other changes" last.
    expect(body.index("M6 —") < body.index("M7 —") < body.index("Other changes"),
           "buckets ordered, other changes last")
    expect(f"## DiscoJelly v0.1.0" in body, "title contains the version")
    # Every entry links its issue number.
    expect(body.count("(#") == 3, "all three issues referenced once")

    print(f"selftest: {'FAILED' if failures else 'passed'} ({failures} failures)")
    return 1 if failures else 0


def main() -> None:
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("version", nargs="?",
                        help="version being released (for the title)")
    parser.add_argument("--since", default=None,
                        help="previous tag to scope issues to (default: previous v* tag guess '' = all)")
    parser.add_argument("--repo", default=os.environ.get("GITHUB_REPOSITORY", DEFAULT_REPO))
    parser.add_argument("--selftest", action="store_true")
    args = parser.parse_args()

    if args.selftest:
        sys.exit(selftest())
    if not args.version:
        parser.error("version is required (or use --selftest)")

    token = os.environ.get("GITHUB_TOKEN") or os.environ.get("GH_TOKEN")
    since = args.since if args.since is not None else ""
    issues = fetch(args.repo, token, since)
    sys.stdout.write(render(issues, args.version))


if __name__ == "__main__":
    main()
