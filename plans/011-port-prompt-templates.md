# Plan 011: Port prompt templates, structured agent outputs, and the calendar meeting context

> **Executor instructions**: Follow this plan step by step. Run every
> verification command and confirm the expected result before moving to the
> next step. If anything in the "STOP conditions" section occurs, stop and
> report — do not improvise. When done, update the status row for this plan
> in `plans/README.md` — unless a reviewer dispatched you and told you they
> maintain the index.
>
> **Drift check (run first)**: `git diff --stat ed90b84..HEAD -- macos/Sources/CueCore/Agents/PromptTemplates.swift macos/Sources/CueCore/Calendar/CalendarEventProvider.swift macos/Tests/CueCoreTests/OrchestratorAndPromptsTests.swift macos/Tests/CueCoreTests/CalendarEventProviderTests.swift`
> If any listed file changed since this plan was written, compare the
> "Current state" facts against the live code before proceeding; on a
> mismatch, treat it as a STOP condition.

## Status

- **Priority**: P1
- **Effort**: M
- **Risk**: LOW
- **Depends on**: plans/007-port-models-and-settings.md, plans/008-port-logger-and-text-heuristics.md
- **Category**: migration
- **Planned at**: commit `ed90b84`, 2026-12-06

## Carry-over from plan 007 (binding)

- Plan 007 ported the Swift test at `macos/Tests/CueCoreTests/PersistenceAndSecurityTests.swift:66` as a **skipped** test, with a skip reason that names plan 011. It needs `PromptTemplates.decodeJSON` and `ResearchWorkerOutput`, which this plan ports.
- Plan 007 also added an interim test that decodes the same visual JSON through `LenientCardVisual`.
- In this plan:
  - Un-skip that test and make it pass against your `PromptTemplates.DecodeJson` / `ResearchWorkerOutput`.
  - Delete the interim test only if the un-skipped test covers the same assertions.
  - Update the matching `windows/UPSTREAM_SYNC.md` note.
- Done criterion: `git grep -n "plan 011" windows/tests` returns no `Skip =` line.
## Why this matters

Prompt wording is Cue's product: it decides when the coach stays silent, how research is scoped, and how
agents' JSON outputs are decoded. Upstream versions its prompts carefully (tests reference `v1.0.5`, `v1.1.0`,
`v1.3.1`), and a single dropped sentence changes behavior. Porting the templates verbatim with all their
tests, plus the calendar meeting context they embed, makes the Windows app behave exactly like macOS.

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

Files to port:
- `macos/Sources/CueCore/Agents/PromptTemplates.swift` (959) — output payloads (`CoachTurnOutput`, `CardLinkPayload`, `CoachTipPayload`, `ResearchRequestPayload`, `ResearchWorkerOutput`, `PreemptorOutput`, `PreemptQuestionPayload`, `DossierOutput`, `PostCallSummaryOutput`), `PromptTemplates` (system prompts, prompt builders, fenced/preamble JSON decoding), `PreemptedQuestionFilter`. References `CallContextStore` in one place — check where; if it is a parameter type, define the minimal interface `ICallContextSnapshot` it needs and STOP if more than that is required (`CallContextStore` itself is plan 012).
- `macos/Sources/CueCore/Calendar/CalendarEventProvider.swift` — port **only the pure parts**: `CalendarAccessStatus`, `CalendarAttendee`, `CalendarMeetingContext` (incl. `detectVideoConferenceLink`, `vocabularyTerms`, `formattedPromptBlock`, sanitizers), `CalendarFetchResult`, and the static `selectBestMeeting(…)` + its private `scoreMeeting`/`hasVideoConferenceLink` helpers (lines ~572–690). Put the static selection logic in `CalendarMeetingSelector`. **Do not port** EventKit code (`authorizationStatus`, `requestAccess`, `loadMappedEvents`, `mapEvent`, `EKParticipant` helpers) — plan 023 supplies Google Calendar instead.
- Text must be copied **character for character** (including Unicode punctuation and blank lines). Use C# raw string literals (`"""…"""`) and `$$"""…"""` interpolation where Swift interpolates.

