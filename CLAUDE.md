# CLAUDE.md — Cue for Windows

Unofficial Windows port (.NET 10 + WPF) of [maccman/cue](https://github.com/maccman/cue).

## Repository layout

- `macos/` — **Read-only** upstream Swift reference (`macos/Sources/`, `macos/Tests/`). Never edit `macos/` except during an explicit upstream sync (`windows/UPSTREAM_SYNC.md`).
- `windows/` — Active .NET 10 + WPF solution (`Cue.sln`):
  - `src/Cue.Core` — platform-neutral logic ported 1:1 from `macos/Sources/CueCore` (`net10.0`, no Windows APIs)
  - `src/Cue.Platform.Windows` — Win32, WASAPI, process Job Objects, calendar/OAuth, update verifier
  - `src/Cue.Speech` — sherpa-onnx transcription engine adapters and model downloads
  - `src/Cue.App` — WPF tray app, stealth HUD, banners, settings, updates
  - `tests/` — `Cue.Core.Tests`, `Cue.Platform.Tests`, `Cue.App.Tests`, `Cue.TestChildTree`
  - `tools/Cue.Harness` — headless CLI transcript replay harness
  - `QA/` — parity/security reports and soak scripts (`soak.ps1`, `SoakVerdict.ps1`, `HandleTypes.ps1`)
  - `spikes/` — **Frozen** Phase 0 experiments, excluded from `Cue.sln`. Never modify or reference them.
- `plans/` — Implementation plans and status index (`plans/README.md`).

## Build, test, and format commands

**Always run `dotnet` commands from `windows/`** so `windows/global.json` pins the .NET 10 SDK and analyzer set:

```powershell
cd windows
dotnet build Cue.sln -c Release --no-incremental
dotnet test Cue.sln -c Release --no-build --filter "Category!=Device"
dotnet format Cue.sln --verify-no-changes
dotnet run --project tools/Cue.Harness -c Release --no-build -- --transcript tools/Cue.Harness/samples/demo.txt --out "$env:TEMP\cueh-smoke"
```

- Tests that require real audio hardware, downloaded speech models, or live CLIs are tagged `[Trait("Category", "Device")]` and excluded from CI via `--filter "Category!=Device"`.
- Build settings enforce `Nullable=enable`, `TreatWarningsAsErrors=true`, `AnalysisLevel=latest-recommended`, file-scoped namespaces, and `windows/.editorconfig`.
- Use `.ConfigureAwait(false)` in `Cue.Core`, `Cue.Platform.Windows`, and `Cue.Speech`.

## Upstream parity & conventions

- Mark every deliberate behavioral divergence from upstream Swift with a `// Windows:` comment explaining why.
- Update `windows/UPSTREAM_SYNC.md` whenever porting upstream changes or changing an intentional divergence.
- When adding a NuGet package with native binaries to `windows/Directory.Packages.props`, reproduce its license notice in `windows/THIRD_PARTY_NOTICES.md`.

## Git rules

- `origin` is `gduplessy/cue-windows`. **Never push to `maccman/cue`** or add it as a push remote; fetch upstream by URL only (`windows/UPSTREAM_SYNC.md`).
- Never commit secrets, OAuth credentials (`appsettings.oauth.json`), or signing metadata.
