# Plan 024: Package, sign, release, and auto-update the Windows app

> **Executor instructions**: Follow this plan step by step. Run every
> verification command and confirm the expected result before moving to the
> next step. If anything in the "STOP conditions" section occurs, stop and
> report — do not improvise. When done, update the status row for this plan
> in `plans/README.md` — unless a reviewer dispatched you and told you they
> maintain the index.
>
> **Drift check (run first)**: `git diff --stat ed90b84..HEAD -- Sources/CueCore/Updates/ReleaseUpdater.swift .github/workflows/release.yml docs/RELEASING.md`
> If any listed file changed since this plan was written, compare the
> "Current state" facts against the live code before proceeding; on a
> mismatch, treat it as a STOP condition.

## Status

- **Priority**: P2
- **Effort**: M
- **Risk**: MED
- **Depends on**: plans/014-port-exporter-and-release-logic.md, plans/021-app-shell-tray-hotkeys-settings.md
- **Category**: dx
- **Planned at**: commit `ed90b84`, 2026-12-06

## Why this matters

Users need a one-click install, automatic updates, and binaries Windows trusts. Upstream's updater verifies
SHA-256 and pins the Apple Team ID before swapping the app bundle; the Windows equivalent must keep the same
security bar (verified signer + checksums) while using Windows-native install and update mechanics. Releases
must never collide with upstream's macOS release workflow.

## Current state

### Repository facts (apply to every Windows-port plan)

