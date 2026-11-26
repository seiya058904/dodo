---
name: dodo-release-and-changelog
description: Use when updating CHANGELOG.md/CHANGELOG.zh.md, syncing README.md from README.zh.md, running tools/Release.ps1, bumping PaperTodo.csproj Version, or preparing a Dodo package/GitHub Release.
---

# Dodo Release, Packaging & Bilingual Changelog

## 1. Bilingual Changelog & README Sync
- Update `### Unreleased` in **both** `CHANGELOG.md` and `CHANGELOG.zh.md` with user-visible final behavior only; preserve inherited PaperTodo history below Dodo's top section.
- Verify release-notes extraction: `python -m unittest discover -s .github/scripts -p test_release_notes.py` and `.github/scripts/release_notes.py` (requires matching `### vX.Y.Z` headings in both files).
- After editing `README.zh.md`, run `python .github/scripts/sync_readme.py` (do not hand-edit generated `<details>` in `README.md`; CI does not run `--check`).

## 2. Packaging & GitHub Actions (Actual Dodo Defaults)
- Bump explicit `<Version>` in `PaperTodo.csproj` only when authorized (no auto-increment).
- Local/CI portable packaging: `./tools/Release.ps1` (multi-file Windows x64 portable ZIP, `SelfContained` default, optional `NoRuntime`/`Both`, `-RebuildLmdb` builds LMDB from source via `native/lmdb/build.ps1 -ForceRebuild`, bundles `sample.focus-timer.native` & `sample.clock.native`, emits notices, `Dodo-package.json`, `SHA256SUMS.txt`; never `PublishTrimmed`/Native AOT).
- Workflows:
  - `Dodo Package` (`.github/workflows/debug.yml`): defaults `Release`, `single_file=false`, `include_dotnet=true`.
  - `Dodo PR Debug Package` (`.github/workflows/pr-test-debug.yml`): `[debug]` / `[debug-ci]` on non-`main` pushes.
  - `Dodo Release` (`.github/workflows/release.yml`): **`workflow_dispatch`-only** (tag push never triggers release; `-` in `release_tag` sets `--prerelease`; existing tags/releases are immutable).

## 3. Pre-Release Gates
- Run `./tools/testing/Run-Checks.ps1 -Group all` and `python tools/dodo-smoke.py`. Record real desktop acceptance & unavailable hardware limits (multi-monitor/HDR/IME) honestly in `doc/DODO-VERIFICATION.md`.
