# Security Policy

## Supported Versions

Security fixes are released on the latest `main` branch and published to the latest GitHub Release of `maccman/cue`.

| Version | Supported |
| --- | --- |
| Latest release | Yes |
| Older releases | No — please update to the latest version |

## Reporting a Vulnerability

**Please do not report security vulnerabilities in public GitHub issues.**

Instead, report them privately using GitHub Security Advisories:

- Go to `https://github.com/maccman/cue/security/advisories/new` and submit a private vulnerability report.

Please include:

- A clear description of the vulnerability and potential impact
- Steps to reproduce or a minimal proof of concept
- Affected Cue version and macOS version
- Any suggested mitigation or patch (optional)

You can expect an initial acknowledgment within 3 business days and regular status updates until a fix is coordinated and released.

## Security & Privacy Architecture

- **On-device audio & transcription**: System call audio (via Core Audio Process Taps) and microphone audio are transcribed locally with Apple's on-device `SpeechAnalyzer`. Raw audio is never uploaded by Cue.
- **Hardened Runtime**: Official release builds are signed with Hardened Runtime (`--options runtime --timestamp`) and notarized by Apple when signing credentials are configured.
- **Verified auto-updates**: Cue's built-in updater only downloads over HTTPS from trusted GitHub release hosts, verifies SHA-256 digests against `SHA256SUMS.txt`, validates `codesign --verify --deep --strict`, and enforces Developer ID Team Identifier continuity before replacing the app bundle.
- **No telemetry**: Cue does not collect analytics, usage telemetry, or crash reports automatically.
