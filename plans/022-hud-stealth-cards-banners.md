# Plan 022: Build the stealth HUD, visual cards, link chips, and the detected-call / auto-end banners

> **Executor instructions**: Follow this plan step by step. Run every
> verification command and confirm the expected result before moving to the
> next step. If anything in the "STOP conditions" section occurs, stop and
> report — do not improvise. When done, update the status row for this plan
> in `plans/README.md` — unless a reviewer dispatched you and told you they
> maintain the index.
>
> **Drift check (run first)**: `git diff --stat ed90b84..HEAD -- macos/Sources/CueApp/HUDPanel.swift macos/Sources/CueApp/HUD macos/Sources/CueApp/VisualCardView.swift macos/Sources/CueApp/LinkChipsView.swift`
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

## Spike 003 decisions

Source: `windows/spikes/StealthSpike/FINDINGS.md` (plan 003; Windows 11 24H2 build 26100, two monitors at 100%).
Everything below is binding for this plan; you do not need to re-read FINDINGS to execute, but cite it in the PR.

- **Verdict: GO, translucent rounded window.** `WDA_EXCLUDEFROMCAPTURE` (0x11) works on an `AllowsTransparency=True`
  (layered) WPF window: readback `0x11`, no `ERROR_INVALID_PARAMETER`, and the window is removed completely (no black box,
  outline or shadow) from GDI `BitBlt`, DXGI Desktop Duplication, Windows.Graphics.Capture (monitor), Snipping Tool /
  Win+Shift+S, PrintScreen and Alt+PrintScreen (FINDINGS "Capture matrix"). **No opaque fallback window or custom region
  is needed** (FINDINGS "Verdict").
- **Window recipe** (FINDINGS "Verdict"; reference code `windows/spikes/StealthSpike/HudWindow.cs`, constructor and
  `OnSourceInitialized` at line 70):
  - XAML/ctor: `WindowStyle=None`, `AllowsTransparency=True`, `Background=Transparent`, `ResizeMode=NoResize`, content
    inside a rounded `Border` with the translucent theme brush; `Topmost=True`, `ShowInTaskbar=False`, `ShowActivated=False`.
  - In `SourceInitialized`, in this order:
    1. `GetWindowLongPtr(GWL_EXSTYLE)`, OR in `WS_EX_TOOLWINDOW (0x80) | WS_EX_NOACTIVATE (0x08000000) | WS_EX_TOPMOST (0x8)`,
       clear `WS_EX_APPWINDOW (0x40000)`, `SetWindowLongPtr`.
    2. `SetWindowPos(hwnd, HWND_TOPMOST, 0,0,0,0, SWP_NOMOVE|SWP_NOSIZE|SWP_NOACTIVATE|SWP_FRAMECHANGED)` so the style change takes effect.
    3. Apply Stealth (below) if enabled — still inside `SourceInitialized`, i.e. before the first `Show()` paints, so no
       frame is ever capturable.
- **Stealth recipe** (FINDINGS "Verdict"; reference `HudWindow.SetAffinity`, line 98):
  - ON: `SetWindowDisplayAffinity(hwnd, WDA_EXCLUDEFROMCAPTURE)`; OFF: `SetWindowDisplayAffinity(hwnd, WDA_NONE)`.
    Toggling at runtime is fine; no window recreation needed.
  - **Always** read back with `GetWindowDisplayAffinity` after setting. The readback, not the BOOL return, is the truth.
  - Call it: in `SourceInitialized` of every HUD and banner window; whenever `AppSettings.StealthModeEnabled` changes; and
    after anything that could recreate the HWND. Affinity survives `Hide()`/`Show()` (readback stays `0x11`, FINDINGS
    "Capture matrix" notes, "Persistence"), so re-show does not strictly need it, but re-applying is cheap — do it and
    re-check the readback.
