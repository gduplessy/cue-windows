# Plan 022: Build the stealth HUD, visual cards, link chips, and the detected-call / auto-end banners

> **Executor instructions**: Follow this plan step by step. Run every
> verification command and confirm the expected result before moving to the
> next step. If anything in the "STOP conditions" section occurs, stop and
> report — do not improvise. When done, update the status row for this plan
> in `plans/README.md` — unless a reviewer dispatched you and told you they
> maintain the index.
>
> **Drift check (run first)**: `git diff --stat ed90b84..HEAD -- Sources/CueApp/HUDPanel.swift Sources/CueApp/HUD Sources/CueApp/VisualCardView.swift Sources/CueApp/LinkChipsView.swift`
> If any listed file changed since this plan was written, compare the
> "Current state" facts against the live code before proceeding; on a
> mismatch, treat it as a STOP condition.

## Status

- **Priority**: P1
- **Effort**: L
- **Risk**: MED
- **Depends on**: plans/003-spike-stealth-hud.md, plans/021-app-shell-tray-hotkeys-settings.md
- **Category**: migration
- **Planned at**: commit `ed90b84`, 2026-12-06

## Why this matters

The HUD is the product surface during a call: brief/dossier, live coach tip cards, "Likely Next" questions,
transcript drawer, post-call summary. It must float above the call app without stealing focus and stay
invisible in screen shares when Stealth is on. Link chips open documents during a call, so they are also a
security boundary (Windows protocol handlers are a known code-execution surface).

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

- Read `windows/spikes/StealthSpike/FINDINGS.md` (plan 003): the window style that stays hidden in all tested capture paths is binding.
- Swift UI to port (read each fully): `Sources/CueApp/HUDPanel.swift` (507: `StealthFloatingPanel`, banner controller, `ensurePanelOnScreen`), `Sources/CueApp/HUD/` — `HUDView` (448), `HUDHeaderView` (286), `HUDIdleView` (214), `HUDDossierCardView` (226), `HUDTipCardView` (389), `HUDPreemptedQuestionsView` (138), `HUDTranscriptDrawerView` (73), `HUDPostCallView` (260), `HUDTheme` (353: colors, fonts, spacing — port as a WPF `ResourceDictionary`), `Sources/CueApp/VisualCardView.swift` (536: metrics, table, bar/hbar/line chart, quote, person, checklist), `Sources/CueApp/LinkChipsView.swift` (185).
- `Sources/CueApp/DemoScreenshotRenderer.swift` (492) is a marketing-screenshot tool — do not port.
- View models bind to `CallOrchestrator` (an `ObservableObject` from plan 019).
- Window: borderless WPF window with `WS_EX_TOOLWINDOW | WS_EX_NOACTIVATE | WS_EX_TOPMOST`; remove `WS_EX_NOACTIVATE` only while the "Ask" text box has keyboard focus, restore on blur. Stealth: `SetWindowDisplayAffinity(hwnd, WDA_EXCLUDEFROMCAPTURE)` when `AppSettings.StealthModeEnabled`, reapplied after every `SourceInitialized`/re-show; if the call fails, show a header warning "Stealth unavailable".
- Multi-monitor/DPI: per-monitor-v2 manifest (plan 001/021); persist position per monitor configuration; on `WM_DISPLAYCHANGE`/`WM_DPICHANGED` clamp to the work area (port `ensurePanelOnScreen`).
- Charts: `LiveChartsCore.SkiaSharpView.WPF` (MIT) for bar/hbar/line.
- Link opening policy (`LinkLauncher` in `Cue.Platform.Windows/Shell/`): only URLs that pass the ported `CardLink.ValidatedURL` (plan 007) AND whose scheme is `https`, `http`, or `mailto` are opened with `Process.Start(new ProcessStartInfo(url) { UseShellExecute = true })`. `file:` links to existing local paths → `explorer.exe /select,"<path>"` (reveal, never execute). Everything else → copy to clipboard with a toast. Never call ShellExecute on `.exe .bat .cmd .ps1 .lnk .url .hta .js .vbs .msi .scr`.
- Banners: call-detected banner (Start / Dismiss; dismissing calls `CallDetector.DismissCurrentDetection`) and auto-end countdown banner (Keep listening / End now) — small topmost no-activate windows near the tray area; they also respect Stealth.
- Bluetooth Hands-Free hint: when `IAudioOutputRouteMonitor.Current.IsBluetoothHandsFree` (plan 015), show a dismissible header hint "Headset in call mode: audio quality reduced".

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

