# Plan 007: Port the data models and settings store to `Cue.Core`

> **Executor instructions**: Follow this plan step by step. Run every
> verification command and confirm the expected result before moving to the
> next step. If anything in the "STOP conditions" section occurs, stop and
> report — do not improvise. When done, update the status row for this plan
> in `plans/README.md` — unless a reviewer dispatched you and told you they
> maintain the index.
>
> **Drift check (run first)**: `git diff --stat ed90b84..HEAD -- macos/Sources/CueCore/Models macos/Sources/CueCore/Memory/MemoryModels.swift macos/Tests/CueCoreTests/VocabularyAndSettingsTests.swift macos/Tests/CueCoreTests/PersistenceAndSecurityTests.swift`
> If any listed file changed since this plan was written, compare the
> "Current state" facts against the live code before proceeding; on a
> mismatch, treat it as a STOP condition.

## Status

- **Priority**: P1
- **Effort**: L
- **Risk**: LOW
- **Depends on**: plans/001-scaffold-windows-solution.md
- **Category**: migration
- **Planned at**: commit `ed90b84`, 2026-12-06

## Why this matters

Every other part of the port (prompts, context store, memory, exporter, UI) passes these types around:
transcript segments, tip cards, visual cards, links, dossiers, post-call reports, memory patches, and the
`AppSettings` schema with its migrations. Porting them first, with their tests, gives every later plan a
stable vocabulary and catches JSON-compatibility mistakes early, while the code is still small.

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

Files to port (Swift is the spec — read each fully):
- `macos/Sources/CueCore/Models/CallModels.swift` (583 lines) — `AudioChannel`, `TranscriptSegment`, `TipKind`, `TipPriority`, `TipCard`, `PreemptedQuestion`, `WorkerState`, `ResearchWorkerStatus`, `CallDossier`, `DetectedCall`, `AgentBackendChoice`, `PostCallReport`, `AppSettings`.
- `macos/Sources/CueCore/Models/VisualModels.swift` (648) — `LinkKind`, `CardLink` (URL scheme allowlist: `validatedURL`), `MetricItem`, `TableVisual`, `ChartStyle`, `ChartPoint`, `ChartVisual`, `QuoteVisual`, `PersonVisual`, `ChecklistItem`, `CardVisual`, `LenientCardVisual`.
- `macos/Sources/CueCore/Models/SettingsStore.swift` (376) — `SettingsStore` (UserDefaults JSON at key `com.cueapp.Cue.settings.v1`, corrupted-data backup at `…v1.corrupted_backup`, `migrateIfNeeded` v1→v2→v3), `VocabularyHelper`, `AppSettings` extensions.
- `macos/Sources/CueCore/Memory/MemoryModels.swift` (649) — `MemoryEntityKind`, `MemoryFrontmatter`, `MemoryPatch` and the other memory DTOs (models only; the store is plan 013).

Facts that need Windows decisions (already decided — apply them):
- `AppSettings.default` (`CallModels.swift:441-480`) uses `FileManager.default.homeDirectoryForCurrentUser` and `NSFullUserName()`. In C#, create `Cue.Core/Platform/CuePaths.cs`: a static class with overridable `Func<string>` providers — `Home` (default `Environment.GetFolderPath(SpecialFolder.UserProfile)`), `Documents` (default `SpecialFolder.MyDocuments`, which follows OneDrive redirection), `LocalAppData`, `AppData`, and `UserFullName` (default `Environment.UserName`; `Cue.Platform.Windows` will later override with the display name). Defaults: `exportDirectory = Path.Combine(Documents, "Cue Calls")`, `memoryDirectory = Path.Combine(Documents, "Cue Calls", "Memory")`, `workingDirectory = Home`.
- Keep the field name `useAppleCalendar` unchanged in JSON (schema parity); add an XML doc comment: "On Windows: enables calendar context from the signed-in calendar provider."
- `SettingsStore` storage: introduce `ISettingsStorage` (`byte[]? Read()`, `void Write(byte[] data)`, `void WriteCorruptedBackup(byte[] data)`, `bool HasNonDataValue { get; }`) with `FileSettingsStorage` (`%APPDATA%\Cue\settings.json`, atomic write: temp file + `File.Replace`/`File.Move(overwrite:true)`, backup `settings.corrupted-backup.json`) and `InMemorySettingsStorage` for tests. `HasNonDataValue` maps the Swift "non-Data value" case to "the settings path exists but is a directory".
- `CardLink.validatedURL` must also reject Windows-dangerous schemes even if the Swift allowlist would pass them: it is an allowlist, so verify that `ms-msdt:`, `search-ms:`, `ms-officecmd:`, `ms-excel:`, `file:` to UNC hosts (`file://server/share`) are rejected; add tests (see Test plan).

Tests to port (Swift → `windows/tests/Cue.Core.Tests/`):
- `macos/Tests/CueCoreTests/VocabularyAndSettingsTests.swift` — all 10 tests.
- From `macos/Tests/CueCoreTests/PersistenceAndSecurityTests.swift`: lines 43 (`CardLink classifies Google Docs…`), 66 (`CardVisual decodes primitives…`), 166 (`CardLink.validatedURL enforces strict scheme allowlist…`), 300 (`CardVisual clamps…`). Put them in `PersistenceAndSecurityTests.cs`; the remaining tests of that suite are ported by plans 012 and 014.
- From `macos/Tests/CueCoreTests/MemoryStoreTests.swift`: line 741 (`AppSettings and PostCallReport decode legacy JSON…`) into `MemoryStoreTests.cs`.
- From `macos/Tests/CueCoreTests/ReleaseUpdaterTests.swift`: line 494 (`AppSettings decodes legacy JSON missing autoCheckForUpdates…`) into `ReleaseUpdaterTests.cs`.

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