- **Fallback chain when affinity fails** (FINDINGS "Verdict", "`WDA_MONITOR` fallback"):
  1. `0x11` fails with `ERROR_INVALID_PARAMETER` (87) (builds before 19041/2004) → set `WDA_MONITOR` (0x01) and show the
     header warning "Stealth limited: HUD may appear as a black box in screen shares". Expected to be dead code: the app
     TFM is `net10.0-windows10.0.19041.0` (plan 001). On 26100, `0x01` also hid the window.
  2. `0x01` also fails, or the readback after Stealth ON is not the requested value → leave `WDA_NONE` and show the header
     warning "Stealth unavailable: HUD is visible in screen shares". Log the Win32 error and readback.
  3. Never silently claim Stealth is on. The Stealth indicator in the header reflects the readback, not the setting.
- **Focus/topmost results** (FINDINGS "Focus and topmost behavior"):
  - Clicking the HUD (button and body) never changed the foreground window; typing kept going to the call app.
  - Not in Alt+Tab — **only because of `WS_EX_TOOLWINDOW`**. `ShowInTaskbar=False` alone leaves a WPF window in Alt+Tab.
  - Stays above a borderless-fullscreen browser and above a PowerPoint slideshow (z-order). Exclusive-fullscreen apps
    (some games) can still draw over it (design doc §4).
- **Gotchas**:
  - WPF `Window.IsActive` reports `True` after a click even though the foreground did not change. Never use `IsActive`
    as a focus signal for the HUD; use `GetForegroundWindow()`.
  - `PrintWindow(hud, PW_RENDERFULLCONTENT)` returns a black box with Stealth on. It is not a screen-share path; do not
    use `PrintWindow` to test Stealth — use screen-level capture (BitBlt of the screen DC, DXGI duplication, or WGC).
  - A physical PrintScreen key on 24H2 may open the Snipping Tool overlay instead of copying to the clipboard; both are Hidden.
  - UI Automation still exposes the HUD's text to accessibility clients. Not a pixel capture; flag it in privacy copy (owner decision, out of scope here).
  - Automated focus/capture tests use `SendInput` and real windows; concurrent mouse/keyboard input from the operator
    corrupts them. Run them hands-off.
  - Untested by the spike: keyboard input into a HUD text box (the "Ask" box needs the window to activate) and whether
    toggling `WS_EX_NOACTIVATE` at runtime affects affinity. Step 1 verifies both.
- **Reusable spike code** (copy, do not reference — the spike is not in `Cue.sln` and will be deleted):
  - `windows/spikes/StealthSpike/Native.cs` — P/Invoke signatures and constants (`SetWindowDisplayAffinity`,
    `GetWindowDisplayAffinity`, `Get/SetWindowLongPtr`, `SetWindowPos`, `WS_EX_*`, `SWP_*`, `WDA_*`). Copy only what the
    production code uses.
  - `windows/spikes/StealthSpike/HudWindow.cs` — `OnSourceInitialized` (style setup), `SetAffinity` (set + readback + error).
  - `windows/spikes/StealthSpike/Capture.cs` — `GdiScreen`, `DxgiDuplication`, `WgcMonitor` screen captures; and
    `SelfTest.cs` `Classifier` (marker-pixel classification) — basis for the Device test in Step 1.
  - `StealthSpike.exe --hold <outdir> <sec> exclude|monitor|none` — the operator repro harness for R1–R4 below.
- **Still unverified (operator rows, FINDINGS "OPERATOR repro steps")**: Zoom, Teams, Meet in Chrome and Edge, Slack
  huddle, Discord Go Live (R1); OBS Display Capture in WGC and DXGI modes (R2; the underlying APIs self-tested Hidden);
  Remote Desktop / mstsc (R3; RDP has its own composition path, outcome unknown); PowerPoint slideshow foreground + focus
  (R4). See "Manual checks" under Test plan.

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

