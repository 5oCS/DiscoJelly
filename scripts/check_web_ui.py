#!/usr/bin/env python3
"""Static checks for the DiscoJelly dashboard UI (Web/).

Guards against the two defect classes that shipped to users once:

1. Milestone markers (M0-M7) leaking into the admin-facing UI — the
   development milestone names must never render in (or be committed to)
   the user-facing pages.
2. Top-level stray code in config.js — the Gamification section of
   applyConfig once ended up *after* the export default function's
   closing brace, so the module threw `ReferenceError: view is not
   defined` at import and the entire controller (save, test connection,
   viewshow) silently died. Also verifies every element id the
   controller reaches for exists in the page markup.

Usage:
    scripts/check_web_ui.py            # check the real Web/ files
    scripts/check_web_ui.py --selftest # run fixture-based self checks
"""

from __future__ import annotations

import argparse
import re
import sys
import tempfile
from pathlib import Path

WEB_DIR = Path(__file__).resolve().parent.parent / "src" / "Jellyfin.Plugin.DiscoJelly" / "Web"
MILESTONE_RE = re.compile(r"\bM[0-7](?:\.\d+)?\b")


def strip_line_comment(line: str) -> str:
    """Remove a // comment (the Web files never nest // in strings)."""
    idx = line.find("//")
    return line if idx < 0 else line[:idx]


def check_milestone_tokens(web_dir: Path) -> list[str]:
    errors = []
    for path in sorted(web_dir.glob("*")):
        if path.suffix not in (".html", ".js"):
            continue
        for lineno, line in enumerate(path.read_text(encoding="utf-8").splitlines(), 1):
            if MILESTONE_RE.search(line):
                errors.append(
                    f"{path.name}:{lineno}: milestone marker in UI source: {line.strip()!r}")
    return errors


def check_config_structure(config_js: Path) -> list[str]:
    errors = []
    src = config_js.read_text(encoding="utf-8")

    if "export default function (view)" not in src:
        errors.append(f"{config_js.name}: export default function (view) not found")
        return errors

    depth = 0
    for lineno, raw in enumerate(src.splitlines(), 1):
        code = strip_line_comment(raw)
        if depth == 0 and re.search(r"\b(view|config)\.", code) \
                and "export default" not in code:
            errors.append(
                f"{config_js.name}:{lineno}: top-level reference to view/config "
                f"(stray code outside the export default function): {raw.strip()!r}")
        depth += code.count("{") - code.count("}")
    if depth != 0:
        errors.append(f"{config_js.name}: unbalanced braces (final depth {depth})")
    return errors


def check_element_ids(config_js: Path, config_page: Path) -> list[str]:
    errors = []
    js = config_js.read_text(encoding="utf-8")
    html = config_page.read_text(encoding="utf-8")
    ids = sorted(set(re.findall(r"querySelector\('#([A-Za-z0-9_-]+)'\)", js)))
    for element_id in ids:
        if f'id="{element_id}"' not in html:
            errors.append(
                f"config.js references #{element_id} but configPage.html has no "
                f'id="{element_id}"')
    return errors


def check_route_imports(web_dir: Path, plugin_cs: Path) -> list[str]:
    """Every `configurationpage?name=X` import must be a registered page.

    config.js once imported './validateAchievements.js' as a relative
    specifier; only registered plugin pages are served under /web/, so the
    404 rejected the module graph and the controller never bound.
    """
    errors = []
    if not plugin_cs.exists():
        return [f"{plugin_cs} not found"]
    registrations = set(re.findall(r'Name = (?:Name \+ )?"([^"]+)"',
                                   plugin_cs.read_text(encoding="utf-8")))
    registrations |= {"DiscoJelly", "DiscoJelly.js", "DiscoJelly.validate.js"}
    for path in sorted(web_dir.glob("*.js")):
        for name in re.findall(r"name=([A-Za-z0-9._]+)", path.read_text(encoding="utf-8")):
            # registered as Name + ".js" style concatenations
            candidates = {name, name.removeprefix("DiscoJelly")}
            if not (candidates & registrations or name in registrations):
                errors.append(
                    f"{path.name}: imports configurationpage?name={name} "
                    f"but Plugin.cs does not register that page")
        # relative JS imports can never resolve (no static file serving)
        for spec in re.findall(r"from\s+'(\./[^']+)'", path.read_text(encoding="utf-8")) + \
                re.findall(r"import\('(\./[^']+)'\)", path.read_text(encoding="utf-8")):
            errors.append(
                f"{path.name}: relative import {spec!r} 404s under /web/ "
                f"— use the ConfigurationPage route instead")
    return errors


