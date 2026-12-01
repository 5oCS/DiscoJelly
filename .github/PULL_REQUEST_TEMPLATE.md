<!-- M7 PR checklist — squash-merge only after CI is green on both OS jobs. -->

## What

## Why

## Verification

- [ ] `dotnet build DiscoJelly.sln -c Release -warnaserror` — 0 warnings, 0 errors
- [ ] `dotnet test DiscoJelly.sln -c Release` — green
- [ ] Release script checks pass (`python3 scripts/check_readme_commands.py --selftest`, `scripts/manifest.py --selftest`, `scripts/check_version.py --selftest`, `scripts/changelog.py --selftest`)
- [ ] Live container suite run if behavior changed (`scripts/container_*_test.py`)
- [ ] Version bumped in `Directory.Build.props` only if this PR cuts a release
