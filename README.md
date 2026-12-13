<div align="center">

<picture>
  <source media="(prefers-color-scheme: dark)" srcset="windows/brand/logo/cue-lockup-on-dark.png" />
  <img src="windows/brand/logo/cue-lockup-on-light.png" alt="Cue" width="320" />
</picture>

# Cue for Windows

**A live meeting coach for Windows, powered by your own Claude Code or Codex CLI**

<p>
  <img src="https://img.shields.io/badge/Windows-10%202004%2B%20%7C%2011-0f172a" alt="Windows 10 2004 or later, or Windows 11" />
  <img src="https://img.shields.io/badge/.NET-10-512BD4?logo=dotnet&logoColor=white" alt=".NET 10" />
  <img src="https://img.shields.io/badge/status-in%20development-FAB329" alt="Status: in development" />
  <a href="LICENSE"><img src="https://img.shields.io/badge/License-MIT-3b82f6" alt="License: MIT" /></a>
</p>

</div>

> [!IMPORTANT]
> **This is an unofficial fork.** It is a Windows port of [maccman/cue](https://github.com/maccman/cue), a macOS app. It is not made, reviewed, endorsed or supported by the original author. Please do not send Windows problems to the upstream project.
>
> **If anything here is a problem** (the name, the attribution, the artwork, or the fork existing at all), contact me through [@gduplessy](https://github.com/gduplessy) or [gduplessy.com](http://gduplessy.com) and I will sort it out.
>
> The original macOS README is kept in **[README.macos.md](README.macos.md)**.

---

<div align="center">
  <a href="https://github.com/gduplessy/cue-windows/releases/download/win-v0.1.0-preview.3/Cue-Preview-3.mp4">
    <picture>
      <source media="(prefers-reduced-motion: reduce)" srcset="windows/brand/social/cue-preview-3.jpg" />
      <img src="windows/brand/social/cue-preview-3.webp" width="768" alt="Cue for Windows highlights the transcript lines that distinguish Friday’s pilot from the wider rollout two weeks later." />
    </picture>
  </a>
  <br />
  <b><a href="https://github.com/gduplessy/cue-windows/releases/download/win-v0.1.0-preview.3/Cue-Preview-3.mp4">Download the launch film with sound</a></b> · 30 seconds · 1080p MP4 · 47.4 MiB
</div>

Cue listens to both sides of your call, transcribes the speech on your PC, and runs a multi-agent pipeline through the **Claude Code** (`claude`) or **OpenAI Codex** (`codex`) CLI you already pay for. Because research goes through your own CLI, there are no built-in SaaS integrations: you choose which folders and MCP servers from your own setup the agent may use.

The Windows version is a rewrite in C# (.NET 10 and WPF). The original Swift sources stay in the repository, unchanged, as the behavioral reference.

<div align="center">
  <img src="windows/brand/mockups/hud-live.png" alt="Design mockup of the Cue floating panel during a call, with a call brief, an answer card, a contradiction warning and a likely next question" width="460" />
  <br />
  <sub><b>Design mockup with made-up data.</b> The floating panel (HUD) is built; the real one differs in layout.</sub>
</div>

## Status

**[Download Cue for Windows 0.1.0 Preview 3](https://github.com/gduplessy/cue-windows/releases/tag/win-v0.1.0-preview.3)** · [x64 installer](https://github.com/gduplessy/cue-windows/releases/download/win-v0.1.0-preview.3/Cue-0.1.0-preview.3-win-x64-Setup.exe) · [Arm64 installer](https://github.com/gduplessy/cue-windows/releases/download/win-v0.1.0-preview.3/Cue-0.1.0-preview.3-win-arm64-Setup.exe) · [SHA-256 checksums](https://github.com/gduplessy/cue-windows/releases/download/win-v0.1.0-preview.3/SHA256SUMS.txt)

Preview 3 adds [Visual Intelligence](#visual-intelligence) for Windows x64. Both installers are unsigned and updates are manual. Windows on Arm remains untested.

Live audio capture, high-accuracy transcription, Ask, Markdown reports and local memory have been verified on Windows 11 x64 with Claude Code and headphones. Real meeting-app detection, screen sharing and loudspeaker echo checks remain open.

| Area | State |
| --- | --- |
| Ported core logic (call state, prompts, agents, memory, export) | Built, tested |
| Microphone and call-audio capture, echo cancellation | Built; mic and loopback verified on headphones; loudspeaker echo open |
| On-device transcription | Built; default Zipformer and high-accuracy Parakeet verified on live audio (WER benchmark open) |
| Call detection and automatic call end | Built; not yet checked against real meeting apps |
| Tray app, global shortcuts, settings, System Readiness | Built; verified by hand on Windows 11 x64 |
| Floating HUD, cards, link chips, banners | Built; live Ask-box cards and screen-capture test pass; meeting-app Stealth checks open |
| Visual Intelligence | Recorded playback and controlled window capture tested on x64. Real meeting apps and live AI follow-ups remain unverified. |
| Installer and updates | Unsigned preview installer published; updates are manual |
| Code signing and in-app update install | Blocked until a signing certificate is set up |
| Sign in with Google and Google Calendar | Built against test doubles; live sign-in needs a Google OAuth client |
| Calendar from a private ICS address (no sign-in) | Built; not tried with a real feed |
| Security hardening, long-run testing, parity review | Reviewed; hardening plans 030–039 merged ([security review](windows/QA/SECURITY_REVIEW.md)); loudspeaker echo and real meeting-app checks open |

Per-plan detail, including every open check, is in [plans/README.md](plans/README.md).

## Visual Intelligence

Review a conversation alongside its transcript. Select a sentence or a movement to jump to that moment in the recording. The timeline shows smile movement in teal, audio level in blue and events in gold. Gaps indicate lost tracking. A head turn or a pause alone cannot tell you how someone feels.

1. On Windows x64, install [uv](https://docs.astral.sh/uv/getting-started/installation/) and restart Cue. From the tray, choose **Visual Intelligence… → Set up local models**. Setup downloads an isolated Python runtime, libraries and two MediaPipe models. Install English Zipformer in Cue for recorded captions.
2. Choose **Open recording** for a local video up to two hours long. H.264/AAC MP4 is recommended. During an active call, **Live window** lets you choose an authorized application window and analyze the full view or one quadrant of a 2 × 2 grid. Stop capture from the HUD or review window.
3. Choose **Local suggestion** for an offline follow-up or **Ask AI…** to review a short text excerpt before sending it to your configured provider. Use **Save** to keep a review. Under **History**, select two reviews to compare pace and movement rates.

> **Before a live call** · Get permission from participants. The review window is visible in screen shares. A selected quadrant stays fixed when the meeting layout changes. Live audio follows Cue’s existing audio settings independently of the selected window.

See the [setup and privacy guide](windows/QA/VISUAL_INTELLIGENCE.md) for measurement limits and validation details.

## Highlights

- **Two channels, no virtual audio driver.** Your microphone and the call app's audio are captured separately with WASAPI (process loopback), so the transcript separates **You** from **Remote**. An echo canceller handles loudspeaker bleed; it passes its tests but has not been checked against real speakers.
- **Transcription on your PC.** [sherpa-onnx](https://github.com/k2-fsa/sherpa-onnx) with a streaming Zipformer model, plus your own vocabulary (names, companies, acronyms). An optional high-accuracy mode adds Parakeet TDT 0.6B v2 for punctuated, mixed-case transcripts and switches live without restarting Cue. English only. The default mode produces uppercase text without punctuation.
- **Layered agent pipeline.** A pre-call brief, a warm fast coach that stays quiet unless it has something useful, parallel research workers, and a "likely next questions" strategist.
- **Call detection.** Notices when a meeting app starts using your microphone and audio, ignores dictation tools, and offers to start. It can end and save the session when the call goes quiet or the app closes.
- **Memory across calls.** A local Markdown vault of people, organizations, topics, commitments and vocabulary, with extra guards against Windows path tricks.
- **Markdown call reports** saved locally (`%LOCALAPPDATA%\Cue\Calls` by default, configurable in Settings).
- **Stealth mode.** The HUD and banners use `WDA_EXCLUDEFROMCAPTURE`, and the header shows whether Windows accepted it. An automated test found them hidden from two Windows capture APIs; Zoom, Teams, Meet, Slack, Discord and OBS are **not yet tested**, so check your own meeting app before relying on it. The Settings window and tray menu remain visible to others.
- **Rich cards and safe links.** Metrics, charts, tables, quotes and checklists. Link chips open web and mail links, show local files in Explorer without running them, and copy anything else.

## How it works

```mermaid
flowchart LR
    subgraph Audio["Dual-channel capture"]
        Mic["Microphone<br/>(WASAPI)"]
        Loop["Call app audio<br/>(process loopback)"]
        AEC["Echo canceller"]
    end

    subgraph ASR["On-device transcription"]
        STT["sherpa-onnx<br/>(+ your vocabulary)"]
    end

    subgraph Pipeline["Agent pipeline (your CLI)"]
        Coach["Fast coach<br/>(warm persistent session)"]
        Research["Parallel research workers"]
        Preempt["Pre-call brief and<br/>likely next questions"]
    end

    HUD["Stealth floating HUD<br/>(cards, charts, link chips)"]
    Out["Markdown report<br/>and memory vault"]

    Mic --> AEC
    Loop --> AEC
    AEC --> STT
    STT --> Coach
    STT -.-> Preempt
    Coach -->|"dispatch lookups"| Research
    Coach --> HUD
    Research --> HUD
    Preempt --> HUD
    Coach --> Out
```

## Requirements

- **Windows 10 version 2004 (build 19041) or later**, or Windows 11. Development and testing so far: Windows 11, x64.
- **.NET 10 SDK** (only needed to build from source; the preview installer is self-contained).
- For AI coaching, sign in to one of these CLIs. Local recording review works without a CLI.
  - [**Claude Code**](https://docs.anthropic.com/en/docs/claude-code) 2.1.299 or later. Recommended for live coaching.
  - [**OpenAI Codex CLI**](https://github.com/openai/codex) 0.156.0 or later, alone or in **Hybrid** mode. Codex coaching turns took about 17 to 19 seconds in testing, which is slow for live use.
- **Git for Windows** is recommended for Claude Code's shell tool.
- Disk space for speech models: about **190 MB**, plus about **660 MB** for high-accuracy mode.

## Build and run

Quit any running copy of Cue before upgrading. Download the installer for your PC from [Preview 3](https://github.com/gduplessy/cue-windows/releases/tag/win-v0.1.0-preview.3). Compare its hash with the matching entry in `SHA256SUMS.txt` before running it. Windows may warn about the unsigned publisher.

```powershell
Get-FileHash .\Cue-0.1.0-preview.3-win-x64-Setup.exe -Algorithm SHA256
```

To build from source, run the following commands.

```powershell
git clone https://github.com/gduplessy/cue-windows.git
cd cue-windows/windows
dotnet run --project src/Cue.App -c Release
```

Cue starts in the notification area (system tray). On first run:

1. Open **Settings** from the tray icon and go to **System Readiness**.
2. Use it to check your CLI sign-in and to download the speech model.
3. Add your name, a short description of your work, and any vocabulary.

### Global shortcuts

You can change these in Settings.

| Shortcut | Action |
| --- | --- |
| `Ctrl+Shift+L` | Start live call assist |
| `Ctrl+Shift+H` | Show or focus Cue |
| `Ctrl+Shift+K` | Clear the HUD |
| `Ctrl+Shift+E` | End the call and export |

### Where your files go

| What | Location |
| --- | --- |
| Call reports | `%LOCALAPPDATA%\Cue\Calls` |
| Memory vault | `%LOCALAPPDATA%\Cue\Memory` |
| Settings | `%APPDATA%\Cue` |
| Logs and speech models | `%LOCALAPPDATA%\Cue` |
| Optional vision runtime and models | `%LOCALAPPDATA%\Cue\Vision` |
| Saved visual reviews | `%LOCALAPPDATA%\Cue\Vision\History` |

Call reports and memory default to `%LOCALAPPDATA%\Cue` so Windows Defender Controlled Folder Access does not block writes. You can choose another folder (including `Documents`) in **Settings**.

## Permissions

| Access | Purpose |
| --- | --- |
| **Microphone** | Your side of the call. Windows microphone privacy settings must allow desktop apps. |
| **Call app audio** | The other side, captured from the meeting app's process. |
| **Window capture** | Optional. Capture starts only after you select a window and confirm. A new call requires a new selection. |
| **Calendar** | Optional. Meeting titles, attendees and details feed the pre-call brief. The Google token is stored encrypted for your Windows account. |
| **Network** | Model and runtime downloads (Hugging Face, GitHub, PyPI and Google), your calendar if you connect one, and whatever your CLI does. |

## Privacy and security

Read this before using Cue on a real call.

- **Visual review is local by default.** Cue keeps video frames in memory. Saved reviews use Windows account encryption (DPAPI) and contain names, transcripts, event timing, audio levels and pitch estimates. They omit source paths, face coordinates and media. You can delete individual reviews in **History**.
- **Audio stays on your PC.** Cue transcribes locally and does not upload audio.
- **Live call coaching sends transcript text and context** such as your notes to the model provider behind your CLI. The separate visual **Ask AI…** action sends only the text excerpt you approve. It excludes video and audio.
- **No telemetry.** Cue has no analytics, usage tracking or automatic crash reports.
- **What agents may do during a call is limited by default.** Briefing and research read text other people control, so your CLI agent gets no shell, no MCP servers and no skills. Claude Code can read only folders you list in Settings and search the web if you allow it; Codex reads no files. Shell commands and named MCP servers are opt-ins under **Settings > General > Assistant**, and each one widens what a hostile caller or invite could do. Sync Recap, which you start yourself, is not limited this way.
- **Process cleanup.** Every CLI process Cue starts is placed in a Windows Job Object and closed with the session.
- **Know the law where you are.** Recording or transcribing a call can require the consent of everyone on it.

**Reporting a security problem in the Windows port:** contact me privately through the links at the top. Do not open it publicly, and do not report it upstream. [SECURITY.md](SECURITY.md) describes the macOS app.

## Differences from the original

| | Original (macOS) | This fork (Windows) |
| --- | --- | --- |
| Language and UI | Swift 6, SwiftUI | C#, .NET 10, WPF |
| Remote audio | Core Audio Process Taps | WASAPI process loopback |
| Transcription | Apple `SpeechAnalyzer` | sherpa-onnx, models downloaded on demand |
| On-device question extractor | Apple Foundation Models (optional) | Not available |
| App surface | Menu bar | Notification area (tray) |
| Shortcuts | Menu key equivalents | Configurable global hotkeys |
| Stealth | `NSPanel` with `sharingType = .none` | `WDA_EXCLUDEFROMCAPTURE`; HUD is not resizable |
| Calendar | macOS Calendar | Google Calendar or a private ICS address |
| Process cleanup | Process registry | Process registry plus Job Objects |
| Prompt delivery to CLIs | Command-line arguments | Files and standard input, to fit Windows limits |
| Agent tool access in briefing and research | Shell, file reads, MCP servers and skills | Off by default; listed folders (Claude) and opt-ins |
| Updates | Verified auto-update | Checks for updates; installing waits for code signing |
| Releases | Signed `.dmg` and `.zip` | Unsigned preview installer (signing pending) |

Small intentional differences in behavior are marked `// Windows:` in the source. One example: speech that is still being transcribed when a call stops is saved rather than dropped.

## Development

From the `windows` folder:

```powershell
dotnet build Cue.sln -c Release
```

```powershell
dotnet test Cue.sln -c Release --filter "Category!=Device"
```

```powershell
dotnet format Cue.sln --verify-no-changes
```

To run a scripted call without audio or a model account:

```powershell
dotnet run --project tools/Cue.Harness -c Release -- --transcript tools/Cue.Harness/samples/demo.txt --out out
```

Tests that need real audio devices or speech models are tagged `Device` and are excluded above and in CI.

| Path | Contents |
| --- | --- |
| `windows/src/` | The Windows app: core logic, platform layer, speech, WPF shell |
| `windows/tests/` | xUnit tests, including ports of the upstream Swift tests |
| `windows/tools/` | Headless test harness |
| `windows/RELEASING.md` | How Windows releases are packaged and signed |
| `windows/brand/` | Logo, icons, mockups and [brand guide](windows/brand/index.html) (open locally) for this fork |
| `windows/UPSTREAM_SYNC.md` | Which upstream files have been ported, and at what commit |
| `docs/WINDOWS_PORT_PLAN.md`, `plans/` | Design and the step-by-step build plan |
| `macos/Sources/`, `macos/Tests/` | Upstream Swift code, unchanged |

Contributions are welcome as pull requests against `main`. [macos/CONTRIBUTING.md](macos/CONTRIBUTING.md) is the upstream macOS guide.

## Credits and license

Cue was created by the author of [maccman/cue](https://github.com/maccman/cue); the product idea, design and behavior are theirs. This fork brings it to Windows. The logo and artwork in `windows/brand/` were made for this fork and are not the upstream icon.

MIT License, with the upstream copyright notice retained: see [LICENSE](LICENSE). Speech models and libraries have their own licenses: see [windows/THIRD_PARTY_NOTICES.md](windows/THIRD_PARTY_NOTICES.md).