Tests to port:
- `macos/Tests/CueCoreTests/OrchestratorAndPromptsTests.swift`: the PromptTemplates/PreemptedQuestionFilter/ResearchWorkerOutput tests — lines 33, 173, 188, 259, 436, 538, 648, 675, 1079, 1478, 1659, 1742, 1792, 1814, 1842, 1869, 2155, 2451. If any of them also asserts on `CallContextStore` or `CallOrchestrator`, port it in plan 012/019 instead and note it.
- Lines 799 and 844 (Tier 0 `AppleFoundationQuestionExtractor`) → port as `[Fact(Skip = "Tier 0 Apple Foundation Models not ported (Windows v1)")]` with the original description.
- `macos/Tests/CueCoreTests/CalendarEventProviderTests.swift`: all tests except line 615 (`App bundle entitlements and Info.plist…`), which becomes `Skip = "macOS bundle entitlements"`. Test helpers there construct `CalendarMeetingContext` directly — port helpers too.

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

**In scope**: `windows/src/Cue.Core/Agents/PromptTemplates.cs`, `windows/src/Cue.Core/Calendar/{CalendarModels,CalendarMeetingSelector}.cs`, `windows/tests/Cue.Core.Tests/{OrchestratorAndPromptsTests,CalendarEventProviderTests}.cs`, `windows/UPSTREAM_SYNC.md`.
**Out of scope**: `CallContextStore` (plan 012), orchestrator (plan 019), Google Calendar fetching (plan 023). Do not "improve" prompt wording, even typos.

## Git workflow

- Branch from `windows-port-plan` (it holds `plans/` and `windows/`; `main` does not until PR #1 merges, after which branch from `main`): `git fetch origin && git switch -c win/011-port-prompt-templates origin/windows-port-plan`.
- Conventional commits, matching repo history (e.g. `fix(calendar): add Hardened Runtime calendars entitlement…`). Use scope `win-<area>`, e.g. `feat(win-core): port CallEndStateMachine`.
- Commit per step or logical unit. Do NOT push or open a PR unless the operator told you to; if told to push, push only to `origin` (the fork).


## Steps

### Step 1: Port output payloads + JSON decoding helpers (fenced ```json blocks, leading prose)
**Verify**: ported test at Swift line 33 passes.

### Step 2: Port all system prompts and builders verbatim; port `PreemptedQuestionFilter`
Mentions of macOS (e.g. "Apple Calendar") stay as in Swift for now — record them in the ledger as "wording follow-up" rather than editing.
**Verify**: the prompt tests listed above pass.

### Step 3: Port calendar pure logic
**Verify**: `--filter "FullyQualifiedName~CalendarEventProviderTests"` → all pass except 1 skipped.

### Step 4: Byte-equality guard
Add test `PromptTemplatesMatchSwiftSourceSnapshots`: for 4 static system prompts with no interpolation, extract the literal from the Swift source at test time (read `macos/Sources/CueCore/Agents/PromptTemplates.swift` relative to the repo root, locate the `"""` block by its property name) and assert it equals the C# string. This catches drift on every sync.
**Verify**: that test passes.

### Step 5: Ledger.

## Test plan

~18 ported prompt tests, ~9 calendar tests, 2 skipped Tier 0 tests, 1 skipped entitlements test, 1 snapshot guard.

## Done criteria

- [ ] `dotnet build windows/Cue.sln -c Debug` → `0 Warning(s)`, `0 Error(s)`
- [ ] `dotnet test windows/Cue.sln --filter "Category!=Device"` → `Failed: 0`
- [ ] `dotnet format windows/Cue.sln --verify-no-changes` exits 0
- [ ] Upstream untouched: `git diff --stat main -- macos .github/workflows/ci.yml .github/workflows/release.yml LICENSE` prints nothing
- [ ] `plans/README.md` status row for this plan updated
- [ ] `OrchestratorAndPromptsTests` and `CalendarEventProviderTests` → 0 failed; skipped count exactly 3
- [ ] Snapshot guard test passes

## STOP conditions

- The drift check shows an in-scope upstream Swift file changed and the facts in "Current state" no longer match.
- A verification step fails twice after a reasonable fix attempt.
- The work appears to require editing anything outside `windows/` and `plans/README.md` (upstream Swift sources are read-only).
- `PromptTemplates` needs more of `CallContextStore` than a narrow read-only interface — stop and report the members needed; plan 012 may need to come first.

## Maintenance notes

- Prompt files churn most upstream; the snapshot guard turns silent drift into a failing test. Extend it to more prompts as you go.
- Windows-specific prompt wording (e.g. "Windows" instead of "macOS") should be a deliberate, separate change after parity, not mixed into ports.
