# 070 • Visual Intelligence — recorded review

Windows only, based on preview 2. Keep the existing call lifecycle and speech pipeline independent. No dependency on the unmerged Playback branch.

- Open a separate review window from the tray. Select a local recording, play and seek, overlay facial motion and align a waveform, event markers and clickable transcript to media timestamps.
- Run a separate local worker with pinned dependencies and checksum-verified MediaPipe models. Decode in memory, sample at bounded cadence and use the installed English Zipformer model when available. Handle missing speech models, audio-only gaps, unsupported files and cancellation explicitly.
- Extract facial movements, head motion, posture, gestures and measurable audio features. Abstain on missing or ambiguous tracking. Do not infer identity, intent, emotions or honesty.
- Verify timing, gap handling, shutdown, real clip analysis and isolated operation without a meeting. Verify WPF seeking with a supported MP4. Leave no video copies or automatic history.
