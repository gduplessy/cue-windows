# Plan 039: Ship missing third-party notices, harden CI/Release workflows, fix soak scripts, and clean up docs and dead code

> **Executor instructions**: Follow this plan step by step. Run every
> verification command and confirm the expected result before moving to the
> next step. If anything in the "STOP conditions" section occurs, stop and
> report — do not improvise. When done, update the status row for this plan
> in `plans/README.md` — unless a reviewer dispatched you and told you they
> maintain the index.
>
> **Drift check (run first)**: `git diff --stat 116186a..HEAD -- windows/THIRD_PARTY_NOTICES.md .github/workflows/windows-ci.yml .github/workflows/windows-release.yml windows/QA/soak.ps1 windows/QA/HandleTypes.ps1 windows/QA/PARITY_REPORT.md windows/README.md README.md windows/UPSTREAM_SYNC.md windows/RELEASING.md plans/HANDOFF.md windows/tools/Cue.Harness/Program.cs windows/tools/Cue.Harness/HarnessOptions.cs windows/src/Cue.Core/Audio/LockFreeRingBuffer.cs windows/src/Cue.Core/AssemblyMarker.cs windows/src/Cue.Core/Platform/CuePaths.cs`
> If any in-scope file changed since this plan was written, compare the
> "Current state" excerpts against the live code before proceeding; on a
> mismatch, treat it as a STOP condition.

## Status

- **Priority**: P2
- **Effort**: S
- **Risk**: LOW
- **Depends on**: plans/030-fix-intermittent-tests.md, plans/035-harden-update-verifier-ics-oidc-and-links.md
- **Category**: dx
- **Planned at**: commit `116186a`, 2026-12-10

## Why this matters

Several compliance, release-pipeline, QA-tooling, documentation, and codebase-tightness items remain open after `win-v0.1.0-preview.1`:
1. **License compliance (missed plan 022→024 carry-over):** `windows/THIRD_PARTY_NOTICES.md` says Skia (BSD-3-Clause), HarfBuzz (Old MIT), and GLFW (zlib/libpng) notices must ship in distributions `(plan 024)`, yet only `THIRD_PARTY_NOTICES.md` and `LICENSE` ship in the installer without those texts (and line 68 still lists unused `System.CodeDom` 7.0.0).
2. **CI/Release hardening:** `.github/workflows/windows-release.yml` grants workflow-level `contents: write` and `id-token: write` to build/test, pins actions by mutable major tags (`@v4`/`@v2`), and silently succeeds if 0 `*-full.nupkg` files match the verification glob. `.github/workflows/windows-ci.yml` lacks NuGet caching, doesn't trigger on `windows-release.yml` edits, and never validates `dotnet publish -r win-arm64`.
3. **Soak tooling bugs:** `windows/QA/PARITY_REPORT.md:293` omits `-HandleTypes` from the 3-hour soak command (guaranteeing `UNCONFIRMED`), `soak.ps1` exits `0` on `FAIL` verdicts and throws on process-exit races, `HandleTypes.ps1` throws if dot-sourced twice, and `soak.ps1:33` can pick a stale artifact under `bin\Release`.
4. **Docs & dead code:** `windows/README.md` gives repo-root `dotnet` commands that bypass `windows/global.json` and still references `Sources/`; `README.md:227-229` still references `Sources/` and PRs against `windows-port-plan`; `UPSTREAM_SYNC.md` leaves `AudioPermissions.swift` and `DemoScreenshotRenderer.swift` as `TODO`; `Cue.Harness --allow-tools` doesn't populate `CliHost.ToolAccess`; unused `LockFreeRingBuffer.cs` and `AssemblyMarker.cs` remain in `Cue.Core`; `ExpandTilde` is duplicated in three places with inconsistent behavior; and the repo root has no `CLAUDE.md`.

## Current state

- `windows/THIRD_PARTY_NOTICES.md:68, 81-83`:
  - Line 68 lists `System.CodeDom` 7.0.0 (absent from `Cue.App` `net10.0-windows` dependency graph).
  - Lines 81–83: `"Skia (Copyright (c) Google Inc., BSD-3-Clause), HarfBuzz and GLFW ship their notices in the packages' own license files, which a distribution must carry (plan 024)."`
