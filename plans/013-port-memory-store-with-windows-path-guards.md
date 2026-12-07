# Plan 013: Port the Markdown memory store and harden its path guards for Windows

> **Executor instructions**: Follow this plan step by step. Run every
> verification command and confirm the expected result before moving to the
> next step. If anything in the "STOP conditions" section occurs, stop and
> report — do not improvise. When done, update the status row for this plan
> in `plans/README.md` — unless a reviewer dispatched you and told you they
> maintain the index.
>
> **Drift check (run first)**: `git diff --stat ed90b84..HEAD -- Sources/CueCore/Memory/MarkdownMemoryStore.swift Tests/CueCoreTests/MemoryStoreTests.swift`
> If any listed file changed since this plan was written, compare the
> "Current state" facts against the live code before proceeding; on a
> mismatch, treat it as a STOP condition.

## Status

- **Priority**: P1
- **Effort**: L
- **Risk**: HIGH
- **Depends on**: plans/007-port-models-and-settings.md, plans/008-port-logger-and-text-heuristics.md
- **Category**: security
- **Planned at**: commit `ed90b84`, 2026-12-06

## Why this matters

Cue writes AI-produced updates into a folder of Markdown files (people, orgs, topics). Entity names come from
live call audio — untrusted input — and become file names. Upstream guards against path traversal with POSIX
assumptions. Windows adds new escape routes: drive letters, UNC paths, alternate data streams (`file.md:x`),
reserved device names (`CON`, `NUL`, `COM1`), trailing dots/spaces, case-insensitive paths, and junctions. A
missed case lets a caller say a crafted name and make Cue write outside the vault. This plan ports the store
1:1 and makes the guard Windows-safe, test-first.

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

### Porting conventions (Swift → C#)

- **Names stay 1:1** so future upstream diffs port mechanically: Swift type `CallEndStateMachine` → C# `CallEndStateMachine`; members become PascalCase (`selectBestMeeting` → `SelectBestMeeting`, `isFinal` → `IsFinal`). Enum cases → PascalCase enum members. Keep one C# file per Swift file, same base name, in a folder mirroring `Sources/CueCore/<Folder>/`. Namespace `Cue.Core.<Folder>` (e.g. `Cue.Core.Audio`).
- Swift `struct` with value semantics → C# `record struct` or `sealed record` (use `record struct` for small hot-path values, `sealed record` otherwise). Swift `mutating func` on a value type → keep the type a `struct` and mutate in place, or return a new instance — match how the Swift caller uses it.
- Swift `actor` → `sealed class` that serializes access with a private `SemaphoreSlim(1,1)` (async methods) or `lock` (sync methods). Swift `async throws` → `Task<T>` + exceptions. `Sendable` closures → `Action<T>` / `Func<T>`.
- Swift `Codable` → `System.Text.Json` with `JsonSerializerDefaults.Web` (camelCase) so the JSON field names match the Swift ones exactly. Missing keys must decode to the same defaults the Swift `init(from:)` uses — read the Swift decoder for each type, not just the property defaults.
- `Date` → `DateTimeOffset`; `TimeInterval` → `double` seconds (keep units identical to Swift; do not switch to `TimeSpan` in ported logic). Inject time as a parameter wherever Swift does (`at now: Date`) — never call `DateTimeOffset.Now` inside logic Swift receives as a parameter.
- Regex: Swift `NSRegularExpression`/`Regex` → `System.Text.RegularExpressions.Regex` with `RegexOptions.CultureInvariant`; string comparisons use `StringComparison.Ordinal`/`OrdinalIgnoreCase` unless Swift uses locale-aware APIs.
- Every C# file ported from Swift starts with: `// Ported from Sources/CueCore/<path>.swift @ upstream 3c93cab` — the sync process (§7 of the design doc) relies on this header.
- **Tests**: each Swift `@Suite` becomes one xUnit test class in `windows/tests/Cue.Core.Tests/<SameFileName>.cs`. Each `@Test("description") func name()` becomes `[Fact(DisplayName = "description")] public void Name()` (or `async Task`). Port assertions one-for-one (`#expect(a == b)` → `Assert.Equal(b, a)`); do not weaken, merge, or drop assertions. If a Swift test is impossible on Windows (macOS-only API), port it as `[Fact(Skip = "macOS-only: <reason>")]` and add a Windows-equivalent test next to it when the plan says so.

- `Sources/CueCore/Memory/MarkdownMemoryStore.swift` (2980) — `public actor MarkdownMemoryStore`, `MemoryStoreError`. Key guard (`validatedFileURL`, lines 466–511), abbreviated:
  ```swift
  if trimmed.hasPrefix("/") || trimmed.hasPrefix("~") || trimmed.contains("\\")
     || trimmed.unicodeScalars.contains(where: { CharacterSet.controlCharacters.contains($0) }) { throw … }
  let pathComponents = trimmed.split(separator: "/").map(String.init)
  if pathComponents.isEmpty || pathComponents.contains("..") || pathComponents.contains(".") { throw … }
  let candidate = rootURL.appendingPathComponent(trimmed).standardizedFileURL
  guard candidatePath.hasPrefix(rootPath + "/") else { throw … }
  // then the same containment check after resolvingSymlinksInPath() when root/parent exist
  ```
- `slugify` (line 236): diacritic/case folding, keeps `[a-z0-9]`, collapses others to `-`, trims dashes; non-Latin names get deterministic hash slugs (see the test at `MemoryStoreTests.swift:932`).
- Writes: read the store for how files are written. On Windows use write-to-temp-in-same-directory + `File.Replace` (or `File.Move(…, overwrite: true)` when the target does not exist), with up to 3 retries 100 ms apart on `IOException` sharing violations (OneDrive/antivirus).