- Window style and Stealth behavior are fixed by "Spike 003 decisions" above (from `windows/spikes/StealthSpike/FINDINGS.md`). Translucent rounded window: confirmed. Opaque fallback: not needed.
- Swift UI to port (read each fully): `macos/Sources/CueApp/HUDPanel.swift` (507: `StealthFloatingPanel`, banner controller, `ensurePanelOnScreen`), `macos/Sources/CueApp/HUD/` — `HUDView` (448), `HUDHeaderView` (286), `HUDIdleView` (214), `HUDDossierCardView` (226), `HUDTipCardView` (389), `HUDPreemptedQuestionsView` (138), `HUDTranscriptDrawerView` (73), `HUDPostCallView` (260), `HUDTheme` (353: colors, fonts, spacing — port as a WPF `ResourceDictionary`), `macos/Sources/CueApp/VisualCardView.swift` (536: metrics, table, bar/hbar/line chart, quote, person, checklist), `macos/Sources/CueApp/LinkChipsView.swift` (185).
- `macos/Sources/CueApp/DemoScreenshotRenderer.swift` (492) is a marketing-screenshot tool — do not port.
- View models bind to `CallOrchestrator` (an `ObservableObject` from plan 019).
- Window: the "Window recipe" in "Spike 003 decisions" (translucent, rounded, `WS_EX_TOOLWINDOW | WS_EX_NOACTIVATE | WS_EX_TOPMOST`, `WS_EX_APPWINDOW` cleared, `SetWindowPos(HWND_TOPMOST, …|SWP_FRAMECHANGED)`). Put the style + Stealth code in one shared helper, `windows/src/Cue.Platform.Windows/Windowing/StealthWindow.cs` (static `ApplyToolWindowStyles(IntPtr hwnd)` and `ApplyStealth(IntPtr hwnd, bool enabled) → StealthResult(RequestedMode, AppliedMode, Readback, Win32Error)`), with P/Invokes in `Windowing/NativeMethods.cs`; HUD and banners both use it.
- "Ask" text box (not covered by the spike): `WS_EX_NOACTIVATE` windows cannot take keyboard focus. On `PreviewMouseDown` in the Ask box: remember `GetForegroundWindow()`, clear `WS_EX_NOACTIVATE` (+ `SetWindowPos` with `SWP_FRAMECHANGED|SWP_NOMOVE|SWP_NOSIZE`), `Activate()`, focus the box. On submit, Escape, or `LostKeyboardFocus`: restore `WS_EX_NOACTIVATE`, and on submit/Escape call `SetForegroundWindow(previous)` so the call app gets focus back. Keep `WS_EX_TOOLWINDOW` throughout. Re-check the affinity readback after each style flip.
- Stealth: the "Stealth recipe" and "Fallback chain" in "Spike 003 decisions". Applied when `AppSettings.StealthModeEnabled`, in `SourceInitialized` (before first paint), on settings change, and after any HWND recreation; readback always checked. Warnings: readback `0x01` → "Stealth limited: HUD may appear as a black box in screen shares"; anything else not matching → "Stealth unavailable: HUD is visible in screen shares".
- Multi-monitor/DPI: per-monitor-v2 manifest (plan 001/021); persist position per monitor configuration; on `WM_DISPLAYCHANGE`/`WM_DPICHANGED` clamp to the work area (port `ensurePanelOnScreen`).
- Charts: `LiveChartsCore.SkiaSharpView.WPF` (MIT) for bar/hbar/line.
- Link opening policy (`LinkLauncher` in `Cue.Platform.Windows/Shell/`): only URLs that pass the ported `CardLink.ValidatedURL` (plan 007) AND whose scheme is `https`, `http`, or `mailto` are opened with `Process.Start(new ProcessStartInfo(url) { UseShellExecute = true })`. `file:` links to existing local paths → `explorer.exe /select,"<path>"` (reveal, never execute). Everything else → copy to clipboard with a toast. Never call ShellExecute on `.exe .bat .cmd .ps1 .lnk .url .hta .js .vbs .msi .scr`.
- Banners: call-detected banner (Start / Dismiss; dismissing calls `CallDetector.DismissCurrentDetection`) and auto-end countdown banner (Keep listening / End now) — small topmost no-activate windows near the tray area. They use the same window recipe and `StealthWindow` helper as the HUD (`WS_EX_TOOLWINDOW` is mandatory so they stay out of Alt+Tab), and respect Stealth. A banner Stealth failure is logged and surfaced through the HUD header warning; banners carry no warning UI of their own. Banner buttons must not take focus from the call app (they are clicks, not keyboard input, so `WS_EX_NOACTIVATE` stays set).
- Bluetooth Hands-Free hint: when `IAudioOutputRouteMonitor.Current.IsBluetoothHandsFree` (plan 015), show a dismissible header hint "Headset in call mode: audio quality reduced".

