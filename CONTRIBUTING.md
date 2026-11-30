# Contributing to Cue

Thanks for taking the time to contribute to Cue! Cue is an open-source, privacy-first macOS live call assistant built in pure Swift.

## Requirements

- **macOS 26+** on Apple Silicon
- **Swift 6.2+** (included with Xcode on macOS 26)
- Optional: `claude` or `codex` CLI installed if working on CLI agent backends

## Local Development

```bash
# Run the full test suite with warnings treated as errors
swift test -Xswiftc -warnings-as-errors

# Build a debug .app bundle (ad-hoc signed with stable bundle ID)
./scripts/build-app.sh debug

# Build a release .app bundle, ZIP archive, and SHA-256 checksums
./scripts/build-app.sh release --zip --checksums

# Launch the built app
open build/Cue.app
```

If you modify `scripts/generate-app-icon.swift`, regenerate the macOS icon bundle with:

```bash
swift scripts/generate-app-icon.swift --icns-out Resources/AppIcon.icns
```

## Engineering Guidelines

- **Swift 6 strict concurrency**: All code must compile cleanly under `swift test -Xswiftc -warnings-as-errors`. Avoid unchecked concurrency escapes unless backed by explicit synchronization.
- **On-device & privacy-first**: Keep audio capture, speech transcription, and local storage on-device. Do not introduce analytics, telemetry, or unexpected third-party network calls.
- **No personal or environment-specific data**: Never commit personal names, company names, local filesystem paths, credentials, Apple Team IDs, or private CLI integrations.
- **Focused changes**: Keep pull requests scoped to one bug fix or feature, and include unit tests under `Tests/CueCoreTests` for core logic changes.

## Submitting a Pull Request

1. Fork `maccman/cue` and create a feature or fix branch from `main`.
2. Make your changes and add or update tests as needed.
3. Run `swift test -Xswiftc -warnings-as-errors` and `./scripts/build-app.sh release --zip`.
4. Open a pull request against `main` using the PR template and describe how you verified your change.

For bug reports and feature proposals, please open an issue using the templates in `.github/ISSUE_TEMPLATE/`.
