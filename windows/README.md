# Cue for Windows

Unofficial Windows port of Cue, a .NET 10 + WPF rewrite of the macOS app in `macos/Sources/`.

## Prerequisites

- Windows 10 version 2004 (build 19041) or later
- .NET 10 SDK (`dotnet --list-sdks` shows a `10.` line; pinned by `global.json`)

## Build and test

Run from `windows/` (so `windows/global.json` pins the SDK):

| Purpose | Command |
|---|---|
| Build | `dotnet build Cue.sln -c Release` |
| Tests (CI set) | `dotnet test Cue.sln -c Release --filter "Category!=Device"` |
| One test class | `dotnet test tests/Cue.Core.Tests -c Release --filter "FullyQualifiedName~<ClassName>"` |
| Format check | `dotnet format Cue.sln --verify-no-changes` |

Tests that need real audio devices are tagged `[Trait("Category","Device")]` and are excluded from CI.

## Calendar

Settings > General > Account & Calendar offers Google sign-in (read-only events) or, without it, a private ICS
calendar address. Both are stored DPAPI-encrypted under `%LOCALAPPDATA%\Cue\auth`. Google sign-in needs an OAuth
client in `%APPDATA%\Cue\oauth.json`; see "Google sign-in client" in `RELEASING.md`.

## Layout

- `src/Cue.Core`: platform-neutral logic ported 1:1 from `macos/Sources/CueCore` (`net10.0`, no Windows APIs)
- `src/Cue.Platform.Windows`: Win32, WASAPI, process and OS integration
- `src/Cue.Speech`: speech-to-text engine adapters
- `src/Cue.App`: WPF app (tray, HUD, settings)
- `tests/`: xUnit tests (`Cue.Core.Tests`, `Cue.Platform.Tests`, `Cue.App.Tests`) and process-cleanup helper (`Cue.TestChildTree`)
- `tools/Cue.Harness`: headless CLI transcript replay harness
- `QA/`: parity/security reports and long-run soak scripts (`soak.ps1`, `SoakVerdict.ps1`, `HandleTypes.ps1`)
- `spikes/`: Phase 0 experiments, isolated from the shared build settings and not part of `Cue.sln`
- `RELEASING.md`: how Windows releases are built, signed and updated
- `UPSTREAM_SYNC.md`: upstream port ledger; `THIRD_PARTY_NOTICES.md`: licenses

Design and plans: `docs/WINDOWS_PORT_PLAN.md` and `plans/README.md`.