## Commands you will need

| Purpose | Command (run from repo root) | Expected on success |
|---|---|---|
| SDK present | `dotnet --list-sdks` | a line starting `10.` |
| Build | `dotnet build windows/Cue.sln -c Debug` | `Build succeeded.` with `0 Warning(s)` and `0 Error(s)` |
| Tests | `dotnet test windows/Cue.sln --filter "Category!=Device"` | `Passed!` with `Failed: 0` |
| One test class | `dotnet test windows/tests/Cue.Core.Tests --filter "FullyQualifiedName~<ClassName>"` | `Failed: 0` |
| Format check | `dotnet format windows/Cue.sln --verify-no-changes` | exit code 0 |
| Stealth Device tests (local, interactive desktop, hands off mouse/keyboard) | `dotnet test windows/tests/Cue.Platform.Tests --filter "Category=Device&FullyQualifiedName~StealthWindow"` | `Failed: 0` |
| Operator repro harness (from the spike) | `dotnet build windows/spikes/StealthSpike` then `windows/spikes/StealthSpike/bin/Debug/net10.0-windows10.0.19041.0/StealthSpike.exe --hold out 600 exclude` | HUD pair shows `readback: 0x11` |
| Upstream untouched | `git diff --stat main -- macos .github/workflows/ci.yml .github/workflows/release.yml LICENSE` | empty output |


## Scope

**In scope**: `windows/src/Cue.App/Hud/**`, `windows/src/Cue.App/Banners/**`, `windows/src/Cue.App/Theme/**`, `windows/src/Cue.Platform.Windows/{Windowing,Shell}/**`, tests, `windows/Directory.Packages.props`, `windows/UPSTREAM_SYNC.md`.
**Out of scope**: orchestrator logic changes, Settings (plan 021), upstream files.

## Git workflow

