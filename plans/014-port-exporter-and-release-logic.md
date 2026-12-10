# Plan 014: Port the Markdown call exporter and the release-version/checksum logic

> **Executor instructions**: Follow this plan step by step. Run every
> verification command and confirm the expected result before moving to the
> next step. If anything in the "STOP conditions" section occurs, stop and
> report — do not improvise. When done, update the status row for this plan
> in `plans/README.md` — unless a reviewer dispatched you and told you they
> maintain the index.
>
> **Drift check (run first)**: `git diff --stat ed90b84..HEAD -- macos/Sources/CueCore/Persistence/CallExporter.swift macos/Sources/CueCore/Updates/ReleaseUpdater.swift macos/Tests/CueCoreTests/PersistenceAndSecurityTests.swift macos/Tests/CueCoreTests/ReleaseUpdaterTests.swift`
> If any listed file changed since this plan was written, compare the
> "Current state" facts against the live code before proceeding; on a
> mismatch, treat it as a STOP condition.

## Status

- **Priority**: P2
- **Effort**: S
- **Risk**: LOW
- **Depends on**: plans/012-port-call-context-store.md
- **Category**: migration
- **Planned at**: commit `ed90b84`, 2026-12-06

## Why this matters

After a call, Cue saves a Markdown report (summary, transcript, tips, visual tables, referenced docs). The
exporter must produce identical files on Windows and must sanitize file names for Windows rules. The updater's
version parsing and checksum verification are pure and security-relevant; porting them now means plan 024
(packaging/updates) only has to add the Windows install mechanics.

## Current state

### Repository facts (apply to every Windows-port plan)