**In scope**: `windows/src/Cue.Core/Models/**`, `windows/src/Cue.Core/Memory/MemoryModels.cs`, `windows/src/Cue.Core/Platform/CuePaths.cs`, `windows/tests/Cue.Core.Tests/{VocabularyAndSettingsTests,PersistenceAndSecurityTests,MemoryStoreTests,ReleaseUpdaterTests}.cs`, `windows/UPSTREAM_SYNC.md` (status rows).
**Out of scope**: `MarkdownMemoryStore` (plan 013), `CallExporter` (plan 014), any UI, any upstream file.

## Git workflow

- Branch from `windows-port-plan` (it holds `plans/` and `windows/`; `main` does not until PR #1 merges, after which branch from `main`): `git fetch origin && git switch -c win/007-port-models-and-settings origin/windows-port-plan`.
- Conventional commits, matching repo history (e.g. `fix(calendar): add Hardened Runtime calendars entitlement…`). Use scope `win-<area>`, e.g. `feat(win-core): port CallEndStateMachine`.
- Commit per step or logical unit. Do NOT push or open a PR unless the operator told you to; if told to push, push only to `origin` (the fork).


## Steps

### Step 1: `CuePaths` and simple enums/records
Port `AudioChannel`, `TipKind`, `TipPriority`, `WorkerState`, `AgentBackendChoice`, `LinkKind`, `ChartStyle`, `MemoryEntityKind` first. Serialize enums with the **same raw string values** as Swift (read each `enum … : String` case's raw value; add `[JsonStringEnumMemberName("…")]`).
**Verify**: build → `0 Error(s)`.

### Step 2: Records with custom decoding
Port every struct. Where Swift has a hand-written `init(from decoder:)` with `decodeIfPresent(…) ?? default`, write a `JsonConverter<T>` (or `[JsonConstructor]` + defaults) that reproduces each fallback exactly, including clamps (e.g. `memoryCompactionIntervalCalls` clamped to 3…100).
**Verify**: build → `0 Error(s)`.

### Step 3: `SettingsStore` + `VocabularyHelper`
Port the logic 1:1 on top of `ISettingsStorage`. Keep `currentSettingsVersion = 3` and the v2/v3 migration bodies identical.
**Verify**: build → `0 Error(s)`.

### Step 4: Port the tests listed above
**Verify**: `dotnet test windows/tests/Cue.Core.Tests --filter "FullyQualifiedName~VocabularyAndSettingsTests"` → 10 passed; the other three classes pass their ported tests.

### Step 5: Windows-specific tests
Add to `PersistenceAndSecurityTests.cs`: `CardLinkRejectsWindowsProtocolHandlers` (the five schemes above → `validatedURL` returns null) and to `VocabularyAndSettingsTests.cs`: `FileSettingsStorageWritesAtomicallyAndRecoversFromDirectoryAtPath` (uses a temp dir).
**Verify**: these 2 tests pass.

### Step 6: Ledger
Mark the four Swift files `DONE` in `windows/UPSTREAM_SYNC.md` with their C# paths.

## Test plan

- 10 + 4 + 1 + 1 ported tests, + 2 Windows tests. Pattern: Swift test bodies one-for-one (see "Porting conventions").
- Decoding tests must use the **same JSON literals** as the Swift tests (copy them verbatim into C# raw string literals `"""…"""`).

## Done criteria

- [ ] `dotnet build windows/Cue.sln -c Debug` → `0 Warning(s)`, `0 Error(s)`
- [ ] `dotnet test windows/Cue.sln --filter "Category!=Device"` → `Failed: 0`
- [ ] `dotnet format windows/Cue.sln --verify-no-changes` exits 0
- [ ] Upstream untouched: `git diff --stat main -- macos .github/workflows/ci.yml .github/workflows/release.yml LICENSE` prints nothing
- [ ] `plans/README.md` status row for this plan updated
- [ ] `dotnet test windows/tests/Cue.Core.Tests` → 18 new tests passed (plus scaffold test)
- [ ] `grep -rn "Environment.GetFolderPath" windows/src/Cue.Core` → matches only in `Platform/CuePaths.cs`

## STOP conditions

- The drift check shows an in-scope upstream Swift file changed and the facts in "Current state" no longer match.
- A verification step fails twice after a reasonable fix attempt.
- The work appears to require editing anything outside `windows/` and `plans/README.md` (upstream Swift sources are read-only).
- A Swift type in these files depends on a type not listed here (e.g. something from `Agents/`) — report it instead of porting extra files.
- `System.Text.Json` cannot reproduce a Swift decoding fallback without changing the JSON shape — report the type and field.

## Maintenance notes

- Upstream adds settings fields regularly; each sync must update the converter defaults, not just the properties.
- `CuePaths` is the only place Core touches the file system layout; reviewers should reject new `Environment.GetFolderPath` calls elsewhere in Core.