- `.github/workflows/windows-release.yml:20-22, 44-47, 99, 140, 153-157` — workflow-level `contents: write` + `id-token: write`, mutable tags `@v4`/`@v2`, `foreach ($package in Get-ChildItem release -Filter '*-full.nupkg')` without asserting 2 packages.
- `.github/workflows/windows-ci.yml:6-12, 34-54` — no `.github/workflows/windows-release.yml` in `paths`, no `cache: true`, no `win-arm64` publish check.
- `windows/QA/PARITY_REPORT.md:293` — `pwsh windows/QA/soak.ps1 -RealCli` (missing `-HandleTypes`).
- `windows/QA/soak.ps1:33, 61-89` & `windows/QA/HandleTypes.ps1:4` — unconditional `Add-Type`, unguarded `$process.*` reads after `HasExited`, exits `$process.ExitCode` instead of failing on non-PASS verdict.
- `windows/README.md:3, 12-19, 35`, `README.md:227-229`, `windows/UPSTREAM_SYNC.md:28-29, 62`, `windows/RELEASING.md:14`, `plans/HANDOFF.md:3,10,43`.
- `windows/tools/Cue.Harness/Program.cs:63-70` & `HarnessOptions.cs:26` — `--allow-tools` documented as enabling MCP/skills/files, but `CliHost.ToolAccess` stays `ToolAccessPolicy.Locked`.
- `windows/src/Cue.Core/Audio/LockFreeRingBuffer.cs`, `windows/src/Cue.Core/AssemblyMarker.cs`, `windows/src/Cue.Platform.Windows/AssemblyMarker.cs` (verify whether `ScaffoldTests.cs` references `AssemblyMarker` before removing!), `windows/src/Cue.Core/Agents/CodexCLIBackend.cs:5` (stale `OPEN (spike 004)` comment), and three separate `ExpandTilde` implementations (`MarkdownMemoryStore.cs:174-178`, `CallExporter.cs:293-302`, `VisualModels.cs:404-405`).

## Commands you will need

Run from `windows/`:

| Purpose | Command | Expected on success |
|---|---|---|
| Build | `dotnet build Cue.sln -c Release --no-incremental` | exit 0, 0 warnings, 0 errors |
| Full CI test suite | `dotnet test Cue.sln -c Release --no-build --filter "Category!=Device"` | all pass, `Failed: 0` |
| Packaging tests | `dotnet test tests/Cue.App.Tests -c Release --no-build --filter "FullyQualifiedName~PackagingTests"` | all pass, `Failed: 0` |
| Format check | `dotnet format Cue.sln --verify-no-changes` | exit 0 |
| Harness smoke | `dotnet run --project tools/Cue.Harness -c Release --no-build -- --transcript tools/Cue.Harness/samples/demo.txt --out "$env:TEMP\cueh-smoke"` | exit 0 |

## Scope

**In scope**:
- `windows/THIRD_PARTY_NOTICES.md`
- `windows/tests/Cue.App.Tests/PackagingTests.cs`
- `.github/workflows/windows-ci.yml`
- `.github/workflows/windows-release.yml`
- `windows/QA/soak.ps1`
- `windows/QA/HandleTypes.ps1`
- `windows/QA/PARITY_REPORT.md`
- `windows/README.md`
- `README.md`
- `windows/UPSTREAM_SYNC.md`
- `windows/RELEASING.md`
- `plans/HANDOFF.md`
- `CLAUDE.md` (create)
- `windows/tools/Cue.Harness/Program.cs`
- `windows/tools/Cue.Harness/HarnessOptions.cs`
- `windows/src/Cue.Core/Platform/CuePaths.cs`
- `windows/src/Cue.Core/Memory/MarkdownMemoryStore.cs` (`ExpandTilde` delegation only)
- `windows/src/Cue.Core/Persistence/CallExporter.cs` (`ExpandTilde` delegation only)
- `windows/src/Cue.Core/Models/VisualModels.cs` (`ExpandTilde` delegation only)
- `windows/src/Cue.Core/Agents/CodexCLIBackend.cs` (remove stale line 5 comment only)
- `windows/src/Cue.Core/Audio/LockFreeRingBuffer.cs` (remove if unused) and `windows/tests/Cue.Core.Tests/AudioAndDetectorTests.cs` (keep/adjust only if ring buffer is removed — see STOP condition!)
- `windows/src/Cue.Core/AssemblyMarker.cs`, `windows/src/Cue.Platform.Windows/AssemblyMarker.cs`, `windows/tests/Cue.Core.Tests/ScaffoldTests.cs`, `windows/tests/Cue.Platform.Tests/ScaffoldTests.cs` (only if unused; check first)
- `plans/README.md` (status row update only)