def run_checks(web_dir: Path, plugin_cs: Path | None = None) -> list[str]:
    errors = check_milestone_tokens(web_dir)
    errors += check_config_structure(web_dir / "config.js")
    errors += check_element_ids(web_dir / "config.js", web_dir / "configPage.html")
    errors += check_route_imports(
        web_dir, plugin_cs or web_dir.parent / "Plugin.cs")
    return errors


def selftest() -> int:
    failures = []

    def expect(errors: list[str], condition: bool, label: str) -> None:
        if not condition:
            failures.append(f"{label}: errors={errors!r}")

    # Like check_readme_commands: the selftest also proves the real files
    # pass, so a single CI line gates fixtures + the actual Web/ sources.
    if WEB_DIR.is_dir():
        real = run_checks(WEB_DIR)
        expect(real, not real, "real Web/ files must be clean")
        if not real:
            print("  [ok] real Web/ files clean")
    else:
        failures.append(f"real Web/ dir missing: {WEB_DIR}")

    with tempfile.TemporaryDirectory() as tmp:
        web = Path(tmp)
        plugin_cs = web / "Plugin.cs"
        plugin_cs.write_text(
            'Name = Name + ".js",\nName = Name + ".validate.js",\n',
            encoding="utf-8")
        good_js = (
            "export default function (view) {\n"
            "    const el = view.querySelector('#Foo');\n"
            "    function apply(config) {\n"
            "        view.querySelector('#Foo').value = config.Foo || '';\n"
            "    }\n"
            "}\n")
        (web / "config.js").write_text(good_js, encoding="utf-8")
        (web / "configPage.html").write_text('<input id="Foo" />',
                                          encoding="utf-8")
        clean = run_checks(web, plugin_cs)
        expect(clean, not clean, "clean fixture must pass")

        # Regression 1: stray top-level code after the export close.
        bad_js = good_js + "        view.querySelector('#Foo').value = config.Foo;\n"
        (web / "config.js").write_text(bad_js, encoding="utf-8")
        errs = run_checks(web, plugin_cs)
        expect(errs, any("top-level reference" in e for e in errs),
               "stray top-level code must fail")

        # Regression 2: milestone marker in a rendered badge.
        (web / "config.js").write_text(good_js, encoding="utf-8")
        (web / "configPage.html").write_text(
            '<summary>Bot <span class="secondaryText">\u2014 M1</span></summary>',
            encoding="utf-8")
        errs = run_checks(web, plugin_cs)
        expect(errs, any("milestone marker" in e for e in errs),
               "M1 badge must fail")

        # Regression 3: controller references a missing element id.
        (web / "configPage.html").write_text('<input id="Other" />',
                                          encoding="utf-8")
        errs = run_checks(web, plugin_cs)
        expect(errs, any("#Foo" in e for e in errs), "missing element id must fail")

        # Regression 4: relative JS import (404s under /web/) and a route
        # import of a page Plugin.cs never registers — both killed the
        # live controller module graph once already.
        (web / "configPage.html").write_text('<input id="Foo" />',
                                          encoding="utf-8")
        (web / "config.js").write_text(
            "import { x } from './helper.js';\n"
            "await import('/web/configurationpage?name=Nope.js');\n"
            "export default function (view) { const el = view.querySelector('#Foo'); }\n",
            encoding="utf-8")
        errs = run_checks(web, plugin_cs)
        expect(errs, any("./helper.js" in e for e in errs),
               "relative import must fail")
        expect(errs, any("Nope.js" in e for e in errs),
               "unregistered page import must fail")
        (web / "config.js").write_text(
            "await import('/web/configurationpage?name=DiscoJelly.validate.js');\n"
            "export default function (view) { const el = view.querySelector('#Foo'); }\n",
            encoding="utf-8")
        errs = run_checks(web, plugin_cs)
        expect(errs, not errs, "registered page import must pass")

    if failures:
        print("SELFTEST FAILED:")
        for failure in failures:
            print("  -", failure)
        return 1
    print("OK: check_web_ui selftest (clean, stray-code, milestone, missing-id cases)")
    return 0


def main() -> int:
    # Windows runners default stdout to cp1252; messages may contain em-dashes.
    if hasattr(sys.stdout, "reconfigure"):
        sys.stdout.reconfigure(encoding="utf-8", errors="replace")

    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--selftest", action="store_true",
                        help="run fixture-based checks instead of the real Web/ files")
    args = parser.parse_args()

    if args.selftest:
        return selftest()

    if not WEB_DIR.is_dir():
        print(f"FAIL: {WEB_DIR} not found", file=sys.stderr)
        return 1
    errors = run_checks(WEB_DIR)
    if errors:
        print("FAIL: web UI checks", file=sys.stderr)
        for error in errors:
            print("  -", error, file=sys.stderr)
        return 1
    print("OK: web UI checks (no milestone markers, config.js structurally sound, "
          "all element ids present)")
    return 0


if __name__ == "__main__":
    sys.exit(main())
