#!/usr/bin/env python3
"""Prove the README command table matches the registered command surface (M7.4 / #64).

Source of truth: every `new CommandDefinition("<name>", ...)` literal in
src/**.cs (slash commands) plus every `RegisterComponent("<id>", ...)` literal
(component routes, dispatched but never published to Discord).

The README must document each publishable slash command exactly once as a
backticked `/name` token inside a code span of a table row; component ids
(`dj-*`) must also appear somewhere in the README so button flows are
discoverable. Exit 1 on any mismatch.

Usage:
    python3 scripts/check_readme_commands.py            # verify README vs source
    python3 scripts/check_readme_commands.py --selftest # unit tests (plain python)
"""

from __future__ import annotations

import argparse
import re
import sys
from pathlib import Path

REPO_ROOT = Path(__file__).resolve().parent.parent
SRC = REPO_ROOT / "src"
README = REPO_ROOT / "README.md"

DEFINITION_RE = re.compile(
    r'(?:new CommandDefinition|CommandDefinition\.With)\(\s*"([^"]+)"', re.S)
COMPONENT_RE = re.compile(r'RegisterComponent\(\s*"([^"]+)"', re.S)

# Slash commands live in one table (rows look like: | `/play` | ... |)
# Bare names since issue #97 removed the `discojelly-` prefix; the leading
# slash is required so config-field spans (`SsoEnabled`) and component ids
# (`dj-onb-approve`) are never mistaken for commands.
README_COMMAND_RE = re.compile(r"\|\s*`/([a-z0-9][a-z0-9:._-]*)`\s*\|")
README_ANY_COMMAND_RE = re.compile(r"`/([a-z0-9][a-z0-9:._-]*)`")


def source_commands(root: Path = SRC) -> set[str]:
    names: set[str] = set()
    for path in sorted(root.rglob("*.cs")):
        text = path.read_text(encoding="utf-8")
        # CommandRegistry itself defines the component overload with a
        # variable first argument — skip the infrastructure definition.
        for match in DEFINITION_RE.finditer(text):
            name = match.group(1)
            if name == "component":
                continue
            names.add(name)
    return names


DJ_LITERAL_RE = re.compile(r'"(dj-[a-z0-9-]+)"')
COLON_LITERAL_RE = re.compile(r'"(discojelly:[^"{}]+)"')


def component_key(component_id: str) -> str:
    """Stable documentation key: strip any `{...}` template part, trim."""
    return component_id.split("{", 1)[0].rstrip(":")


def source_components(root: Path = SRC) -> set[str]:
    """Component ids from direct RegisterComponent literals AND from consts
    (e.g. OnboardingDelivery.ApproveCustomId = "dj-onb-approve") — any
    `dj-*` or colon-namespaced `discojelly:*` string literal in src/."""
    ids: set[str] = set()
    for path in sorted(root.rglob("*.cs")):
        text = path.read_text(encoding="utf-8")
        ids.update(COMPONENT_RE.findall(text))
        ids.update(DJ_LITERAL_RE.findall(text))
        ids.update(COLON_LITERAL_RE.findall(text))
    return {component_key(i) for i in ids}


def verify(readme_text: str, commands: set[str],
           components: set[str]) -> list[str]:
    problems: list[str] = []
    table = set(README_COMMAND_RE.findall(readme_text))
    anywhere = {name.lstrip("/") for name in README_ANY_COMMAND_RE.findall(readme_text)}

    missing_rows = sorted(commands - table)
    if missing_rows:
        problems.append(f"registered command missing from README table: {missing_rows}")
    stale_rows = sorted(table - commands)
    if stale_rows:
        problems.append(f"README table row with no registered command: {stale_rows}")
    missing_mentions = sorted(commands - anywhere)
    if missing_mentions:
        problems.append(f"command never mentioned in README: {missing_mentions}")

    # Component routes: every component key must appear somewhere in the
    # README (as substring — ids like discojelly:privacy:public are tokens,
    # not table rows).
    for key in sorted(components):
        if key not in readme_text:
            problems.append(f"component route not documented in README: {key}")
    return problems


def selftest() -> int:
    failures = 0

    def expect(condition: bool, label: str) -> None:
        nonlocal failures
        if not condition:
            failures += 1
            print(f"  [FAIL] {label}")
        else:
            print(f"  [ok] {label}")

    commands = {"discojelly-ping", "discojelly-help"}
    components = {"dj-onb-approve"}
    good = ("| `/discojelly-ping` | x |\n| `/discojelly-help` | x |\n"
            "buttons `dj-onb-approve`\n")
    expect(verify(good, commands, components) == [], "matching README passes")

    bad_missing = "| `/discojelly-ping` | x |\nbuttons `dj-onb-approve`\n"
    problems = verify(bad_missing, commands, components)
    expect(any("discojelly-help" in p for p in problems),
           "undocumented command reported")

    bad_stale = good + "| `/discojelly-gone` | x |\n"
    problems = verify(bad_stale, commands, components)
    expect(any("discojelly-gone" in p for p in problems),
           "stale README row reported")

    problems = verify(good, commands, {"dj-onb-approve", "dj-gam-foo"})
    expect(any("dj-gam-foo" in p for p in problems),
           "undocumented component route reported")

    # The real README must verify against the real source (guards the repo,
    # not just the function).
    real_problems = verify(README.read_text(encoding="utf-8"),
                           source_commands(), source_components())
    for problem in real_problems:
        print(f"  [FAIL] real README: {problem}")
    expect(not real_problems,
            f"real README matches source ({len(source_commands())} commands)")
    if real_problems:
        failures += len(real_problems)

    print(f"selftest: {'FAILED' if failures else 'passed'} ({failures} failures)")
    return 1 if failures else 0


def main() -> None:
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--selftest", action="store_true")
    args = parser.parse_args()

    if args.selftest:
        sys.exit(selftest())

    commands = source_commands()
    components = source_components()
    problems = verify(README.read_text(encoding="utf-8"), commands, components)
    for problem in problems:
        print(f"::error::{problem}")
    if problems:
        sys.exit(1)
    print(f"OK: README documents all {len(commands)} registered commands "
          f"and {len(components)} component routes")


if __name__ == "__main__":
    main()