**Out of scope**:
- `macos/` (read-only upstream reference).
- `.github/workflows/ci.yml` and `.github/workflows/release.yml` (macOS workflows).
- `windows/spikes/` (frozen).

## Git workflow

- Branch: `win/039-licenses-ci-release-soak-and-docs-hygiene` from `main`
- Commit style: `chore(win): ship third-party notices, harden CI/release/soak, tighten docs and dead code (plan 039)`
- Do NOT push or open a PR unless instructed.

## Steps

### Step 1: Add Skia, HarfBuzz, and GLFW license notices to `THIRD_PARTY_NOTICES.md`

1. Read the actual license files from the NuGet package cache (or package metadata for `SkiaSharp.NativeAssets.Win32`, `HarfBuzzSharp.NativeAssets.Win32`, `OpenTK.redist.glfw`) so the copyright headers and full license texts (Skia BSD-3-Clause, HarfBuzz Old MIT, GLFW zlib/libpng) are reproduced accurately inside `windows/THIRD_PARTY_NOTICES.md`.
2. Remove the stale `(plan 024)` placeholder sentence at lines 81–83 and remove the unused `System.CodeDom` row at line 68 (verify with `dotnet list src/Cue.App/Cue.App.csproj package --include-transitive` that `System.CodeDom` is absent).
3. Update `windows/tests/Cue.App.Tests/PackagingTests.cs` to assert that `windows/THIRD_PARTY_NOTICES.md` contains the Skia, HarfBuzz, and GLFW license notices (and no stale `(plan 024)` placeholder).

**Verify** (from `windows/`):
```powershell
dotnet build Cue.sln -c Release
dotnet test tests/Cue.App.Tests -c Release --no-build --filter "FullyQualifiedName~PackagingTests"
```
→ Exit 0, `Failed: 0`.

### Step 2: Harden `.github/workflows/windows-ci.yml` and `.github/workflows/windows-release.yml`

1. In `.github/workflows/windows-release.yml`:
   - Set workflow-level `permissions: contents: read`.
   - Split into three jobs:
     - `build-test` (`permissions: contents: read`): checkout, setup-dotnet (with NuGet cache), resolve version/signing mode (output `version`, `sign`, `draft`), `dotnet build` + `dotnet test`.
     - `sign-and-pack` (`needs: build-test`, `permissions: contents: read` + `id-token: write`): checkout, setup-dotnet, write `appsettings.oauth.json`, Azure login (if `sign == 'true'`), `dotnet publish` + `dotnet vpk pack` for `win-x64` and `win-arm64`, `SHA256SUMS.txt`, upload artifact, and verify signed packages — asserting `@($packages).Count -eq 2` (fails if either `win-x64` or `win-arm64` `.nupkg` is missing!).
     - `publish-release` (`needs: [build-test, sign-and-pack]`, `if: github.event_name == 'push'`, `permissions: contents: write`): download artifact and run `gh release create`.
   - Pin `actions/checkout`, `actions/setup-dotnet`, `actions/upload-artifact`, `actions/download-artifact`, and `azure/login` to full 40-char commit SHAs with `# vX.Y.Z` version comments.
   - Check `windows/tests/Cue.App.Tests/PackagingTests.cs` to make sure every assertion against `windows-release.yml` still passes (and add an assertion for the `Count -eq 2` check and `contents: read` workflow permission).
2. In `.github/workflows/windows-ci.yml`:
   - Pin `actions/checkout` and `actions/setup-dotnet` to the same 40-char commit SHAs.
   - Enable NuGet package caching on `setup-dotnet` (`cache: true`, `cache-dependency-path: | windows/Directory.Packages.props ...`).
   - Add `.github/workflows/windows-release.yml` to `push.paths` and `pull_request.paths`.
   - Add a `Publish win-arm64 check` step (`dotnet publish src/Cue.App/Cue.App.csproj -c Release -r win-arm64 --self-contained true -o "$env:RUNNER_TEMP\pub-arm64"`).

