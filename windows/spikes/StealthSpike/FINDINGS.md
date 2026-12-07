# Spike 003 findings: hiding the HUD from screen capture

Plan: `plans/003-spike-stealth-hud.md`. Machine: Windows 11 Pro 24H2, build 10.0.26100.9711, two 2560x1440 monitors (100% scale), .NET SDK 10.0.404.

**Result: GO.** `SetWindowDisplayAffinity(hwnd, WDA_EXCLUDEFROMCAPTURE)` works on both the opaque WPF window and the `AllowsTransparency=True` (layered, rounded, translucent) WPF window:
- Readback is `0x11` and there is no `ERROR_INVALID_PARAMETER`.
- Every capture API we can drive on this machine removes the window completely. No black box, no outline, no shadow.

## How it was measured

- `StealthSpike.exe` (no args): the interactive HUD pair. Each window has a Stealth ON/OFF toggle and a label that shows the `GetWindowDisplayAffinity` readback, plus the Win32 error if the call fails.
- `StealthSpike.exe --selftest <outdir> [all|capture,persist,focus,edge,ppt] [rounds]`: the automated checks.
  - A solid green (0,200,0) BACKDROP window sits behind both HUDs. Each HUD carries an opaque magenta 40x40 marker.
  - The classifier reads the marker's pixel from each capture: magenta = **Visible**, backdrop green = **Hidden**, black = **Black box**.
- `StealthSpike.exe --hold <outdir> <sec> [exclude|monitor|none] [altprtsc,prtsc]`: keeps the HUDs up with stealth set and classifies every new clipboard image (PrintScreen, Snipping Tool).
- Raw logs are in `evidence/`; other apps' window titles are redacted.

## Capture matrix (Stealth ON = `WDA_EXCLUDEFROMCAPTURE`)

Stealth OFF (`WDA_NONE`) was checked for every self-run API path, before and after the ON pass: **Visible** for both windows in every case.

| Capture path | OPAQUE | TRANSPARENT |
|---|---|---|
| Zoom screen share (whole screen) | OPERATOR (repro R1) | OPERATOR (repro R1) |
| Teams (new) screen share | OPERATOR (repro R1) | OPERATOR (repro R1) |
| Google Meet in Chrome, present entire screen | OPERATOR (repro R1) | OPERATOR (repro R1) |
| Google Meet in Edge | OPERATOR (repro R1) | OPERATOR (repro R1) |
| Slack huddle screen share | OPERATOR (repro R1) | OPERATOR (repro R1) |
| Discord Go Live | OPERATOR (repro R1) | OPERATOR (repro R1) |
| OBS Display Capture (Windows Graphics Capture method) | OPERATOR (repro R2); same API self-tested: Hidden | OPERATOR (repro R2); same API self-tested: Hidden |
| OBS Display Capture (DXGI method) | OPERATOR (repro R2); same API self-tested: Hidden | OPERATOR (repro R2); same API self-tested: Hidden |
| Snipping Tool / Win+Shift+S | Hidden | Hidden |
| PrintScreen to clipboard | Hidden | Hidden |
| Remote Desktop (mstsc) session viewed from another PC | OPERATOR (repro R3) | OPERATOR (repro R3) |

Added rows, measured directly by `--selftest`. These are the APIs the conferencing apps and OBS sit on.

| Capture API | OPAQUE | TRANSPARENT |
|---|---|---|
| GDI `BitBlt` from the screen DC (`SRCCOPY \| CAPTUREBLT`) | Hidden | Hidden |
| DXGI Desktop Duplication (`IDXGIOutput1::DuplicateOutput`) | Hidden | Hidden |
| Windows.Graphics.Capture, monitor item (`CreateForMonitor`) | Hidden | Hidden |
| Alt+PrintScreen (active-window copy, BACKDROP active) | Hidden | Hidden |
| `PrintWindow(hud, PW_RENDERFULLCONTENT)` (capturing the HUD window itself) | Black box | Black box |

