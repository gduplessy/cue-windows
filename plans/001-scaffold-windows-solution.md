# Plan 001: Scaffold the `windows/` .NET 10 solution, CI, and sync ledger

> **Executor instructions**: Follow this plan step by step. Run every
> verification command and confirm the expected result before moving to the
> next step. If anything in the "STOP conditions" section occurs, stop and
> report — do not improvise. When done, update the status row for this plan
> in `plans/README.md` — unless a reviewer dispatched you and told you they
> maintain the index.
>
> **Drift check (run first)**: `git diff --stat ed90b84..HEAD -- docs/WINDOWS_PORT_PLAN.md .github/workflows`
> If any listed file changed since this plan was written, compare the
> "Current state" facts against the live code before proceeding; on a
> mismatch, treat it as a STOP condition.

## Status

- **Priority**: P1
- **Effort**: S
- **Risk**: LOW
- **Depends on**: none
- **Category**: dx
- **Planned at**: commit `ed90b84`, 2026-12-06

## Why this matters

There is no Windows code yet and no way to build or test any. Every other plan's verification commands
(`dotnet build windows/Cue.sln`, `dotnet test …`) assume the solution, projects, CI, and repo conventions
created here. Doing this first, in one small reviewable change, gives every later increment a green
baseline to stay green against.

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

- `windows/` contains only `windows/spikes/` (spikes 002–006 ran before this plan; merged 2026-12-07). Five standalone console/WPF projects live there, each with its own `PackageReference Version=` attributes and some with their own `nuget.config`:
  - `AudioCaptureSpike/` (NAudio 3.3.0, Microsoft.Windows.CsWin32 0.3.371)
  - `StealthSpike/` (no packages)
  - `CliSpike/` (CsWin32 0.3.371)
  - `SttSpike/` (org.k2fsa.sherpa.onnx 2.0.3, System.Speech 10.0.15)
  - `DetectionSpike/` (NAudio.Wasapi 2.2.1, System.Management 10.0.0)

  They must keep building after this plan. Do not edit them; isolate them instead (Step 2).
- Repo root contains: `CONTRIBUTING.md LICENSE Package.swift README.md Resources/ SECURITY.md Sources/ Tests/ assets/ docs/ scripts/ plans/ windows/`.
- Existing workflows: `.github/workflows/ci.yml` (macOS-26 Swift build/test) and `.github/workflows/release.yml` (fires on `v*` tags). Do NOT edit either; add a new file instead.
- .NET SDK **10.0.404** is already installed on the dev machine (installed for the spikes). Step 1 is a check only.
- `LICENSE` is MIT, "Copyright (c) 2026 Cue Contributors". It stays unchanged.

## Commands you will need

| Purpose | Command (run from repo root) | Expected on success |
|---|---|---|
| SDK present | `dotnet --list-sdks` | a line starting `10.` |
| Build | `dotnet build windows/Cue.sln -c Debug` | `Build succeeded.` with `0 Warning(s)` and `0 Error(s)` |
| Tests | `dotnet test windows/Cue.sln --filter "Category!=Device"` | `Passed!` with `Failed: 0` |
| One test class | `dotnet test windows/tests/Cue.Core.Tests --filter "FullyQualifiedName~<ClassName>"` | `Failed: 0` |
| Format check | `dotnet format windows/Cue.sln --verify-no-changes` | exit code 0 |
| Upstream untouched | `git diff --stat main -- Sources Tests Package.swift scripts Resources .github/workflows/ci.yml .github/workflows/release.yml LICENSE` | empty output |

(Until Step 2 finishes, only `dotnet --list-sdks` will work.)

## Scope

**In scope** (create):
- `windows/global.json`, `windows/Directory.Build.props`, `windows/Directory.Packages.props`, `windows/.editorconfig`
- `windows/Cue.sln` and the six projects listed below (each with a placeholder class or test)
- `windows/README.md`, `windows/UPSTREAM_SYNC.md`, `windows/THIRD_PARTY_NOTICES.md`
- `.github/workflows/windows-ci.yml`

**Out of scope**:
- Any file outside `windows/`, `.github/workflows/windows-ci.yml`, and `plans/README.md`.
- Porting any real logic (later plans).
- Disabling the upstream macOS workflows — that is a GitHub settings action for the repo owner (see Maintenance notes), not a file change.

## Git workflow