**Verify** (from `windows/`):
```powershell
dotnet test tests/Cue.App.Tests -c Release --no-build --filter "FullyQualifiedName~PackagingTests"
```
→ Exit 0, `Failed: 0`.

### Step 3: Fix `soak.ps1`, `HandleTypes.ps1`, and `PARITY_REPORT.md`

1. In `windows/QA/HandleTypes.ps1`: wrap `Add-Type -TypeDefinition ...` in `if (-not ('CueHandleTypes' -as [type])) { ... }` so dot-sourcing twice in one shell is idempotent.
2. In `windows/QA/soak.ps1`:
   - Build/publish `Cue.Harness` directly into `$bin` (`dotnet build ... -o $bin` or clean `$bin` copy from the exact `net10.0` target folder) instead of `Get-ChildItem ... -Recurse | Select-Object -First 1`.
   - Wrap the process-property sampling block (`$process.WorkingSet64`, `HandleCount`, `Threads.Count`, `TotalProcessorTime`) in `try { ... } catch [System.InvalidOperationException] { break }` so a process exit mid-sample does not abort before `Get-SoakVerdict`.
   - Capture the verdict from `Get-SoakVerdict` (check `SoakVerdict.ps1` output format) and exit non-zero (`exit 1`) if `$process.ExitCode -ne 0` OR the verdict is not `PASS`.
   - Default `-HandleTypes` to `$true` when `-RealCli` is passed (or keep `-HandleTypes` switch and update `PARITY_REPORT.md:293` to `pwsh windows/QA/soak.ps1 -RealCli -HandleTypes`).
3. Update `windows/QA/PARITY_REPORT.md:293` to include `-HandleTypes`.

**Verify** (from repo root):
```powershell
pwsh -NoProfile -Command ". .\windows\QA\HandleTypes.ps1; . .\windows\QA\HandleTypes.ps1; ([CueHandleTypes]::Count($PID)).Count -gt 0"
```
→ Prints `True` with exit 0.

### Step 4: Reconcile stale docs, add `CLAUDE.md`, fix `Cue.Harness --allow-tools`, and remove dead scaffolding

1. Docs reconciliation:
   - `windows/README.md`: change `"macOS app in Sources/"` → `"macos/Sources/"`; update Build and test commands to run from `windows/` (so `windows/global.json` applies); list `Cue.App.Tests`, `Cue.TestChildTree`, `tools/Cue.Harness`, and `QA/` in Layout.
   - `README.md`: update line 227 `` `Sources/`, `Tests/` `` → `` `macos/Sources/`, `macos/Tests/` `` and line 229 `"pull requests against windows-port-plan"` → `"pull requests against main"`.
   - `windows/UPSTREAM_SYNC.md`: mark `AudioPermissions.swift` `REPLACED` (`MicrophonePrivacy.cs` / `AudioHResults.IsMicConsentDenied`), `DemoScreenshotRenderer.swift` `SKIPPED` (marketing tool, rejected in `plans/README.md`), `CueApp.swift` `DONE`, and clean obsolete pre-009/012/019 interim notes.
   - `windows/RELEASING.md:14` & `plans/HANDOFF.md`: update post-PR-#1 / post-`win-v0.1.0-preview.1` status and remove the resolved Codex `--search` open item.
   - Create root `CLAUDE.md` (<80 lines): repo layout (`macos/` read-only upstream reference, `windows/` .NET 10 + WPF port, `windows/spikes/` frozen), exact `windows/` build/test/format/harness commands, `Category!=Device` filter, `UPSTREAM_SYNC.md` sync rule, `// Windows:` divergence marker, never push to `maccman/cue`.
2. `windows/tools/Cue.Harness/Program.cs` & `HarnessOptions.cs`:
   - Wire explicit opt-in flags (`--allow-folder <path>`, `--allow-mcp <name>`, `--allow-shell`) into `CliHost.ToolAccess` and update `--allow-tools` help text so it accurately reflects plan 026's restricted-by-default model (no misleading claim that `--allow-tools` alone enables shell/MCP/files).