Notes:
- **PrintScreen**: a synthesized `VK_SNAPSHOT` put a 5120x1440 full-desktop bitmap on the clipboard with both HUDs Hidden (`evidence/hold-clipboard-snipping.txt`, clip#2). On this machine, "Use the Print screen key to open screen capture" is at its 24H2 default. A physical key press may open the Snipping Tool overlay instead; that path is the row above, also Hidden.
- **Snipping Tool**: the overlay (Snipping Tool 11.2609.15.0) produced two region snips over the HUD area (clip#3, clip#4). Both show the uniform green backdrop with no trace of either HUD.
- **`WDA_MONITOR` (0x01)** on this build behaves the same as `0x11` for screen-level capture: Hidden, not a black box, in GDI, DXGI and WGC. It shows as a black box only in `PrintWindow` of the HUD itself. Older builds are documented to draw a black rectangle; this was not reproducible here.
- **Persistence**: affinity survives `Hide()`/`Show()` (readback stays `0x11`). `Show()` with `ShowActivated=false` did not activate the window.

## Focus and topmost behavior

| Check | Result |
|---|---|
| Clicking the HUD moves focus away from the call app | **No.** A separate-process target window was foreground and receiving `SendInput` typing. 16 HUD clicks (toggle button and body, both windows, 4 rounds) never changed the foreground window, and the toggle still worked. Typed text arrived in the target after every valid click. The two runs with failures were caused by concurrent operator input: the instrumented run logs the cursor and a foreground trace that never shows the HUD (`evidence/selftest-focus4-instrumented.txt`). |
| HUD appears in Alt+Tab | **No**, for both windows (UI Automation read of the `Task Switching` list). Positive controls were listed: the typing-target window, and the BACKDROP window. The BACKDROP is WPF with `ShowInTaskbar=false` but no `WS_EX_TOOLWINDOW`, so `ShowInTaskbar=false` alone does **not** keep a WPF window out of Alt+Tab. |
| Stays above a borderless-fullscreen browser | **Yes.** Edge `--start-fullscreen` covered the whole primary monitor and was confirmed foreground. `WindowFromPoint` at both HUD centers returned the HUD. |
| Stays above a PowerPoint slideshow | **Yes (z-order).** The slideshow (`screenClass`, full screen on monitor 2, presenter view off) was below both HUDs per `WindowFromPoint`. Making the slideshow foreground did not stick during the run because of concurrent operator input. OPERATOR should confirm with repro R4. |
| WPF `Window.IsActive` | Reported `True` after clicks even though the foreground never changed. Do not use `IsActive` as a focus signal for the HUD; use `GetForegroundWindow`. |

## OPERATOR repro steps

Prerequisites for every row:
- Build: `dotnet build windows/spikes/StealthSpike`.
- Run `windows/spikes/StealthSpike/bin/Debug/net10.0-windows10.0.19041.0/StealthSpike.exe --hold out 600 exclude`. This shows the green BACKDROP, OPAQUE and TRANSPARENT at the top-left of the primary monitor, both with Stealth ON (labels read `readback: 0x11`).
- For the Stealth OFF control, run the same command with `none` in place of `exclude`.
- Record per window: `Hidden` (the viewer sees green where the HUD is), `Visible` (magenta square and dark panel), or `Black box`.

- **R1 (Zoom, Teams, Meet in Chrome, Meet in Edge, Slack huddle, Discord Go Live)**
  1. Join a call from this PC with a second device (phone or another PC) as viewer.
  2. Share the **entire screen** (Discord: Go Live with the screen, not a window). Use the primary monitor if asked.
  3. Look at the second device's view of the top-left region. Record both windows with Stealth ON.
  4. Stop sharing, restart with `none`, share again and confirm both are `Visible`.
  - For Meet, test in Chrome and in Edge separately.
  - For Zoom, also try Settings > Share Screen > Advanced > "Screen capture mode" set to each available mode, if present.
- **R2 (OBS)**
  1. Install OBS Studio and add a **Display Capture** source for the primary monitor.
  2. Set Capture Method to "Windows 10 (1903 and up)" (WGC), look at the preview and record.
  3. Switch Capture Method to "DXGI Desktop Duplication" and record.
  4. Repeat with `none` and confirm both are `Visible`.
- **R3 (RDP)**
  1. Enable Remote Desktop on this PC.
  2. From another PC, connect with `mstsc` and run the `--hold` command **inside the remote session**.
  3. Record what the remote viewer sees with `exclude`, then with `monitor` (WDA_MONITOR), then with `none`.
  4. Also run it on the console, connect via RDP, and record whether the HUD is drawn in the RDP client.
- **R4 (PowerPoint)**
  1. Run `StealthSpike.exe` with no args.
  2. Start a PowerPoint slideshow (F5) on the monitor showing the HUDs, and click the slide so PowerPoint is foreground.
  3. Confirm both HUDs stay visible above the slide.
  4. Click a HUD's toggle and confirm the slideshow still advances with the arrow keys (focus did not move).

## Verdict

**Go/no-go: GO.** The production HUD (plan 022) can use the translucent rounded style; no opaque fallback window or custom region is needed.

Recommended window style:
- WPF `Window` set up as follows:
  - `WindowStyle=None`, `AllowsTransparency=True`, `Background=Transparent`, with a rounded `Border` for the translucent panel.
  - `Topmost=True`, `ShowInTaskbar=False`, `ShowActivated=False`.
- In `SourceInitialized`:
  - OR `WS_EX_TOOLWINDOW | WS_EX_NOACTIVATE | WS_EX_TOPMOST` into `GWL_EXSTYLE`, and clear `WS_EX_APPWINDOW`.
  - Call `SetWindowPos(HWND_TOPMOST, SWP_NOMOVE|SWP_NOSIZE|SWP_NOACTIVATE|SWP_FRAMECHANGED)`.
  - `WS_EX_TOOLWINDOW` is required; `ShowInTaskbar=False` alone leaves the window in Alt+Tab.
- Stealth:
  - Call `SetWindowDisplayAffinity(hwnd, WDA_EXCLUDEFROMCAPTURE)` once the HWND exists. Re-apply whenever the HWND is recreated.
  - Always confirm with `GetWindowDisplayAffinity`, and show a visible "not hidden from screen share" warning if the readback is not `0x11`.

`WDA_MONITOR` fallback:
- Keep it as a two-line fallback: if setting `0x11` fails (`ERROR_INVALID_PARAMETER` on builds before 19041 / 2004), set `0x01` and warn the user that the HUD may show as a black box.
- The port's TFM already requires 19041+, so the fallback should be dead code on supported systems. It was not needed on 26100, where `0x01` also hid the window.

Residual risks, still open (OPERATOR rows):
- Per-app behavior (R1, R2, R3). Every app that uses GDI, DXGI duplication or WGC should inherit the Hidden result, but this is not verified.
- RDP has its own composition path; the outcome is unknown.
- UI Automation still exposes the HUD's text to accessibility clients. That is not a pixel capture, but note it for the privacy copy.
