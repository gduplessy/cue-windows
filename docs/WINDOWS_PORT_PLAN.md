# Cue for Windows — Codebase Review & 1:1 Port Plan

Status: draft plan. Fork: `gduplessy/cue-windows` (upstream: `maccman/cue`, MIT).
Reviewed upstream commit: `3c93cab` (Merge PR #3, calendar access fix).

---

## 1. Codebase review

### 1.1 Shape

| Area | Files | ~LOC | Portability |
| --- | --- | --- | --- |
| `CueApp` (AppKit + SwiftUI UI) | 16 | 6.0k | Rewrite (UI) |
| `CueCore/Agents` (orchestrator, prompts, CLI backends, context store, extractor) | 18 | 10.4k | ~90% pure logic, port 1:1 |
| `CueCore/Audio` (capture, AEC, detection, call-end) | 13 | 6.6k | ~55% pure logic; OS layer rewrite |
| `CueCore/Memory` | 2 | 3.6k | Pure logic (path rules need Windows hardening) |
| `CueCore/Transcription` | 3 | 0.6k | Engine rewrite; cleaner is pure |
| `CueCore/Calendar` | 1 | 0.9k | Model + scoring pure; EventKit layer rewrite |
| `CueCore/Models`, `Persistence`, `Logging`, `Updates` | 6 | 3.7k | Mostly pure; paths/signing rewrite |
| Tests (Swift Testing) | 11 | — | 177 `@Test`s — port as the behavioral spec |

Toolchain: Swift 6.2, SwiftPM, macOS 26+ / Apple Silicon only. No third-party dependencies.

### 1.2 How it works (end to end)

1. **Shell** — `CueApp.swift`: accessory app (no Dock icon), `NSStatusItem` menu, floating HUD (`HUDPanel.swift`), call-detected and auto-end countdown banners, separate Settings window.
2. **Call detection** — `CallDetector` polls every 2 s (off-main) via `AudioProcessInspector`: Core Audio per-process input/output activity + CoreMediaIO "camera running". App families: *dedicated* (Zoom, Teams, FaceTime, Webex, Around — mic input alone counts) vs *duplex* (Slack, Discord, Signal, WhatsApp, Telegram, browsers — need input AND (output OR camera)). Denylist of dictation/recording tools, 2-poll debounce, 15-min dismissal cooldown, sleep/wake + app-termination notifications. Emits a one-click banner.
3. **Audio** — `DualAudioCaptureManager`:
   - Mic via `AVAudioEngine` with route-change auto-restart (`MicrophoneCapture`).
   - Remote via Core Audio Process Tap (`ProcessAudioTap`): global mono mixdown excluding Cue's own bundle, unmuted, wrapped in a private aggregate device, RT-safe `LockFreeAudioRingBuffer`, silent-tap (permission) warning, sample-rate listener.
   - `AcousticEchoCanceller`: hand-written PBFDAF NLMS (shadow+main filters), delay estimator, double-talk detector, Wiener post-filter on `Accelerate`. Auto-engaged only on loudspeakers via `AudioOutputRouteMonitor` (headphone classification).
4. **Transcription** — `AppleSpeechEngine`: one `SpeechAnalyzer`/`SpeechTranscriber` per channel (You / Remote), volatile + final results, vocabulary biasing via `AnalysisContext`, live vocabulary re-sync. `TranscriptCleaner` drops punctuation noise, cross-channel echo, and streaming tail duplicates.
5. **Agent pipeline** — `CallOrchestrator` (+ Pipeline/Research/Briefing/PostCall/Memory extensions):
   - Tier 0 (optional, default off since settings v3): Apple Foundation Models intent extractor; `HeuristicSpeechTrigger` pre-filter always runs.
   - Tier 1: warm persistent `claude -p --input-format stream-json` session (`ClaudePersistentSession`), adaptive debounce, default-silent coach.
   - Tier 2: research workers — claim warm session if idle, else overflow one-shot processes; semantic query dedupe in `CallContextStore`.
   - Pre-call brief, preemption strategist ("Likely Next"), post-call summary, "Sync Recap" (only write-capable action, user-initiated), memory consolidation.
   - Backends: Claude CLI, Codex CLI (`codex exec --json --sandbox read-only`), Hybrid. Read-only enforced through CLI flags (`--permission-mode`, `--allowedTools/--disallowedTools`, `--tools`).
   - `ManagedProcessRegistry` terminates all children on quit.
6. **Call-end detection** — `CallEndStateMachine` (pure value type) fuses OS presence, camera, adaptive RMS gate, speech activity, bilateral `FarewellDetector`, calendar priors, route-change immunity, sleep/wake → reversible soft-pause countdown; grace buffer flushes on "Keep listening", end time clamps and post-hangup segments are pruned.
7. **Output** — Visual cards (metrics, table, bar/hbar/line chart, quote, person, checklist), link chips with scheme allowlist and typed deep links, Markdown export (`CallExporter`), 15-min Resume window.
8. **Memory** — `MarkdownMemoryStore`: plain-Markdown vault (`MEMORY.md`, `vocabulary.md`, `people|orgs|topics/<slug>.md`), YAML frontmatter, speaker-trust guard, undo snapshots, deterministic compaction, traversal/symlink guards.
9. **Calendar** — `CalendarEventProvider` (EventKit): best current meeting, attendees → vocabulary, conference-link detection, calendar end-time priors.
10. **Ops** — `CueLogger` (rotating log, per-session JSONL traces, opt-in 0600 LLM traces), `SettingsStore` (`UserDefaults` JSON + migrations), `ReleaseUpdater` (GitHub Releases, SHA-256, `codesign` + TeamID pinning, atomic swap with rollback).

### 1.3 Quality notes

Strengths worth preserving in the port:
- Hard logic is isolated in pure, deterministic, tested types (`CallEndStateMachine`, `FarewellDetector`, `TranscriptCleaner`, `HeuristicSpeechTrigger`, launch-spec builder, memory parsing). These port mechanically.
- Generation counters guard every async race (session start/stop, channel start, vocabulary sync).
- Bounded memory everywhere (segments, findings, tips, cards) for multi-hour calls.
- Security posture: live audio treated as untrusted input; read-only tool gating; URL scheme allowlist; slug/traversal guards.

Issues that matter for Windows (fix in the port, consider upstreaming):
- **Prompts on argv.** System prompts and one-shot prompts are passed as CLI arguments (`--system-prompt`, `--append-system-prompt`, `-- <prompt>`). Windows caps `CreateProcess` at 32,767 chars and `cmd.exe` (npm `.cmd` shims) at 8,191. Must move to files/stdin.
- **Process cleanup is single-level.** `Process.terminate()` signals the direct child only; grandchildren (MCP servers) rely on the CLI cleaning up. Windows Job Objects fix this properly.
- **Polling detection** (2 s) where Windows offers push events.
- **Monolith files**: `MarkdownMemoryStore` (3k LOC), `ContextStore` (1.8k), `AcousticEchoCanceller` (1.5k). Port as-is for traceability; split later.
- Hard-coded macOS paths (`~/Library/Logs/Cue`, `/opt/homebrew/bin`, `/Users/` regex in link detection).

---

## 2. Stack decision

**Recommendation: C# / .NET 10 (LTS) + WPF (Fluent theme), Win32 interop via CsWin32.**

| Option | Verdict | Reason |
| --- | --- | --- |
| **.NET 10 + WPF** | **Chosen** | Mature; borderless/transparent/topmost/no-activate windows are trivial; first-class Win32 interop; best tooling; Fluent theme built in since .NET 9. Optimizes reliability and speed. |
| .NET 10 + WinUI 3 | Alternative | Nicer native look, but transparent always-on-top tool windows still need Win32 interop, and WinUI 3 stability/packaging quirks add risk for little gain here. |
| Swift on Windows (+ swift-winrt) | Rejected | Would share `CueCore` with upstream, but no SwiftUI/AppKit/Charts/Accelerate/CryptoKit; UI bindings ecosystem is thin. High risk, slow. |
| Electron/Tauri | Rejected | Loses native audio/window control; heavier; stealth and loopback still need native modules. |

Cost of the choice: no code sharing with upstream. Mitigated by the sync process in §7.

### Solution layout (`windows/` in the fork)

```
windows/
  Cue.sln
  src/Cue.Core/              net10.0 — pure logic ported 1:1 (no Windows deps)
  src/Cue.Platform.Windows/  net10.0-windows — WASAPI, sessions, endpoints, jobs, power, stealth, Authenticode
  src/Cue.Speech/            ITranscriptionEngine adapters (sherpa-onnx; optional Whisper)
  src/Cue.App/               WPF — tray, HUD, banners, settings, cards
  tests/Cue.Core.Tests/      xUnit — 1:1 port of the 177 Swift tests
  tests/Cue.Platform.Tests/  integration tests gated on real devices
```

Key packages: CommunityToolkit.Mvvm, H.NotifyIcon.Wpf, Microsoft.Windows.CsWin32, NAudio (mic + formats; process loopback via own interop), LiveCharts2 or ScottPlot.WPF, sherpa-onnx, Velopack, Google.Apis.Auth + Google.Apis.Calendar.v3 (Phase 5), MSAL (later).

---

## 3. Component mapping (macOS → Windows)

| Upstream | Windows equivalent | Parity |
| --- | --- | --- |
| `NSApplication` `.accessory` + `NSStatusItem` | Tray icon (H.NotifyIcon), no taskbar button | Full |
| Menu key equivalents (⌘⇧H, ⌘⇧L, ⌘K) | `RegisterHotKey` **global** hotkeys (Ctrl+Shift+H/L/K, configurable) | Better |
| `NSPanel` `.nonactivatingPanel`, `.floating` | `WS_EX_NOACTIVATE \| WS_EX_TOOLWINDOW \| WS_EX_TOPMOST`; drop `NOACTIVATE` while the ask box has focus | Full |
| `sharingType = .none` (Stealth) | `SetWindowDisplayAffinity(hwnd, WDA_EXCLUDEFROMCAPTURE)` (Win10 2004+) | Full (verify per app, §4) |
| `.canJoinAllSpaces` | Pin to all virtual desktops — only via undocumented `IVirtualDesktopPinnedApps` | Degraded |
| `.fullScreenAuxiliary` | Topmost works over borderless fullscreen; not over exclusive-fullscreen D3D | Mostly |
| `AVAudioEngine` mic + route recovery | WASAPI shared-mode capture (NAudio) + `IMMNotificationClient` re-open on default-device change | Full |
| Core Audio Process Tap (exclude Cue, mixdown) | WASAPI **process loopback**: `ActivateAudioInterfaceAsync` + `AUDIOCLIENT_ACTIVATION_TYPE_PROCESS_LOOPBACK`, `PROCESS_LOOPBACK_MODE_EXCLUDE_TARGET_PROCESS_TREE`, own PID (Win10 2004+) | Full |
| "System Audio Recording" permission | None required on Windows | Different (see privacy §6) |
| Mic permission | Settings → Privacy → Microphone → "Let desktop apps access"; read `CapabilityAccessManager\ConsentStore\microphone` to show readiness | Full |
| `AudioOutputRouteMonitor` (headphone heuristics) | `PKEY_AudioEndpoint_FormFactor` (Headphones/Headset/Speakers) + `OnDefaultDeviceChanged` | Better (explicit) |
| `AcousticEchoCanceller` (Accelerate vDSP) | Port to C# with `System.Numerics` + a radix-2 FFT (or FftSharp). Option: OS AEC via `IAcousticEchoCancellationControl` (Win11 22H2+) | Full |
| `LockFreeAudioRingBuffer` | Same SPSC design with `Volatile`/`Interlocked` | Full |
| `AudioProcessInspector` (Core Audio process objects) | `IAudioSessionManager2` session enumeration on render + capture endpoints (per-PID, state Active/Inactive) with `IAudioSessionNotification` / `OnStateChanged` push events | Better |
| CoreMediaIO "camera running" | `CapabilityAccessManager\ConsentStore\webcam\NonPackaged\*` `LastUsedTimeStop == 0` (also tells *which* app) | Better |
| Bundle ID families | Exe names + packaged family names (`ms-teams.exe`, `Zoom.exe`, `CptHost.exe`, `chrome.exe`, `msedge.exe`, `firefox.exe`, `Slack.exe`, `Discord.exe`, `Signal.exe`, `WhatsApp.exe`, `Telegram.exe`, `CiscoCollabHost.exe`/`webexmta.exe`); drop FaceTime/Safari/Arc-mac; add Arc/Zen Windows exes, Phone Link | Full |
| `NSWorkspace` sleep/wake | `RegisterSuspendResumeNotification` / `PowerModeChanged` | Full |
| `didTerminateApplicationNotification` | `OpenProcess(SYNCHRONIZE)` + wait on handle for tracked PIDs (event-driven) | Full |
| `SpeechAnalyzer` | sherpa-onnx (see §5) behind the existing `TranscriptionEngine` interface | Degraded→Comparable (model download) |
| Vocabulary `AnalysisContext` | sherpa-onnx hotwords (transducer models) / Whisper initial prompt | Partial semantics |
| Apple Foundation Models (Tier 0) | Optional: Phi Silica (Windows AI APIs, Copilot+ NPU, needs package identity) or ONNX Runtime GenAI + Phi-4-mini | Degraded; upstream default is off |
| EventKit | `ICalendarProvider`: **Sign in with Google** (§3.1, v1), Microsoft Graph (MSAL, later), ICS URL | Different (§4) |
| `Process` + `ManagedProcessRegistry` (SIGTERM) | `Process` assigned to a Job Object with `JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE` | Better (kills whole tree, even on crash) |
| `CLIEnvironment` PATH enrichment | Resolve `%USERPROFILE%\.local\bin\claude.exe`, `%APPDATA%\npm\*.cmd` → underlying `node <cli.js>` or vendor exe, `where.exe`, winget/scoop shims | Full |
| `UserDefaults` | `%APPDATA%\Cue\settings.json` (same `AppSettings` schema + migrations) | Full |
| `~/Library/Logs/Cue` | `%LOCALAPPDATA%\Cue\Logs` | Full |
| `0600` LLM traces | Explicit owner-only DACL on file creation | Full |
| `~/Documents/Cue Calls` | `KnownFolders.Documents` (warn if OneDrive-redirected, see §6) | Full |
| `NSWorkspace.open` / reveal in Finder | `ShellExecute` (allowlisted) / `explorer.exe /select,` | Full |
| SwiftUI HUD + Swift Charts | WPF views + LiveCharts2/ScottPlot | Full |
| `ReleaseUpdater` (codesign, TeamID pin, atomic `.app` swap) | Velopack (GitHub source, delta updates, per-user install, rollback) + `WinVerifyTrust` and signer-certificate pinning + SHA256SUMS | Full |
| Developer ID + notarization | Authenticode via Azure Trusted Signing; SmartScreen reputation | Different |
| `build-app.sh`, macOS CI | `dotnet publish` (self-contained, win-x64 + win-arm64), Velopack pack, `windows-latest` CI | Full |

### 3.1 Sign in with Google (calendar + identity)

Replaces EventKit as the v1 calendar source and gives Cue the user's identity. There is no Cue backend: sign-in is local, tokens never leave the machine, and Cue talks to Google APIs directly.

**What it powers**
- `CalendarEventProvider` parity: current/next meeting, attendees (names, emails, RSVP), conference-link detection, end-time priors for `CallEndStateMachine`, attendee → vocabulary terms. The ported scoring (`selectBestMeeting`, `scoreMeeting`) and `CalendarMeetingContext` stay 1:1; only the fetch layer changes.
- Identity: the signed-in name/email labels the "You" channel and excludes the user from attendee vocabulary and dossier lookups.
- Meet bonus: a `conferenceData.conferenceSolution` of Google Meet ties the browser call to a calendar event exactly, not heuristically.

**Flow (OAuth 2.0 for installed apps)**
- Authorization code + PKCE (S256), system browser (never an embedded WebView: Google blocks them), loopback redirect on `http://127.0.0.1:<random port>/`, `state` check, single-use listener with a 5-minute timeout.
- Scopes, minimal and incremental: `openid email profile` at sign-in; `https://www.googleapis.com/auth/calendar.events.readonly` only when the user turns on calendar context. No Gmail/Drive scopes in v1 (Gmail scopes are *restricted* and need a paid CASA assessment).
- Library: `Google.Apis.Auth` + `Google.Apis.Calendar.v3` (Apache-2.0). Replace the default `FileDataStore` (plaintext JSON in `%APPDATA%`) with an `IDataStore` backed by DPAPI (`ProtectedData`, `CurrentUser`) or Windows Credential Manager.
- Refresh in the background; on `invalid_grant` drop to a "Reconnect Google" state in Settings and System Readiness instead of failing calls.
- Sign out: revoke at `https://oauth2.googleapis.com/revoke`, then delete the local token.

**Interface**
- `IAccountProvider` (`SignInAsync`, `SignOutAsync`, `CurrentAccount`, `StateChanged`) and `ICalendarProvider` (`FetchCurrentMeetingAsync(now)` → `CalendarFetchResult`). Google implements both; Graph (MSAL) and ICS plug in later behind the same interfaces.
- Calendar list selection in Settings (primary by default; all calendars the user ticks). Fetch window `now −2h … now +12h`, cached and refreshed on call start and every 5 min while a call is active.

**Google Cloud project requirements (owner: you)**
- OAuth client type "Desktop app"; its client secret is not confidential by design. Ship it in config, not in source control docs.
- Consent screen in **Production**. In *Testing* mode refresh tokens expire after 7 days, which looks like random sign-outs.
- `calendar.events.readonly` is a *sensitive* scope: Google verification (privacy policy URL, homepage, scope justification, demo video). Until verified, users see the "unverified app" screen and the cap is 100 users. No CASA assessment is needed for sensitive scopes.
- Privacy policy must state: calendar data is read locally, sent only to the user's chosen CLI agent as prompt context, never stored remotely by Cue.

**Tests**
- Pure: event → `CalendarMeetingContext` mapping from recorded Calendar API JSON fixtures (all-day, recurring instance, declined, no attendees, Meet/Zoom/Teams links in `location`/`description`/`conferenceData`).
- Integration (gated): loopback listener handles success, `access_denied`, state mismatch, timeout, port collision.

---

## 4. What cannot be replicated 1:1

- **On-device STT for free.** macOS ships `SpeechAnalyzer` models with the OS. Windows has no comparable built-in streaming engine (`Windows.Media.SpeechRecognition` is legacy and weak). We must ship or download a model (~100–700 MB) and own its runtime.
- **Tier 0 Apple Foundation Models.** Only Copilot+ PCs have an OS model (Phi Silica), and it requires package identity. Elsewhere it means a ~2 GB local model. Keep it off by default, as upstream does.
- **System calendar store.** No Windows equivalent to EventKit that an unpackaged app can read; the new Outlook doesn't expose a local store. Replace with OAuth providers (Graph/Google) or ICS; the CLI agent's own MCP calendar tools still work.
- **All Spaces.** Pinning to every virtual desktop needs an undocumented COM API that breaks across Windows builds. Ship best-effort with a fallback (re-show on desktop switch).
- **Stealth guarantees differ.** `WDA_EXCLUDEFROMCAPTURE` covers Windows Graphics Capture, DXGI duplication, and BitBlt captures (Zoom, Teams, Meet in Chrome/Edge, OBS, Snipping Tool), but not physical capture cards or a phone camera, same as macOS. RDP and some VDI clients need testing. Exclusive-fullscreen apps can draw over the HUD.
- **Notarization trust model.** Authenticode and SmartScreen reputation take time for a new certificate; first releases will show "unrecognized app" warnings.
- **Codex read-only sandbox.** Codex's Windows sandbox is less mature than macOS Seatbelt. Until verified, run Codex live turns with tools disabled, or allow Hybrid with Claude-only tool use.
- **FaceTime / Safari / macOS-only families** have no Windows counterparts.

---

## 5. Windows-specific improvements

1. **Job Objects**: guaranteed zero orphans (whole `claude` → MCP server tree), even if Cue crashes.
2. **Push-based call detection**: audio session state events + CapabilityAccessManager instead of 2 s polling; per-app camera attribution reduces duplex-family false positives.
3. **Call naming from window titles**: UI Automation or `GetWindowText` on the tracked PID ("Weekly sync | Microsoft Teams", Zoom meeting topic). No permission needed on Windows (macOS needs Accessibility). Feeds `activeCallName`, the pre-call brief, and vocabulary.
4. **Explicit endpoint form factor** for the AEC on/off decision. No name heuristics.
5. **GPU/NPU STT**: ONNX Runtime with DirectML enables larger, multilingual models (Parakeet TDT v3, Whisper large-v3-turbo) with better accent robustness than SpeechAnalyzer.
6. **Global hotkeys** for show HUD / start / stop / clear, usable while the call app has focus.
7. **Bluetooth HFP awareness**: detect Hands-Free endpoint switches (quality drop to 16 kHz) and surface a "use separate mic" hint.
8. **OS AEC option**: Win11 `IAcousticEchoCancellationControl` with a loopback reference, as an alternative to the ported AEC.
9. **Delta updates** via Velopack. Smaller downloads than full `.app` zips.
10. **Hardened launches**: prompts via stdin and temp files, which also fixes upstream's argv-size fragility.

---

## 6. Windows-specific risks & required hardening

- **CLI resolution and quoting**
  - Prefer native `claude.exe`. For npm `.cmd` shims, resolve to `node.exe <...>\@anthropic-ai\claude-code\cli.js`; never go through `cmd.exe`.
  - Pass system prompts via `--system-prompt-file` / `--append-system-prompt-file`. Pass one-shot prompts via stdin (stream-json input), and `--settings` via a temp file. Verify these flags against the CLI version you pin.
  - Codex has the same problem: `CodexCLIBackend` appends the combined system + user prompt as the last argv entry (`CodexCLIBackend.swift:38-50`). Feed it through stdin instead.
  - Use `ProcessStartInfo.ArgumentList` (correct quoting for `--tools ""`). Force UTF-8 on stdin/stdout/stderr.
  - Claude Code on Windows needs Git Bash for its Bash tool. Detect it and show it in System Readiness (`CLAUDE_CODE_GIT_BASH_PATH`).
- **Memory vault path safety** (security-relevant). Extend the traversal guards to cover:
  - `\` and `/`, drive letters, UNC and `\\?\` prefixes
  - alternate data streams (`name.md:stream`)
  - reserved names (`CON`, `NUL`, `COM1`…), trailing dots and spaces
  - case-insensitive comparison, and junctions/reparse points (`FileAttributes.ReparsePoint`)
- **Link/URI allowlist**. Windows protocol handlers are a known RCE surface (`ms-msdt:`, `search-ms:`, `ms-officecmd:`, `ms-excel:ofe|u|…`). Keep a strict allowlist. For `file:` chips, reveal in Explorer rather than executing; never `ShellExecute` `.exe/.bat/.cmd/.ps1/.lnk/.url/.hta/.js/.vbs`.
- **OneDrive-redirected Documents**: the vault and exports may sync mid-write. Use write-temp + `File.Replace`, tolerate sharing violations with retry, and offer a non-synced default (`%LOCALAPPDATA%`) toggle.
- **No system-audio permission prompt**: loopback is silent on Windows. Show a persistent tray state and HUD indicator while capturing (ethics/consent; also check local recording-consent laws in docs).
- **Process loopback edge cases**: verify capture continues across default-device changes and Bluetooth A2DP↔HFP switches. Re-activate on `OnDefaultDeviceChanged` if needed.
- **High DPI / multi-monitor**: per-monitor DPI v2 manifest; port `ensurePanelOnScreen` logic to `WM_DISPLAYCHANGE` / `WM_DPICHANGED`.
- **Google tokens**: never use the library's default plaintext token store; DPAPI-protect refresh tokens, redact tokens and attendee emails from logs and LLM traces, and bind the loopback listener to `127.0.0.1` only (not `localhost`, not `0.0.0.0`).
- **ARM64**: ship `win-arm64` builds (Snapdragon X). Check native deps (sherpa-onnx, ONNX Runtime) have arm64 binaries.

---

## 7. Fork, license & upstream-sync policy

- **License**: MIT. Keep `LICENSE` verbatim ("Copyright (c) 2026 Cue Contributors"). Ported C# code is a derivative work, so every distributed build includes that notice (About dialog + `LICENSE` in the install dir). New Windows code is also MIT.
- **Attribution**: README banner stating this is an unofficial Windows port of `maccman/cue`, not affiliated with or endorsed by upstream. MIT grants no trademark rights; ship as "Cue for Windows (unofficial)" and be ready to rename if upstream objects.
- **Third-party notices**: `THIRD_PARTY_NOTICES.md` for NuGet packages and models. NVIDIA Parakeet is CC-BY-4.0 (attribution required), Whisper is MIT, and sherpa-onnx is Apache-2.0 (include its NOTICE).
- **Identity separation**: new AppUserModelID / product name; updater points only at `gduplessy/cue-windows` releases; release tags `win-v*` so upstream's `v*` release workflow never fires on Windows tags; never reuse upstream signing identities.
- **Repo layout for cheap upstream merges**: keep the upstream macOS code together in `macos/` (moved there as a pure rename, so `git merge` follows it with `merge.directoryRenames=true`) and all Windows code in `windows/`; see `windows/UPSTREAM_SYNC.md` for the sync steps. `git merge upstream/main` then never conflicts.
- **Sync process**: `windows/UPSTREAM_SYNC.md` records the last ported upstream SHA and a Swift-file → C#-file map. Each sync runs `git diff <last>..upstream/main -- Sources Tests`, ports the deltas, ports any new tests, and bumps the SHA. Keep C# type and member names 1:1 with Swift to make the diffs mechanical.
- **Upstream contributions**: platform-neutral fixes found during the port (argv prompts, path guards) go back as PRs to `maccman/cue` from this fork.
- **CI**: add `windows-ci.yml` (`windows-latest`, `dotnet test`, publish x64/arm64). Disable the upstream macOS workflows in the fork's Actions settings (not in files) to keep merges clean.

---

## 8. Phased plan

Estimates assume one senior engineer with AI assistance. The phases are broken into 25 self-contained, individually shippable plans in [`plans/`](../plans/README.md) (index, dependency order, status).

**Phase 0 — Spikes / de-risk (3 days)**
- Process loopback (exclude self) + mic simultaneously; device switch; BT HFP switch.
- `WDA_EXCLUDEFROMCAPTURE` matrix: Zoom, Teams (new), Meet in Chrome/Edge, Slack huddle, Discord, OBS (WGC + DXGI), Snipping Tool, Win+Shift+S, RDP.
- Persistent `claude.exe -p --input-format stream-json` over stdin on Windows; prompt-file flags; Job Object teardown with MCP children.
- sherpa-onnx streaming on real call audio: latency, WER, CPU vs DirectML.
- Session-manager + CapabilityAccessManager detection for Teams/Zoom/Chrome/Edge.
- Exit: written go/no-go per item; pick STT model.

**Phase 1 — Core port (8–10 days)**
- `Cue.Core`: models, settings + migrations, prompts, launch-spec builders, stream parsers (Claude/Codex), tool-call tracker, context store, heuristic trigger, transcript cleaner, farewell detector, call-end state machine, memory store, exporter, semver/checksum logic, logger.
- Port each module together with its own Swift tests (not all tests up front), so the suite stays green. Exit: green suite. Of the 177 tests, 5 are macOS-only (entitlements, codesign, app bundle) and 2 cover Tier 0; they become explicit skips with Windows equivalents where meaningful.

**Phase 2 — Platform layer (8–10 days)**
- Mic capture, process loopback, SPSC ring buffer, endpoint monitor, AEC port (golden tests: feed recorded far/near WAVs, compare ERLE to Swift output).
- Call detector (session events + capability store + window titles), app-exit waits, power events, `CallEndMonitor` wiring.
- CLI resolution, Job Objects, `ClaudePersistentSession` / one-shot / Codex backends.

**Phase 3 — Transcription (4–5 days)**
- `SherpaTranscriptionEngine`: per-channel streaming, volatile/final mapping, hotword vocabulary with live update, model download/verify (SHA-256) on first run, resampling to 16 kHz.
- Optional final-pass re-decode with Parakeet/Whisper on VAD segments.

**Phase 4 — UI (8–10 days)**
- Tray menu, global hotkeys, HUD (header, idle, dossier, tip cards, Likely Next, transcript drawer, post-call, docs tray), visual cards incl. charts, banners (detected / auto-end countdown), Settings (all tabs incl. System Readiness, vocabulary, memory, updates), stealth toggle, multi-monitor and DPI handling.

**Phase 5 — Sign in with Google, calendar & Tier 0 (5–7 days)**
- Sign in with Google (§3.1): PKCE loopback flow, DPAPI token store, account state in Settings/System Readiness, sign-out with revoke.
- `ICalendarProvider` Google implementation; reuse ported scoring and vocabulary extraction. ICS URL provider as the no-sign-in fallback.
- Start Google OAuth verification at the beginning of Phase 1 (it takes days to weeks), not here.
- Optional: Graph (MSAL) provider; Tier 0 via Phi Silica (if packaged) or ONNX GenAI, off by default.

**Phase 6 — Packaging, updates, CI (3–4 days)**
- Velopack pack + GitHub Releases, Azure Trusted Signing, signer pinning, `win-v*` release workflow, x64 + arm64.
- `LICENSE`, `THIRD_PARTY_NOTICES.md`, About dialog.

**Phase 7 — Hardening & QA (5 days)**
- Security pass on path guards, URI allowlist, and argv/stdin.
- Multi-hour call soak (memory bounds, handle leaks), sleep/wake, device hot-swap, OneDrive vault.

**Total: ~8–10 weeks** (≈7–8 without the optional Phase 5 items).

### Parity checklist (exit criteria for v1.0)
- [ ] All 177 Swift tests ported (170 passing, 7 explicit macOS/Tier 0 skips); plus Windows-specific tests for paths/URIs/CLI resolution
- [ ] Both channels transcribed on speakers (AEC on) and headphones (AEC bypassed)
- [ ] Auto-detect + auto-end on Zoom, Teams, Meet (Chrome/Edge), Slack
- [ ] HUD absent from Zoom/Teams/Meet/OBS shares with Stealth on, present with it off
- [ ] Brief, coach tips, research workers, Likely Next, post-call summary, Sync Recap, memory update/undo/compact
- [ ] Sign in with Google → current meeting, attendees and Meet link appear in the brief; sign-out revokes the token
- [ ] Zero `claude`/`node` processes after quit or crash
- [ ] Signed auto-update from `win-v1.0.0` → `win-v1.0.1` with rollback test

---

## 9. Open decisions

1. **STT model default**: streaming Zipformer only (small, fast), or two-pass with Parakeet finals (better accuracy, ~650 MB)? Decide after the Phase 0 spike.
2. **Packaging**: unpackaged + Velopack (recommended), or MSIX/sparse package (unlocks Phi Silica and the Windows calendar APIs, but adds Store-style friction)?
3. **Calendar in v1**: decided: Sign in with Google ships in v1 (§3.1). Open: include Microsoft Graph in v1 or defer?
4. **Codex on Windows**: tools disabled live until its sandbox is verified, or excluded from v1?