3. Consolidate `ExpandTilde` & prune dead scaffolding:
   - Add `public static string ExpandTilde(string path)` to `windows/src/Cue.Core/Platform/CuePaths.cs` (handling `~`, `~/`, `~\` via `CuePaths.Home()`) and delegate `MarkdownMemoryStore.cs:174-178`, `CallExporter.cs:293-302`, and `VisualModels.cs:404-405` to it.
   - Remove stale `OPEN (spike 004)` comment in `windows/src/Cue.Core/Agents/CodexCLIBackend.cs:5`.
   - Remove `windows/src/Cue.Core/AssemblyMarker.cs` and `windows/src/Cue.Platform.Windows/AssemblyMarker.cs` (along with trivial `ScaffoldTests.cs` if that is their only reference; verify with `git grep AssemblyMarker`).
   - Check `LockFreeRingBuffer.cs`: verify whether `AudioAndDetectorTests.cs` has ported upstream Swift `@Test`s for `LockFreeAudioRingBuffer` (plan 015 ported 3 upstream Swift tests!). If those 3 tests are part of the 177-test upstream parity count, **KEEP** `LockFreeRingBuffer.cs` and add a 1-line comment explaining it is retained for upstream test parity; only delete it if zero upstream parity tests depend on it.

**Verify** (from `windows/`):
```powershell
dotnet build Cue.sln -c Release --no-incremental
dotnet test Cue.sln -c Release --no-build --filter "Category!=Device"
dotnet format Cue.sln --verify-no-changes
dotnet run --project tools/Cue.Harness -c Release --no-build -- --transcript tools/Cue.Harness/samples/demo.txt --out "$env:TEMP\cueh-smoke"
```
→ 0 warnings, 0 errors, `Failed: 0`, format exit 0, harness smoke exit 0.

## Test plan

- `PackagingTests.cs`: assert Skia, HarfBuzz, and GLFW notices exist in `THIRD_PARTY_NOTICES.md`, no `(plan 024)` placeholder remains, and `windows-release.yml` uses workflow-level `contents: read` and verifies both `win-x64` and `win-arm64` packages.
- `Cue.Core.Tests`: add `CuePaths.ExpandTilde` unit test covering `~`, `~/a`, `~\a`, and `CuePaths.Home` override.
- `HandleTypes.ps1`: double dot-source smoke check passes cleanly.

## Done criteria

- [ ] `dotnet build Cue.sln -c Release --no-incremental` (from `windows/`) exits 0 with 0 warnings
- [ ] `dotnet test Cue.sln -c Release --no-build --filter "Category!=Device"` exits 0 with `Failed: 0`
- [ ] `dotnet format Cue.sln --verify-no-changes` exits 0
- [ ] `windows/THIRD_PARTY_NOTICES.md` includes Skia, HarfBuzz, and GLFW notices; `PackagingTests` verifies them
- [ ] All GitHub Actions in `windows-ci.yml` and `windows-release.yml` are pinned to 40-char commit SHAs
- [ ] `CLAUDE.md` exists at repo root and documents exact `windows/` commands
- [ ] No files outside the in-scope list are modified (`git status`)
- [ ] `plans/README.md` status row updated

## STOP conditions

Stop and report back (do not improvise) if:
- `LockFreeRingBuffer.cs` is covered by ported upstream Swift parity tests in `AudioAndDetectorTests.cs` — do NOT delete ported upstream parity tests; retain `LockFreeRingBuffer.cs` with a clear parity comment instead.
- You cannot verify the exact 40-char commit SHAs for the GitHub Actions tags (`actions/checkout@v4`, `actions/setup-dotnet@v4`, `actions/upload-artifact@v4`, `actions/download-artifact@v4`, `azure/login@v2`) — never fabricate commit SHAs; stop and report if offline/unable to look them up.
- Any cited file or line in "Current state" has drifted significantly.

## Maintenance notes

- Whenever a new NuGet package with native binaries is added to `Directory.Packages.props`, reproduce its license notice directly in `windows/THIRD_PARTY_NOTICES.md` rather than deferring it to a future plan.
- Keep `CLAUDE.md` short and factual; update it if build commands or directory boundaries change.