- This repo is `gduplessy/cue-windows`, an unofficial Windows port of the MIT-licensed macOS app `maccman/cue`. The only git remote is `origin` = `https://github.com/gduplessy/cue-windows.git`. Never add `maccman/cue` as a remote you push to.
- The macOS app is Swift 6.2 (SwiftPM): `macos/Sources/CueCore` (logic), `macos/Sources/CueApp` (UI), `macos/Tests/CueCoreTests` (177 Swift Testing `@Test`s). These upstream files are the **behavioral spec** for the port. They must stay byte-for-byte untouched so upstream merges never conflict.
- All Windows code lives under `windows/` (C# / .NET 10, WPF). Layout:
  - `windows/Cue.sln`
  - `windows/src/Cue.Core/` — `net10.0`, pure logic ported 1:1 from `macos/Sources/CueCore`, no Windows APIs
  - `windows/src/Cue.Platform.Windows/` — `net10.0-windows`, Win32/WASAPI/process/OS integration
  - `windows/src/Cue.Speech/` — speech-to-text engine adapters
  - `windows/src/Cue.App/` — WPF app (tray, HUD, settings)
  - `windows/tests/Cue.Core.Tests/` — xUnit port of the Swift tests
  - `windows/tests/Cue.Platform.Tests/` — tests needing real devices; tagged `[Trait("Category","Device")]` and excluded from CI
  - `windows/spikes/` — throwaway Phase-0 console experiments (not in the main solution build)
- Background design doc: `docs/WINDOWS_PORT_PLAN.md` (sections cited as §N). This plan is authoritative for this task if they disagree.

### Porting conventions (Swift → C#)

- **Names stay 1:1** so future upstream diffs port mechanically: Swift type `CallEndStateMachine` → C# `CallEndStateMachine`; members become PascalCase (`selectBestMeeting` → `SelectBestMeeting`, `isFinal` → `IsFinal`). Enum cases → PascalCase enum members. Keep one C# file per Swift file, same base name, in a folder mirroring `macos/Sources/CueCore/<Folder>/`. Namespace `Cue.Core.<Folder>` (e.g. `Cue.Core.Audio`).
- Swift `struct` with value semantics → C# `record struct` or `sealed record` (use `record struct` for small hot-path values, `sealed record` otherwise). Swift `mutating func` on a value type → keep the type a `struct` and mutate in place, or return a new instance — match how the Swift caller uses it.
- Swift `actor` → `sealed class` that serializes access with a private `SemaphoreSlim(1,1)` (async methods) or `lock` (sync methods). Swift `async throws` → `Task<T>` + exceptions. `Sendable` closures → `Action<T>` / `Func<T>`.
- Swift `Codable` → `System.Text.Json` with `JsonSerializerDefaults.Web` (camelCase) so the JSON field names match the Swift ones exactly. Missing keys must decode to the same defaults the Swift `init(from:)` uses — read the Swift decoder for each type, not just the property defaults.
- `Date` → `DateTimeOffset`; `TimeInterval` → `double` seconds (keep units identical to Swift; do not switch to `TimeSpan` in ported logic). Inject time as a parameter wherever Swift does (`at now: Date`) — never call `DateTimeOffset.Now` inside logic Swift receives as a parameter.
- Regex: Swift `NSRegularExpression`/`Regex` → `System.Text.RegularExpressions.Regex` with `RegexOptions.CultureInvariant`; string comparisons use `StringComparison.Ordinal`/`OrdinalIgnoreCase` unless Swift uses locale-aware APIs.
- Every C# file ported from Swift starts with: `// Ported from macos/Sources/CueCore/<path>.swift @ upstream 3c93cab` — the sync process (§7 of the design doc) relies on this header.
- **Tests**: each Swift `@Suite` becomes one xUnit test class in `windows/tests/Cue.Core.Tests/<SameFileName>.cs`. Each `@Test("description") func name()` becomes `[Fact(DisplayName = "description")] public void Name()` (or `async Task`). Port assertions one-for-one (`#expect(a == b)` → `Assert.Equal(b, a)`); do not weaken, merge, or drop assertions. If a Swift test is impossible on Windows (macOS-only API), port it as `[Fact(Skip = "macOS-only: <reason>")]` and add a Windows-equivalent test next to it when the plan says so.

- `macos/Sources/CueCore/Persistence/CallExporter.swift` (254) — `exportMarkdown(…)` (line 6), `markdownTargetURL(for:)` (181), `uniqueFilePath` (186), `sanitizeFilename(_:maxLength: 80)` (215). On Windows `sanitizeFilename` must additionally strip `< > : " / \ | ? *`, control chars, trailing dots/spaces, and avoid reserved device names (append `_` to `CON`, `NUL`, …).
- `macos/Sources/CueCore/Updates/ReleaseUpdater.swift` — port only: `SemanticVersion` (+ comparison), `GitHubReleaseInfo`, `UpdateState`, `ReleaseUpdaterError`, and statics `parseRelease(from:)` (589), `isTrustedDownloadURL` (675), `parseSHA256Checksums` (685), `sha256Hex(of:)` (722), plus private helpers they call (`selectZipAsset`, `parseISO8601Date`, `isValidSHA256Hex`, `normalizeChecksumFilename`). Do not port `parseTeamIdentifier`, `canReplaceAppBundle`, bundle swapping, or networking.
- Windows asset rule: `selectZipAsset` prefers `Cue-*-macOS.zip`; add a parameter `assetPattern` and use `Cue-*-win-x64*` / `Cue-*-win-arm64*` on Windows (exact names are fixed in plan 024; for now accept a pattern argument and default to the Swift behavior so ported tests pass).

Tests to port:
- `macos/Tests/CueCoreTests/PersistenceAndSecurityTests.swift`: lines 8, 34, 110, 152, 210, 250, 387.
- `macos/Tests/CueCoreTests/ReleaseUpdaterTests.swift`: lines 10, 51, 87, 127, 157, 214, 277, 312, 336. Skip 354 and 374 (`Skip = "macOS codesign/app bundle"`). Lines 395 and 439 need networking/updater state — port in plan 024.

## Commands you will need

| Purpose | Command (run from repo root) | Expected on success |
|---|---|---|
| SDK present | `dotnet --list-sdks` | a line starting `10.` |
| Build | `dotnet build windows/Cue.sln -c Debug` | `Build succeeded.` with `0 Warning(s)` and `0 Error(s)` |
| Tests | `dotnet test windows/Cue.sln --filter "Category!=Device"` | `Passed!` with `Failed: 0` |
| One test class | `dotnet test windows/tests/Cue.Core.Tests --filter "FullyQualifiedName~<ClassName>"` | `Failed: 0` |
| Format check | `dotnet format windows/Cue.sln --verify-no-changes` | exit code 0 |
| Upstream untouched | `git diff --stat main -- macos .github/workflows/ci.yml .github/workflows/release.yml LICENSE` | empty output |


## Scope

**In scope**: `windows/src/Cue.Core/Persistence/CallExporter.cs`, `windows/src/Cue.Core/Updates/ReleaseVersioning.cs`, the two test files, `windows/UPSTREAM_SYNC.md`.
**Out of scope**: downloading/installing updates (plan 024), upstream files.

## Git workflow

- Branch from `windows-port-plan` (it holds `plans/` and `windows/`; `main` does not until PR #1 merges, after which branch from `main`): `git fetch origin && git switch -c win/014-port-exporter-and-release-logic origin/windows-port-plan`.
- Conventional commits, matching repo history (e.g. `fix(calendar): add Hardened Runtime calendars entitlement…`). Use scope `win-<area>`, e.g. `feat(win-core): port CallEndStateMachine`.
- Commit per step or logical unit. Do NOT push or open a PR unless the operator told you to; if told to push, push only to `origin` (the fork).


## Steps

### Step 1: Port `CallExporter` with Windows filename rules
**Verify**: ported exporter tests pass.
### Step 2: Port release versioning/checksum logic
**Verify**: ported updater tests pass; 2 skipped.
### Step 3: Windows filename test (new)
`SanitizeFilenameHandlesWindowsReservedNamesAndChars`: `"CON"` → `"CON_"`, `"a:b|c?.md"` → no forbidden chars, `"name. "` → no trailing dot/space, 300-char input → ≤ 80 chars.
**Verify**: passes.
### Step 4: Ledger (`ReleaseUpdater.swift` as `PARTIAL`).

## Test plan

7 + 9 ported, 2 skipped, 1 new.

## Done criteria

- [ ] `dotnet build windows/Cue.sln -c Debug` → `0 Warning(s)`, `0 Error(s)`
- [ ] `dotnet test windows/Cue.sln --filter "Category!=Device"` → `Failed: 0`
- [ ] `dotnet format windows/Cue.sln --verify-no-changes` exits 0
- [ ] Upstream untouched: `git diff --stat main -- macos .github/workflows/ci.yml .github/workflows/release.yml LICENSE` prints nothing
- [ ] `plans/README.md` status row for this plan updated
- [ ] Exporter + updater tests → 0 failed, exactly 2 skipped in `ReleaseUpdaterTests`

## STOP conditions

- The drift check shows an in-scope upstream Swift file changed and the facts in "Current state" no longer match.
- A verification step fails twice after a reasonable fix attempt.
- The work appears to require editing anything outside `windows/` and `plans/README.md` (upstream Swift sources are read-only).

## Maintenance notes

- Exported Markdown is a user-facing format; byte-compare a sample export against the macOS app's output during plan 025 QA.
