#!/usr/bin/env bash
# Validate a DiscoJelly release artifact (M7.3 / #63).
#
# Structural checks a broken release would trip:
#   1. required zip members present (plugin dll, manifest, LICENSE,
#      README, THIRD-PARTY-NOTICES)
#   2. manifest.json parses and matches the embedded schema essentials
#   3. manifest version == version in the zip filename
#   4. manifest targetAbi present and Jellyfin-12 shaped
#   5. plugin dll is a non-empty .NET assembly
#
# Usage: scripts/validate_artifact.sh <zip> [<manifest.json>]
#        (the manifest defaults to the copy inside the zip)
# Exit: 0 = all checks pass, 1 = at least one check failed.

set -euo pipefail

ZIP="${1:?usage: validate_artifact.sh <zip> [<manifest.json>]}"
MANIFEST="${2:-}"

[ -f "$ZIP" ] || { echo "FAIL: zip not found: $ZIP"; exit 1; }

fail=0
check() {  # check <ok:0|1> <description>
  if [ "$1" -eq 0 ]; then
    echo "  ok   - $2"
  else
    echo "  FAIL - $2"
    fail=1
  fi
}

echo "Validating artifact: $ZIP"

# --- 1. required members -------------------------------------------------
LISTING="$(unzip -Z1 "$ZIP")"
for member in \
  "Jellyfin.Plugin.DiscoJelly.dll" \
  "LICENSE" \
  "README.md" \
  "THIRD-PARTY-NOTICES.txt" \
  "manifest.json"; do
  if echo "$LISTING" | grep -qxF "$member"; then
    check 0 "zip contains $member"
  else
    check 1 "zip contains $member"
  fi
done

# --- 5. dll sanity -------------------------------------------------------
DLL_BYTES="$(unzip -p "$ZIP" "Jellyfin.Plugin.DiscoJelly.dll" | wc -c)"
if [ "$DLL_BYTES" -gt 1024 ]; then
  check 0 "plugin dll is non-empty ($DLL_BYTES bytes)"
else
  check 1 "plugin dll is non-empty ($DLL_BYTES bytes)"
fi

# --- 2-4. manifest -------------------------------------------------------
if [ -z "$MANIFEST" ]; then
  TMP="$(mktemp -d)"
  trap 'rm -rf "$TMP"' EXIT
  unzip -q -o "$ZIP" "manifest.json" -d "$TMP"
  MANIFEST="$TMP/manifest.json"
fi
[ -f "$MANIFEST" ] || { echo "  FAIL - manifest not found: $MANIFEST"; exit 1; }

ZIP_VERSION="$(basename "$ZIP" | sed -E 's/^DiscoJelly-([0-9.]+)\.zip$/\1/')"
if python3 - "$MANIFEST" "$ZIP_VERSION" <<'PY'
import json, re, sys

manifest_path, zip_version = sys.argv[1], sys.argv[2]
problems = []

try:
    with open(manifest_path, encoding="utf-8") as fh:
        m = json.load(fh)
except Exception as exc:  # noqa: BLE001
    print(f"manifest does not parse: {exc}")
    sys.exit(1)

if m.get("id") != "08c29809-f890-463d-8f6b-bcfc6a8216b3":
    problems.append(f"bad id: {m.get('id')!r}")
if m.get("name") != "DiscoJelly":
    problems.append(f"bad name: {m.get('name')!r}")
abi = m.get("targetAbi") or ""
if not re.match(r"^\d+\.\d+\.\d+\.\d+$", abi):
    problems.append(f"targetAbi not X.Y.Z.W: {abi!r}")
elif not abi.startswith("12."):
    problems.append(f"targetAbi {abi} is not Jellyfin 12.x")

versions = m.get("versions") or []
if not versions:
    problems.append("versions array empty")
else:
    entry = versions[0]
    if entry.get("version") != zip_version:
        problems.append(
            f"manifest version {entry.get('version')!r} != zip filename {zip_version!r}")
    if not re.match(r"^\d+\.\d+\.\d+$", entry.get("version") or ""):
        problems.append(f"bad version: {entry.get('version')!r}")
    if not entry.get("changelog"):
        problems.append("empty changelog")
    if entry.get("targetAbi") != abi:
        problems.append("version entry targetAbi differs from top-level")

for problem in problems:
    print(problem)
sys.exit(1 if problems else 0)
PY
then
  check 0 "manifest schema + version/ABI agree with zip name"
else
  check 1 "manifest schema + version/ABI agree with zip name"
fi

if [ "$fail" -eq 0 ]; then
  echo "PASS: $ZIP is a structurally valid DiscoJelly artifact"
  exit 0
fi
echo "FAIL: $ZIP has structural problems (see FAIL lines above)"
exit 1