- This repo is `gduplessy/cue-windows`, an unofficial Windows port of the MIT-licensed macOS app `maccman/cue`. The only git remote is `origin` = `https://github.com/gduplessy/cue-windows.git`. Never add `maccman/cue` as a remote you push to.
- The macOS app is Swift 6.2 (SwiftPM): `Sources/CueCore` (logic), `Sources/CueApp` (UI), `Tests/CueCoreTests` (177 Swift Testing `@Test`s). These upstream files are the **behavioral spec** for the port. They must stay byte-for-byte untouched so upstream merges never conflict.
- All Windows code lives under `windows/` (C# / .NET 10, WPF). Layout:
  - `windows/Cue.sln`
  - `windows/src/Cue.Core/` — `net10.0`, pure logic ported 1:1 from `Sources/CueCore`, no Windows APIs
  - `windows/src/Cue.Platform.Windows/` — `net10.0-windows`, Win32/WASAPI/process/OS integration
  - `windows/src/Cue.Speech/` — speech-to-text engine adapters
  - `windows/src/Cue.App/` — WPF app (tray, HUD, settings)
  - `windows/tests/Cue.Core.Tests/` — xUnit port of the Swift tests
  - `windows/tests/Cue.Platform.Tests/` — tests needing real devices; tagged `[Trait("Category","Device")]` and excluded from CI
  - `windows/spikes/` — throwaway Phase-0 console experiments (not in the main solution build)
- Background design doc: `docs/WINDOWS_PORT_PLAN.md` (sections cited as §N). This plan is authoritative for this task if they disagree.

- Upstream: `.github/workflows/release.yml` fires on `v*` tags (macOS). Windows releases use tags `win-v*` only, with a new workflow `windows-release.yml`. Do not edit `release.yml`.
- `docs/RELEASING.md` documents the macOS process; add `windows/RELEASING.md` instead of editing it.
- Ported pure logic (plan 014): `SemanticVersion`, `parseRelease` (with `assetPattern`), `isTrustedDownloadURL`, `parseSHA256Checksums`, `sha256Hex`. Swift tests `ReleaseUpdaterTests.swift:395, 439` (background vs user-initiated check, newer-release detection) are ported here against a fake HTTP handler.
- Chosen tools: **Velopack** (per-user install to `%LOCALAPPDATA%`, delta updates, GitHub Releases source, built-in rollback); **Azure Trusted Signing** for Authenticode (owner provisions the account; secrets live in GitHub Actions secrets — never in files).
- Signer pinning: before applying an update, verify the downloaded package's main executable with `WinVerifyTrust` and compare the signing certificate's subject + publisher thumbprint chain against values compiled into the app (`SignerPin.cs`). Updates come only from `https://github.com/gduplessy/cue-windows/releases`.
- Artifacts per release: `Cue-<ver>-win-x64-Setup.exe`, `Cue-<ver>-win-arm64-Setup.exe`, Velopack `RELEASES`/`.nupkg` files, `SHA256SUMS.txt`.
- About dialog must show the MIT license text (from `LICENSE`) and `windows/THIRD_PARTY_NOTICES.md`; both files are copied into the install directory.

## Carry-over from plan 014 (binding)

`windows/src/Cue.Core/Updates/ReleaseVersioning.cs` holds the pure logic. When building the updater:

- `ReleaseUpdater` is a `sealed partial class` with a private parameterless constructor and static members only. Replace that constructor with the real one; keep the file's statics.
- Not ported: `defaultRepository`, `latestReleaseEndpoint`, redirect pinning. The repository must be `gduplessy/cue-windows`, never `maccman/cue`. Every HTTP redirect must pass `IsTrustedDownloadURL` (the API request may also allow `api.github.com`).
- Pass `assetPattern` to `ParseRelease` on every call: the null default selects macOS archives. The pattern is a case-insensitive `*` wildcard with no fallback, and the first match wins, so make it exact once asset names are final (for example `Cue-*-win-x64-Setup.exe`, not `Cue-*-win-x64*`, which also matches sidecar files).
- `GitHubReleaseInfo.ZipAssetURL` / `ZipAssetName` hold whatever asset matched, zip or not. `ReleaseUpdaterError.MissingZipAsset` keeps the Swift case name.
- `parseTeamIdentifier` and `canReplaceAppBundle` tests are permanent skips; signer pinning replaces them.

## Commands you will need

| Purpose | Command (run from repo root) | Expected on success |
|---|---|---|
| SDK present | `dotnet --list-sdks` | a line starting `10.` |
| Build | `dotnet build windows/Cue.sln -c Debug` | `Build succeeded.` with `0 Warning(s)` and `0 Error(s)` |
| Tests | `dotnet test windows/Cue.sln --filter "Category!=Device"` | `Passed!` with `Failed: 0` |
| One test class | `dotnet test windows/tests/Cue.Core.Tests --filter "FullyQualifiedName~<ClassName>"` | `Failed: 0` |
| Format check | `dotnet format windows/Cue.sln --verify-no-changes` | exit code 0 |
| Upstream untouched | `git diff --stat main -- Sources Tests Package.swift scripts Resources .github/workflows/ci.yml .github/workflows/release.yml LICENSE` | empty output |


## Scope

**In scope**: `windows/src/Cue.App/` (Velopack bootstrap in `Main`, update service + Settings "Updates" wiring, About dialog), `windows/src/Cue.Platform.Windows/Updates/**` (signer verification), `.github/workflows/windows-release.yml` (new), `windows/RELEASING.md`, tests, `windows/Directory.Packages.props`.
**Out of scope**: editing upstream workflows or `docs/RELEASING.md`; Microsoft Store/MSIX (open decision); upstream files.

## Git workflow

- Branch from `windows-port-plan` (it holds `plans/` and `windows/`; `main` does not until PR #1 merges, after which branch from `main`): `git fetch origin && git switch -c win/024-packaging-signing-updates origin/windows-port-plan`.
- Conventional commits, matching repo history (e.g. `fix(calendar): add Hardened Runtime calendars entitlement…`). Use scope `win-<area>`, e.g. `feat(win-core): port CallEndStateMachine`.
- Commit per step or logical unit. Do NOT push or open a PR unless the operator told you to; if told to push, push only to `origin` (the fork).


## Steps

### Step 1: Velopack integration (`VelopackApp.Build().Run()` first in `Main`; update manager with GitHub source; check on start if `autoCheckForUpdates`, and from tray "Check for Updates…")
**Verify**: build; local pack: `vpk pack -u Cue -v 0.0.1 -p <publish dir> -e Cue.App.exe` produces a Setup.exe.
### Step 2: Signer verification service + unit tests using a test-signed binary (self-signed cert created in the test; trusted only in the test's verification call path) — pinned subject mismatch → reject
**Verify**: tests pass.
### Step 3: Port `ReleaseUpdaterTests.swift:395, 439` against the Windows update service with a fake `HttpMessageHandler`
**Verify**: tests pass.
### Step 4: `windows-release.yml` on `push: tags: ['win-v*']`: publish self-contained x64 + arm64, sign with Azure Trusted Signing (`azure/trusted-signing-action`), `vpk pack`, sign Setup.exe, compute `SHA256SUMS.txt`, create GitHub Release with all artifacts. Permissions: `contents: write`, `id-token: write`.
**Verify**: `actionlint` (if available) passes; a dry run on a fork tag `win-v0.0.1-test` produces a draft release (operator-run).
### Step 5: About dialog + license files in the install dir
**Verify**: installed app → About shows MIT text and notices.

## Test plan

Signer verification tests, 2 ported updater tests, manual install → update `win-v0.0.1` → `win-v0.0.2` → rollback test.

## Done criteria

- [ ] `dotnet build windows/Cue.sln -c Debug` → `0 Warning(s)`, `0 Error(s)`
- [ ] `dotnet test windows/Cue.sln --filter "Category!=Device"` → `Failed: 0`
- [ ] `dotnet format windows/Cue.sln --verify-no-changes` exits 0
- [ ] Upstream untouched: `git diff --stat main -- Sources Tests Package.swift scripts Resources .github/workflows/ci.yml .github/workflows/release.yml LICENSE` prints nothing
- [ ] `plans/README.md` status row for this plan updated
- [ ] `.github/workflows/release.yml` unchanged
- [ ] Operator verified install, auto-update, and rollback with two test tags

## STOP conditions

- The drift check shows an in-scope upstream Swift file changed and the facts in "Current state" no longer match.
- A verification step fails twice after a reasonable fix attempt.
- The work appears to require editing anything outside `windows/` and `plans/README.md` (upstream Swift sources are read-only).
- Azure Trusted Signing is not provisioned — implement unsigned packing behind a workflow input, mark signing `BLOCKED`, and report.

## Maintenance notes

- New signing certificates reset SmartScreen reputation; announce cert rotations and update `SignerPin.cs` in a release signed by the old cert first.
- Open decision: MSIX/sparse packaging would unlock package identity features; revisit after v1.

## Carry-over from plan 020 (binding)

- `org.k2fsa.sherpa.onnx` pulls native runtimes for nine platforms. Publish with a Windows `RuntimeIdentifier` so
  only that one ships. A `win-arm64` native package exists (2.0.3) but is untested.
- Ship `windows/THIRD_PARTY_NOTICES.md` with the installer.

## Carry-over from plan 021 (binding)

- "Check for Updates…" (tray) and the Settings "Updates" section only open
  `SettingsWindow.ReleasesPage`. Wire them to the updater; `AutoCheckForUpdates` is saved but unused.
- `VersionText` reads the assembly informational version (currently 1.0.0): set it from the release version.
- "Start with Windows" writes the running executable's path to the HKCU Run value `Cue`. The installer must keep
  that path stable across updates (or rewrite the value) and delete it on uninstall.
- `THIRD_PARTY_NOTICES.md` is copied next to the executable; keep it in the package. NAudio is not listed in it.
- `--data-root <dir>` is a QA switch that redirects settings, logs, models and notes.

## Carry-over from plan 022 (binding)

- Plan 022 added native libraries to `Cue.App` (`libSkiaSharp.dll`, `libHarfBuzzSharp.dll`, `glfw3.dll` for each RID
  the packages carry). Publish and sign only what win-x64 needs, check that a published build draws a chart card, and
  ship the Skia, HarfBuzz and GLFW license files (`windows/THIRD_PARTY_NOTICES.md`).