- Branch from `windows-port-plan` (it holds `plans/` and `windows/`; `main` does not until PR #1 merges, after which branch from `main`): `git fetch origin && git switch -c win/022-hud-stealth-cards-banners origin/windows-port-plan`.
- Conventional commits, matching repo history (e.g. `fix(calendar): add Hardened Runtime calendars entitlement…`). Use scope `win-<area>`, e.g. `feat(win-core): port CallEndStateMachine`.
- Commit per step or logical unit. Do NOT push or open a PR unless the operator told you to; if told to push, push only to `origin` (the fork).


## Steps

### Step 1: `HudWindow` shell with styles, Stealth, focus behavior, position persistence
1. Add `Windowing/NativeMethods.cs` and `Windowing/StealthWindow.cs` in `Cue.Platform.Windows` (copy the needed P/Invokes and constants from `windows/spikes/StealthSpike/Native.cs`; logic from `HudWindow.OnSourceInitialized` / `SetAffinity`). Implement the fallback chain from "Spike 003 decisions".
2. `HudWindow` in `Cue.App/Hud/` per the window recipe; call `StealthWindow.ApplyToolWindowStyles` then `ApplyStealth` in `SourceInitialized`; subscribe to `AppSettings.StealthModeEnabled` changes; bind the header Stealth indicator / warning to the last `StealthResult.Readback`.
3. Ask-box focus handling as described in "Current state".
4. Position persistence and `ensurePanelOnScreen` port (unchanged by the spike).
5. Device tests in `windows/tests/Cue.Platform.Tests/StealthWindowTests.cs`, `[Trait("Category","Device")]`, adapted from `SelfTest.cs` + `Capture.cs`: a non-stealth solid-green backdrop window behind a stealth tool window carrying an opaque magenta marker. Cases: (a) readback is `0x11` after `ApplyStealth(true)` and `0x00` after `ApplyStealth(false)`; (b) exstyle has `TOOLWINDOW|NOACTIVATE|TOPMOST` and not `APPWINDOW`; (c) GDI screen `BitBlt` and WGC monitor capture sample green (Hidden) at the marker with Stealth ON and magenta (Visible) with Stealth OFF; (d) readback stays `0x11` after `Hide()`/`Show()` and after a `WS_EX_NOACTIVATE` clear/restore cycle.
**Verify**:
- Stealth Device tests (command table) → `Failed: 0`.
- Manual, Stealth ON: Win+Shift+S region snip over the HUD shows what is behind it, no HUD, no black box; Stealth OFF: HUD visible.
- Manual focus: type continuously in Notepad, click HUD body and header buttons; text keeps arriving in Notepad and `GetForegroundWindow()` (log it; do not trust `IsActive`) never returns the HUD.
- Manual: HUD absent from Alt+Tab and the taskbar.
- Manual Ask box: click it, type, press Enter; HUD receives text, then Notepad is foreground again; Stealth readback still `0x11`.
### Step 2: Theme resource dictionary from `HUDTheme.swift` (same colors/spacing values)
### Step 3: Views in order Header → Idle → Dossier → Tip cards → Likely Next → Transcript drawer → Post-call
**Verify**: run `Cue.Harness`-style demo: add a debug menu item (Debug builds only) calling `CallOrchestrator.InjectDemoRichCards()`; every card type renders.
### Step 4: Visual cards + charts; link chips with `LinkLauncher`
**Verify**: unit tests for `LinkLauncher.Decide(url)` → `Open | Reveal | CopyOnly` covering `https://…`, `mailto:`, `file:///C:/x.pdf`, `file://server/share/x`, `ms-msdt:…`, `search-ms:…`, `javascript:…`, a `.lnk` path.
### Step 5: Banners (detected call, auto-end countdown) wired to `CallDetector` / `CallOrchestrator.PendingAutoEnd`
Banner windows use the Step 1 window recipe and `StealthWindow` helper.
**Verify**: manual with a real call: banner appears; countdown "Keep listening" cancels auto-end. Clicking banner buttons does not take foreground from the call app; banners are absent from Alt+Tab; with Stealth ON a Win+Shift+S snip over the banner shows no banner.

## Test plan

`LinkLauncher` unit tests (≥ 10 cases); view-model unit tests for tip ordering (pinned first) if logic lives in the VM; `StealthWindowTests` Device tests (Step 1, run locally, excluded from CI); unit tests for the fallback-chain decision (pure function of `(setOk, win32Error, readback)` → mode + warning text, no Win32 needed); manual UI checklist with screenshots attached to the PR (with Stealth OFF).

### Manual checks (operator rows carried from spike 003 — UNVERIFIED)

The spike could not run these; the underlying capture APIs self-tested Hidden, but per-app behavior is not proven. Run
each against the **production HUD** (Stealth ON, then Stealth OFF as a control), or against the spike harness
(`--hold out 600 exclude|none`). Record `Hidden` / `Visible` / `Black box` in the PR description, marked UNVERIFIED
until done. Repro steps: FINDINGS "OPERATOR repro steps".

| Check | Repro | Status |
|---|---|---|
| Zoom whole-screen share (also each "Screen capture mode" under Settings > Share Screen > Advanced, if present) | R1 | UNVERIFIED |
| Teams (new) screen share | R1 | UNVERIFIED |
| Google Meet in Chrome, present entire screen | R1 | UNVERIFIED |
| Google Meet in Edge | R1 | UNVERIFIED |
| Slack huddle screen share | R1 | UNVERIFIED |
| Discord Go Live (screen) | R1 | UNVERIFIED |
| OBS Display Capture, WGC method | R2 | UNVERIFIED |
| OBS Display Capture, DXGI method | R2 | UNVERIFIED |
| RDP: HUD run inside the remote session, viewed via mstsc (`exclude`, `monitor`, `none`) | R3 | UNVERIFIED |
| RDP: HUD on console, is it drawn in the RDP client | R3 | UNVERIFIED |
| PowerPoint slideshow: HUD stays above; clicking HUD keeps slideshow keyboard focus | R4 | UNVERIFIED |

## Done criteria

- [ ] `dotnet build windows/Cue.sln -c Debug` → `0 Warning(s)`, `0 Error(s)`
- [ ] `dotnet test windows/Cue.sln --filter "Category!=Device"` → `Failed: 0`
- [ ] `dotnet format windows/Cue.sln --verify-no-changes` exits 0
- [ ] Upstream untouched: `git diff --stat main -- macos .github/workflows/ci.yml .github/workflows/release.yml LICENSE` prints nothing
- [ ] `plans/README.md` status row for this plan updated
- [ ] `LinkLauncherTests` pass
- [ ] `StealthWindowTests` (Device) pass locally: readback `0x11`/`0x00`, exstyle correct, Hidden in GDI + WGC with Stealth ON, Visible with OFF, readback survives Hide/Show and the NOACTIVATE flip
- [ ] Manual Step 1 checks pass: Snipping Tool hidden, focus never leaves Notepad, not in Alt+Tab, Ask box round-trip returns focus
- [ ] Header shows the correct warning when Stealth fails (force it by passing an invalid mode in a Debug-only path, or via the fallback-chain unit tests)
- [ ] Operator confirms HUD hidden in Zoom, Teams, Meet (Chrome) shares with Stealth ON and visible with Stealth OFF (R1)
- [ ] Remaining "Manual checks" rows (Meet in Edge, Slack, Discord, OBS, RDP, PowerPoint) recorded in the PR, each as a result or UNVERIFIED; these do not block Done

## STOP conditions

- The drift check shows an in-scope upstream Swift file changed and the facts in "Current state" no longer match.
- A verification step fails twice after a reasonable fix attempt.
- The work appears to require editing anything outside `windows/` and `plans/README.md` (upstream Swift sources are read-only).
- On a supported build (≥ 19041), the production HUD's affinity readback is not `0x11` after `ApplyStealth(true)`, or a `StealthWindowTests` capture case shows the translucent HUD `Visible` or `Black box` with Stealth ON. This contradicts spike 003; do not switch to an opaque window or custom region on your own — stop and report the build number, readback, Win32 error and test output.
- Any operator check shows the HUD `Visible` in a conferencing app or OBS with Stealth ON and readback `0x11`. Stop and report; product messaging and the Stealth copy depend on it.
- The Ask-box NOACTIVATE flip cannot be made to work without the HUD appearing in Alt+Tab or losing affinity. Stop and report; do not drop `WS_EX_TOOLWINDOW` or Stealth to make typing work.

## Maintenance notes

- Any new card type upstream needs a `CardVisual` case (plan 007) plus a view here.
- `LinkLauncher` is security-sensitive: changes need review against the blocked-extension and scheme lists.
- `StealthWindow` is the single place that sets window styles and display affinity. Any new always-on-top surface (toasts, docs tray) must go through it. Never remove `WS_EX_TOOLWINDOW` or the readback check.
- `windows/spikes/StealthSpike/` remains the repro harness for the operator rows until they are all filled in; once the code is copied into `StealthWindow` and the Device tests, the spike is not a build dependency.

## Carry-over from plan 021 (binding)

- Replace `Shell/SessionStatusWindow` with the HUD and rewire `App.ShowHud()`. The placeholder has no capture
  protection; `ShowHud()` skips it during a session when stealth mode is on. Remove that skip with the HUD.
- Replace the notifications in `CallController` (call detected, auto-end pending, notes saved, errors) with banners.
  `INotifier` is the seam; the Claude sign-in hint (`ClaudeAuthState.Hint`) also goes through it. Notifications are
  visible in screen shares.
- Apply `StealthModeEnabled` to the HUD and banners, then update the caveat under the Settings checkbox.
- Not exposed by the shell yet: coach cards, transcript, research results, post-call sync, memory undo, resume.
- Meeting name (carry-over from 019, not done in 021): sessions are labelled with the app name, as upstream does.
  `CallOrchestrator` logs the start label and uses it for the trace, so a window title must not be passed as
  `callLabel`. Show `WindowTitleReader.ReadTitles(pid)` in the UI only, or add a Core path that sets
  `ActiveCallName` without logging it.
- Global hotkeys call `CallController`; "Show / Focus HUD" and "Clear HUD" must drive the real HUD.