- Branch from `windows-port-plan` (it holds `plans/` and `windows/spikes/`; `main` does not until PR #1 merges): `git fetch origin && git switch -c win/001-scaffold-windows-solution origin/windows-port-plan`. Once PR #1 is merged, branch from `main` instead.
- Conventional commits, matching repo history (e.g. `fix(calendar): add Hardened Runtime calendars entitlement…`). Use scope `win-<area>`, e.g. `feat(win-core): port CallEndStateMachine`.
- Commit per step or logical unit. Do NOT push or open a PR unless the operator told you to; if told to push, push only to `origin` (the fork).


## Steps

### Step 1: Install the .NET 10 SDK

Check `dotnet --list-sdks` first; 10.0.404 should already be present. Only if no `10.` line appears, run `winget install --id Microsoft.DotNet.SDK.10 --accept-source-agreements --accept-package-agreements`.

**Verify**: `dotnet --list-sdks` → includes a line starting with `10.`

### Step 2: Create shared build configuration

- `windows/global.json`: `{ "sdk": { "version": "10.0.100", "rollForward": "latestFeature" } }`
- `windows/Directory.Build.props` (applies to all projects): `Nullable=enable`, `ImplicitUsings=enable`, `LangVersion=latest`, `TreatWarningsAsErrors=true`, `Deterministic=true`, `AnalysisLevel=latest-recommended`, `ManagePackageVersionsCentrally=true`, `Authors=Cue Contributors`, `Copyright=Copyright (c) 2026 Cue Contributors`.
- `windows/Directory.Packages.props`: central versions for `xunit`, `xunit.runner.visualstudio`, `Microsoft.NET.Test.Sdk`, `coverlet.collector` (latest stable at time of execution). Later plans add packages here.
- `windows/.editorconfig`: `root = true`, 4-space indent, `file_scoped` namespaces (`csharp_style_namespace_declarations = file_scoped:warning`), `dotnet_sort_system_directives_first = true`.

- Isolate the spikes from these settings. MSBuild imports the nearest `Directory.Build.props` / `Directory.Packages.props` walking up the tree. Without isolation, the spikes inherit `ManagePackageVersionsCentrally=true` (error NU1008 on their `Version=` attributes) and `TreatWarningsAsErrors=true`.
  - Create `windows/spikes/Directory.Build.props`: `<Project><PropertyGroup><ManagePackageVersionsCentrally>false</ManagePackageVersionsCentrally></PropertyGroup></Project>`. Do not import the parent.
  - Create `windows/spikes/Directory.Packages.props`: `<Project><PropertyGroup><ManagePackageVersionsCentrally>false</ManagePackageVersionsCentrally></PropertyGroup></Project>`.

**Verify**:
- `Test-Path windows/global.json, windows/Directory.Build.props, windows/Directory.Packages.props, windows/.editorconfig, windows/spikes/Directory.Build.props, windows/spikes/Directory.Packages.props` → six `True`.
- `foreach ($p in Get-ChildItem windows/spikes -Recurse -Filter *.csproj) { dotnet build $p.FullName -c Debug }` → every project prints `Build succeeded.` with `0 Error(s)`. Warnings are allowed in spikes.

### Step 3: Create the solution and projects

From `windows/`:
```
dotnet new sln -n Cue
dotnet new classlib -n Cue.Core -o src/Cue.Core -f net10.0
dotnet new classlib -n Cue.Platform.Windows -o src/Cue.Platform.Windows -f net10.0
dotnet new classlib -n Cue.Speech -o src/Cue.Speech -f net10.0
dotnet new wpf -n Cue.App -o src/Cue.App -f net10.0
dotnet new xunit -n Cue.Core.Tests -o tests/Cue.Core.Tests -f net10.0
dotnet new xunit -n Cue.Platform.Tests -o tests/Cue.Platform.Tests -f net10.0
dotnet sln add (Get-ChildItem src, tests -Recurse -Filter *.csproj).FullName   # never add windows/spikes projects
```
Then edit:
- `Cue.Platform.Windows`, `Cue.Speech`, `Cue.App`, `Cue.Platform.Tests`: `<TargetFramework>net10.0-windows10.0.19041.0</TargetFramework>` (Windows 10 2004 is the minimum: process loopback and `WDA_EXCLUDEFROMCAPTURE` need it). `Cue.App` also `<UseWPF>true</UseWPF>`, `<OutputType>WinExe</OutputType>`, `<ApplicationManifest>app.manifest</ApplicationManifest>` with per-monitor-v2 DPI awareness and `supportedOS` Windows 10.
- References: `Cue.Platform.Windows` → `Cue.Core`; `Cue.Speech` → `Cue.Core`; `Cue.App` → all three; `Cue.Core.Tests` → `Cue.Core`; `Cue.Platform.Tests` → `Cue.Platform.Windows`, `Cue.Speech`.
- `Cue.Core` must have **no** Windows-specific references (it is the cross-platform logic layer). Add `<IsTrimmable>true</IsTrimmable>`.
- Remove package `Version=` attributes from generated test csproj files (versions come from `Directory.Packages.props`).
- Delete template `Class1.cs`/`UnitTest1.cs`; add `tests/Cue.Core.Tests/ScaffoldTests.cs` with one `[Fact] public void SolutionBuilds() => Assert.True(true);` and the same in `Cue.Platform.Tests`.

**Verify**: `dotnet build windows/Cue.sln -c Debug` → `0 Warning(s)`, `0 Error(s)`; `dotnet test windows/Cue.sln` → `Failed: 0`, 2 tests passed.

### Step 4: Add the CI workflow

Create `.github/workflows/windows-ci.yml`:
- `on: push` (branches `main`) and `pull_request`, both with `paths: ['windows/**', '.github/workflows/windows-ci.yml']`.
- `permissions: contents: read`; concurrency group like the existing `ci.yml`.
- Job `build-test` on `windows-latest`: checkout, `actions/setup-dotnet@v4` with `global-json-file: windows/global.json`, then `dotnet build windows/Cue.sln -c Release`, `dotnet test windows/Cue.sln -c Release --no-build --filter "Category!=Device"`, `dotnet format windows/Cue.sln --verify-no-changes`.

**Verify**: `Select-String -Path .github/workflows/windows-ci.yml -Pattern "windows-latest","global-json-file","Category!=Device"` → 3 matches.

### Step 5: Add the sync ledger, notices, and README

- `windows/UPSTREAM_SYNC.md`: states the last ported upstream commit is `3c93cab` (none ported yet), describes the sync procedure (fetch upstream into a temporary non-push remote only for the diff: `git fetch https://github.com/maccman/cue.git main` then `git diff <last>..FETCH_HEAD -- Sources Tests`; port deltas; bump the SHA), and contains a table with one row per Swift file under `Sources/CueCore` and `Sources/CueApp` (list them with `git ls-files Sources`), columns `Swift file | C# file | Plan | Status`, Status `TODO`.
- `windows/THIRD_PARTY_NOTICES.md`: header plus a section "Cue (upstream)" reproducing the MIT license text from `LICENSE` verbatim; placeholder sections "NuGet packages" and "Models" to be filled by later plans.
- `windows/README.md`: prerequisites (.NET 10 SDK, Windows 10 2004+), build/test commands from the table above, and a one-line pointer to `docs/WINDOWS_PORT_PLAN.md` and `plans/README.md`.

**Verify**: `(Select-String windows/UPSTREAM_SYNC.md -Pattern "\.swift").Count` → equals `(git ls-files Sources | Measure-Object).Count`.

## Test plan

- Only the two scaffold facts. Real tests arrive with the ports.
- Verification: `dotnet test windows/Cue.sln` → 2 passed.

## Done criteria

- [ ] `dotnet build windows/Cue.sln -c Debug` → `0 Warning(s)`, `0 Error(s)`
- [ ] `dotnet test windows/Cue.sln --filter "Category!=Device"` → `Failed: 0`
- [ ] `dotnet format windows/Cue.sln --verify-no-changes` exits 0
- [ ] Each `windows/spikes/*/*.csproj` still builds (`0 Error(s)`), and `dotnet sln windows/Cue.sln list` lists no path under `spikes`
- [ ] Upstream untouched: `git diff --stat main -- Sources Tests Package.swift scripts Resources .github/workflows/ci.yml .github/workflows/release.yml LICENSE` prints nothing
- [ ] `plans/README.md` status row for this plan updated
- [ ] `git status --porcelain` lists only paths under `windows/`, `.github/workflows/windows-ci.yml`, `plans/README.md`

## STOP conditions

- The drift check shows an in-scope upstream Swift file changed and the facts in "Current state" no longer match.
- A verification step fails twice after a reasonable fix attempt.
- The work appears to require editing anything outside `windows/` and `plans/README.md` (upstream Swift sources are read-only).
- `winget` is unavailable or the SDK install needs elevation you do not have — report; the operator installs it.
- The `wpf` template or `net10.0-windows10.0.19041.0` TFM fails to restore — report the exact error rather than lowering the TFM.

## Maintenance notes

- Repo owner (not the executor): disable the upstream macOS workflows in the fork with `gh workflow disable CI` and `gh workflow disable Release` (GitHub settings, not files) so fork pushes don't burn macOS minutes and upstream merges stay conflict-free.
- Every later plan adds packages to `Directory.Packages.props`; reviewers should reject per-project `Version=` attributes (spikes excepted; they are isolated and frozen).
- Package versions proven by the spikes and reused by later plans:
  - Microsoft.Windows.CsWin32 0.3.371: plans 015, 017, 018, 022
  - org.k2fsa.sherpa.onnx 2.0.3: plan 020
  - NAudio: spike 002 used 3.3.0 and spike 006 used NAudio.Wasapi 2.2.1. Plan 015 picks one version for the whole solution and plan 017 uses the same.
- `UPSTREAM_SYNC.md` is updated by every porting plan (Status → `DONE`).