Windows guard rules (all must reject with `MemoryStoreError.PathTraversalBlocked`):
1. Any `:` anywhere (drive letters `C:`, ADS `a.md:evil`).
2. Leading `\\`, `//`, `\\?\`, `\\.\`; any `\`.
3. Any component (case-insensitive, before or after the extension) equal to `CON PRN AUX NUL COM1-COM9 LPT1-LPT9` (also with superscript digits `COM¹`…`COM³`).
4. Any component ending in `.` or space; any component containing `< > " | ? *` or chars < 0x20.
5. Containment checks compare with `StringComparison.OrdinalIgnoreCase` using `Path.GetFullPath` and a trailing `Path.DirectorySeparatorChar`.
6. Reparse points: if any existing directory between root (exclusive) and candidate has `FileAttributes.ReparsePoint`, resolve its final target (`Directory.ResolveLinkTarget(path, returnFinalTarget: true)`) and require containment in the resolved root; reject if unresolvable.

Tests to port: all of `Tests/CueCoreTests/MemoryStoreTests.swift` except line 741 (already ported in plan 007): 22 tests → `MemoryStoreTests.cs`. Tests use temp directories; on Windows use `Path.Combine(Path.GetTempPath(), "cue-tests", Guid.NewGuid().ToString("N"))` and delete in `Dispose`.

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

**In scope**: `windows/src/Cue.Core/Memory/MarkdownMemoryStore.cs` (may be split into `partial class` files `MarkdownMemoryStore.*.cs` by Swift `// MARK:` sections), `windows/tests/Cue.Core.Tests/{MemoryStoreTests,MemoryPathGuardTests}.cs`, `windows/UPSTREAM_SYNC.md`.
**Out of scope**: memory orchestration (plan 019), upstream files.

## Git workflow

- Branch from `windows-port-plan` (it holds `plans/` and `windows/`; `main` does not until PR #1 merges, after which branch from `main`): `git fetch origin && git switch -c win/013-port-memory-store-with-windows-path-guards origin/windows-port-plan`.
- Conventional commits, matching repo history (e.g. `fix(calendar): add Hardened Runtime calendars entitlement…`). Use scope `win-<area>`, e.g. `feat(win-core): port CallEndStateMachine`.
- Commit per step or logical unit. Do NOT push or open a PR unless the operator told you to; if told to push, push only to `origin` (the fork).


## Steps

### Step 1: Write the Windows guard tests first (`MemoryPathGuardTests.cs`)
One `[Theory]` with `[InlineData]` per rule above, ≥ 25 malicious inputs (e.g. `C:/x.md`, `people/a.md:ads`, `\\\\srv\\share\\x.md`, `people/CON.md`, `people/con`, `people/nul.txt`, `people/COM1.md`, `people/x.md.`, `people/x.md `, `people/a|b.md`, `People/../../x.md`, `people/./x.md`, `~/.ssh/x`, `/etc/x`). Plus a junction test: create `<vault>/people/link` as a junction to a temp dir outside the vault (`Directory.CreateSymbolicLink` needs admin or Developer Mode; use `mklink /J` via `Process` in the test, skip with a clear message if it fails) and assert writes through it are rejected. Plus positives: `people/priya-nair.md`, `orgs/acme.md`, `MEMORY.md`.
**Verify**: tests compile; they fail (store not ported yet) — expected.

### Step 2: Port the store, section by section, keeping Swift method order
**Verify**: build → `0 Error(s)`.

### Step 3: Implement `ValidatedFileUrl` with Swift rules + Windows rules 1–6
**Verify**: `--filter "FullyQualifiedName~MemoryPathGuardTests"` → 0 failed.

### Step 4: Port the 22 Swift tests
**Verify**: `--filter "FullyQualifiedName~MemoryStoreTests"` → 0 failed (23 incl. plan 007's).

### Step 5: Ledger.

## Test plan

22 ported + ≥ 26 guard cases + junction test. Pattern: Swift `MemoryStoreTests.swift:485` (`Slugification and path validation…`).

## Done criteria

- [ ] `dotnet build windows/Cue.sln -c Debug` → `0 Warning(s)`, `0 Error(s)`
- [ ] `dotnet test windows/Cue.sln --filter "Category!=Device"` → `Failed: 0`
- [ ] `dotnet format windows/Cue.sln --verify-no-changes` exits 0
- [ ] Upstream untouched: `git diff --stat main -- Sources Tests Package.swift scripts Resources .github/workflows/ci.yml .github/workflows/release.yml LICENSE` prints nothing
- [ ] `plans/README.md` status row for this plan updated
- [ ] `MemoryStoreTests` and `MemoryPathGuardTests` → 0 failed
- [ ] `Select-String windows/src/Cue.Core/Memory/*.cs -Pattern "StringComparison.Ordinal\)" ` — every path-prefix comparison uses `OrdinalIgnoreCase` (reviewer checks the matches)

## STOP conditions

- The drift check shows an in-scope upstream Swift file changed and the facts in "Current state" no longer match.
- A verification step fails twice after a reasonable fix attempt.
- The work appears to require editing anything outside `windows/` and `plans/README.md` (upstream Swift sources are read-only).
- A Swift test expects a slug or path that the Windows rules reject (e.g. a legitimate name slugifying to `con`) — stop and report; the fix is likely a slug suffix rule, which needs a decision.
- Rule 6 cannot be implemented without admin rights in tests — keep the test as skipped with explanation; do not weaken the production check.

## Maintenance notes

- This is the most security-sensitive file in Core. Every upstream change touching `validatedFileURL`, `slugify`, or file writes needs a security-focused review on Windows.
- The Windows guard rules are platform-neutral hardening; consider offering rules 1–4 upstream.