**In scope**: `windows/src/Cue.App/Hud/**`, `windows/src/Cue.App/Banners/**`, `windows/src/Cue.App/Theme/**`, `windows/src/Cue.Platform.Windows/{Windowing,Shell}/**`, tests, `windows/Directory.Packages.props`, `windows/UPSTREAM_SYNC.md`.
**Out of scope**: orchestrator logic changes, Settings (plan 021), upstream files.

## Git workflow

- Branch from the latest `main`: `git switch main && git pull && git switch -c win/022-hud-stealth-cards-banners`.
- Conventional commits, matching repo history (e.g. `fix(calendar): add Hardened Runtime calendars entitlement…`). Use scope `win-<area>`, e.g. `feat(win-core): port CallEndStateMachine`.
- Commit per step or logical unit. Do NOT push or open a PR unless the operator told you to; if told to push, push only to `origin` (the fork).


## Steps

### Step 1: `HudWindow` shell with styles, Stealth, focus behavior, position persistence
**Verify**: manual: Stealth matrix rows "Teams share" and "Snipping Tool" from the spike show the HUD hidden; clicking the HUD does not take focus from Notepad.
### Step 2: Theme resource dictionary from `HUDTheme.swift` (same colors/spacing values)
### Step 3: Views in order Header → Idle → Dossier → Tip cards → Likely Next → Transcript drawer → Post-call
**Verify**: run `Cue.Harness`-style demo: add a debug menu item (Debug builds only) calling `CallOrchestrator.InjectDemoRichCards()`; every card type renders.
### Step 4: Visual cards + charts; link chips with `LinkLauncher`
**Verify**: unit tests for `LinkLauncher.Decide(url)` → `Open | Reveal | CopyOnly` covering `https://…`, `mailto:`, `file:///C:/x.pdf`, `file://server/share/x`, `ms-msdt:…`, `search-ms:…`, `javascript:…`, a `.lnk` path.
### Step 5: Banners (detected call, auto-end countdown) wired to `CallDetector` / `CallOrchestrator.PendingAutoEnd`
**Verify**: manual with a real call: banner appears; countdown "Keep listening" cancels auto-end.

## Test plan

`LinkLauncher` unit tests (≥ 10 cases); view-model unit tests for tip ordering (pinned first) if logic lives in the VM; manual UI checklist with screenshots attached to the PR (with Stealth OFF).

## Done criteria

- [ ] `dotnet build windows/Cue.sln -c Debug` → `0 Warning(s)`, `0 Error(s)`
- [ ] `dotnet test windows/Cue.sln --filter "Category!=Device"` → `Failed: 0`
- [ ] `dotnet format windows/Cue.sln --verify-no-changes` exits 0
- [ ] Upstream untouched: `git diff --stat main -- Sources Tests Package.swift scripts Resources .github/workflows/ci.yml .github/workflows/release.yml LICENSE` prints nothing
- [ ] `plans/README.md` status row for this plan updated
- [ ] `LinkLauncherTests` pass
- [ ] Operator confirms HUD hidden in Zoom, Teams, Meet (Chrome) shares with Stealth ON and visible with Stealth OFF

## STOP conditions

- The drift check shows an in-scope upstream Swift file changed and the facts in "Current state" no longer match.
- A verification step fails twice after a reasonable fix attempt.
- The work appears to require editing anything outside `windows/` and `plans/README.md` (upstream Swift sources are read-only).
- FINDINGS shows the transparent window leaks into captures — use the opaque fallback FINDINGS recommends; if none works, stop.

## Maintenance notes

- Any new card type upstream needs a `CardVisual` case (plan 007) plus a view here.
- `LinkLauncher` is security-sensitive: changes need review against the blocked-extension and scheme lists.
