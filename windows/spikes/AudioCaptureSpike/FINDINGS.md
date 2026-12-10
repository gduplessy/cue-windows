# Spike 002 findings: dual-channel capture (mic + process loopback excluding Cue)

Plan: `plans/002-spike-audio-capture.md`. Throwaway console app; not part of `windows/Cue.sln`.

## Environment

- OS: Windows 11 Pro 10.0.26100 (build 26100), x64; .NET SDK 10.0.404, runtime 10.0.15.
- Packages (pinned in the `.csproj`, because plan 001's `Directory.Packages.props` does not exist yet):
  `NAudio` 3.3.0, `Microsoft.Windows.CsWin32` 0.3.371. A local `nuget.config` adds nuget.org, because the machine has no global NuGet source.
- Default render: `Headphones (WH-1000XM3)` (Bluetooth A2DP, mix 44.1 kHz float32 stereo).
  Default capture: `Headset (WH-1000XM3)` (Bluetooth HFP mic, mix 16 kHz float32 mono).
  Other endpoints: LG ULTRAGEAR (NVIDIA HDMI), S/PDIF, Steam Streaming Speakers/Microphone.
- Microphone consent registry at startup: HKLM=Allow, HKCU=Allow, HKCU\NonPackaged (desktop apps)=Allow.

## How to run

```powershell
dotnet build windows/spikes/AudioCaptureSpike
dotnet run --project windows/spikes/AudioCaptureSpike -- --seconds 60 --out $env:TEMP\acs --tone
# Control signal from a separate, non-child process (it MUST appear in remote.wav):
windows/spikes/AudioCaptureSpike/bin/Debug/net10.0-windows10.0.19041.0/AudioCaptureSpike.exe --play-tone 1000 --seconds 20
# Re-analyze any WAV:
dotnet run --project windows/spikes/AudioCaptureSpike -- --analyze <file.wav> --check-freq 440,1000
```

Outputs in `--out`: `remote.wav` (float32 48 kHz mono), `mic.wav` (float32 mono at the device's native rate; a
new `mic.N.wav` segment is written if a re-open changes the rate), and `events.log` (activation HRESULTs, formats,
device notifications, active render sessions, per-second RMS and sample counts, working set, summary, tone analysis).

Tone analysis: Hann-windowed single-bin DFT (Goertzel, 1 Hz resolution) on 1 s blocks. The report gives the median
power at the target bin minus the mean power at the target ±20/40/60/80 Hz. A ratio of at least +20 dB means
`PRESENT`. A pure tone measures roughly +30 to +47 dB here. Absence measures about 0 dB (±3).

## Step 2 verification

`dotnet run ... -- --seconds 10 --tone --out $env:TEMP\acs1` returned exit 0. It wrote `remote.wav` (1,964,218 B), `mic.wav` (669,498 B) and `events.log`:

```
[remote] ActivateAudioInterfaceAsync("VAD\Process_Loopback", EXCLUDE_TARGET_PROCESS_TREE, pid=145368) apartment=MTA
[remote] ActivateAudioInterfaceAsync S_OK
[remote] Initialize S_OK format=float32 48000 Hz 2 ch, flags=0x88060000, bufferFrames=480
[mic] open (initial) device="Headset (WH-1000XM3)" ... format=IeeeFloat 16000 Hz 32-bit 1 ch
[tone] self-tone 440 Hz gain=0.1 playing via WasapiOut shared IeeeFloat 48000 Hz 32-bit 2 ch
[fft] remote.wav 440 Hz: bin=-76.4 dB, neighbors=-76.1 dB, ratio=-0.3 dB => absent
[fft] remote.wav 1000 Hz: bin=-32.1 dB, neighbors=-78.9 dB, ratio=+46.8 dB => PRESENT   (separate --play-tone 1000 process)
```

Detector control: a separate process played 440 Hz while the spike captured with no self-tone. The result was `remote.wav 440 Hz ratio=+33.0 dB => PRESENT`.
So the detector does see 440 Hz when another process plays it. The absence under `--tone` therefore comes from the
process-tree exclusion, not from a blind detector.

## Scenario matrix

| # | Scenario | Result | Evidence / repro |
|---|---|---|---|
| 1 | `--tone` + browser media playing | **PASS** | 15 s run (`acs-row1`). `events.log` shows `active render session pid=147272 process=chrome peak=0.085` (browser media playing). `remote.wav` overall RMS is −32.8 dBFS (browser audio captured). 440 Hz: bin −83.2 dB vs neighbors −84.9 dB, ratio **+1.6 dB => absent**. remoteFrames 735,840 / ~743,746 expected (98.9 %; the gap is the 0.4 s start-up), 0 discontinuities, 0 errors. The browser was Chrome with whatever the user had playing, not YouTube specifically; the capture path is the same. |
| 2 | Speak into mic while media plays on speakers | **OPERATOR** | The mic channel works: 16 kHz HFP headset mic, about 16,000 samples/s, RMS about −38 dBFS ambient, 0 errors. No human voice was available to test. Acoustic echo could not be measured because output went to closed-back headphones: the 440 Hz self-tone was absent from `mic.wav` (ratio −3.2 dB). **Repro:** set default output to the monitor/speakers (`LG ULTRAGEAR`), keep a mic as default capture, then run `--play-tone 1000 --seconds 40` in a separate window and `dotnet run ... -- --seconds 30 --out $env:TEMP\acs-row2` while speaking for the middle 10 s. Pass: `mic.wav` RMS rises by ≥15 dB during speech. Record the echo level from the `[fft] mic.wav 1000 Hz` line (ratio > +20 dB means audible echo, which motivates AEC in plan 016). |
| 3 | Change default output device mid-run | **OPERATOR** | Not automated: changing the system default endpoint is a user setting, and Windows has no public API for it. The code path is ready. Every `OnDefaultDeviceChanged` is logged. Capture-loop `COMException`s are logged with HRESULT and trigger release + re-activation (`re-activating (#n)`). A 2 s event stall logs `no capture event for 2 s`. **Repro:** start Chrome media, run `dotnet run ... -- --seconds 90 --tone --out $env:TEMP\acs-row3`, then at about 20 s switch Settings > Sound > Output from `Headphones (WH-1000XM3)` to `LG ULTRAGEAR`, and at about 50 s switch back. Pass: `[rms] remote` sample counts stay about 48,000/s and RMS stays above −60 dBFS after each switch (or an error line followed by `re-activating` and resumed samples). The 440 Hz ratio must stay < +20 dB. |
| 4 | Bluetooth headset A2DP → HFP | **OPERATOR** (partial evidence PASS) | Every automated run on this machine already ran with A2DP render (`Headphones`, 44.1 kHz) and the HFP mic (`Headset`, 16 kHz) of the same WH-1000XM3 open at the same time. Opening the HFP mic moves the headset into hands-free mode. Both channels still delivered full rate (remote about 48,000 frames/s, mic about 16,000 samples/s). No device notifications fired and there were no remote errors or discontinuities. **Not exercised:** a mid-run switch triggered by another app. **Repro:** connect the WH-1000XM3 and set the default capture to a *non-BT* mic (e.g. `Steam Streaming Microphone` or a USB mic) so the run starts in A2DP. Run `... -- --seconds 120 --out $env:TEMP\acs-row4` with media playing. At about 30 s start a call in Teams/Discord using the headset mic; end it at about 80 s. Pass: no gap > 1 s in either channel's `[rms]` sample counts, and log any `OnDeviceStateChanged`/`OnDefaultDeviceChanged` lines. |
| 5 | Unplug the default mic mid-run | **OPERATOR** | The code path is ready: `RecordingStopped` with an exception logs the HRESULT and re-opens on the current default (5 attempts, linear backoff). `OnDefaultDeviceChanged(Capture, Console)` also triggers a re-open. A new `mic.N.wav` is written if the rate changes. **Repro:** make a USB mic or headset the default capture, run `... -- --seconds 60 --out $env:TEMP\acs-row5`, and unplug it at about 20 s (for the BT headset: power it off). Pass: an `[mic] RecordingStopped with error HRESULT=0x...` and/or `OnDeviceStateChanged ... state=Unplugged/NotPresent` line, then `[mic] open (default capture changed|device error) device="<new default>"` and `capture started`, with `[rms] mic` sample counts resuming. Record the HRESULT (expected `0x88890004 AUDCLNT_E_DEVICE_INVALIDATED`). |
| 6 | Long run (30 min target) | **PASS (3 min) / OPERATOR (30 min)** | 180 s run (`acs-row6`) with Chrome media playing and no self-tone. Working set: start 30.1 MB, t=60 s 45.0 MB, t=120 s 47.6 MB, end 47.5 MB. It plateaued after warm-up (managed heap 3–7 MB, oscillating with GC, not growing). Remote: 8,598,720 frames for 180.34 s (99.3 %), 0 `DATA_DISCONTINUITY`, 0 silent packets, 0 errors, 0 re-activations. Mic: 2,871,360 samples (16 kHz), 0 errors. One 1 s interval (t≈71 s) had 35,040 remote frames; its neighbors had 49–54 k. About 0.8 s of frames were missing in total beyond the 0.4 s start-up, clustered at t≈69–73 s, where Chrome's RMS also stepped from −33 to −44 dBFS (track/stream change). Reading: when the source app's stream pauses, process loopback delivers *no* frames instead of silence, and it sets no discontinuity flag. Plan 015 must timestamp packets (QPC from `GetBuffer`) and zero-fill gaps to keep the remote channel aligned with the mic. The 30-minute run was not done to avoid holding the user's BT headset in HFP for 30 min. **Repro:** `dotnet run ... -- --seconds 1800 --out $env:TEMPcs-row6-30m` with media playing. Pass: `[mem] end` working set within about 10 MB of the t=120 s value, `discontinuities=0 errors=0`, and the count of `[rms]` lines with remote < 38,400 samples (outside source pauses) about 0. |
| 7 | Mic privacy toggle off | **OPERATOR** | Not toggled: changing the user's privacy settings is out of bounds for an automated run. The spike logs the consent registry (`[privacy] microphone consent: HKLM=… HKCU=… HKCU\NonPackaged(desktop apps)=…`) at startup. Production can use that as a pre-flight readiness hint without opening the device. **Repro:** Settings > Privacy & security > Microphone, turn off "Let desktop apps access your microphone", run `... -- --seconds 5 --out $env:TEMP\acs-row7`, then turn it back on. Record the `[mic] open (initial) attempt 1 failed HRESULT=0x........` line (expected `0x80070005 E_ACCESSDENIED`; some builds instead deliver silent buffers, so also check `[rms] mic` ≈ −200 dBFS) and the `[privacy]` line showing `NonPackaged=Deny`. Also confirm the remote channel is unaffected (loopback is not covered by mic consent). |

## Observations

- **Activation works as documented on 26100.** It needs an MTA thread and a completion handler implementing
  `IActivateAudioInterfaceCompletionHandler` + `IAgileObject`; the blob is a `PROPVARIANT{VT_BLOB}` wrapping
  `AUDIOCLIENT_ACTIVATION_PARAMS`. Activation took about 50–80 ms. `GetMixFormat` is not used; an explicit
  48 kHz float32 stereo format with `LOOPBACK | EVENTCALLBACK | AUTOCONVERTPCM | SRC_DEFAULT_QUALITY` was accepted
  (`bufferFrames=480`, i.e. 10 ms packets).
- **The stream is not guaranteed continuous.** While another app was rendering steadily, remote delivered exactly about 48,000 frames/s, with no
  `DATA_DISCONTINUITY` or `SILENT` flags in any run. The 3-minute run suggests frames stop when the
  source pauses (about 0.8 s shortfall at a Chrome stream change, with no discontinuity flag), and the stream with *no*
  renderer at all was not observed. Production must not assume a continuous clock: timestamp packets (QPC) and zero-fill
  gaps when aligning the two channels.
- **The render mix rate (44.1 kHz) differs from the requested 48 kHz.** `AUTOCONVERTPCM` resamples in the engine with no
  client work, so we can standardize on one remote format regardless of the endpoint.
- **A Bluetooth headset mic forces HFP: 16 kHz mono and degraded playback quality for the user.** This is inherent to
  BT Classic and matches macOS behavior. Settings should offer to prefer a non-BT mic.
- **NAudio 3.x differs from older samples and the plan's assumptions:**
  - `WasapiCapture` is `[Obsolete]` in favor of `WasapiRecorderBuilder` / `WasapiRecorder`. The spike suppresses CS0618
    to follow the plan.
  - `IMMNotificationClient` is now internal. Use `MMDeviceEnumerator.CreateNotificationClient(false)` and its events.
  - NAudio 3.3 has first-class process loopback (`WasapiRecorderBuilder.WithProcessLoopback(pid,
    ProcessLoopbackMode.ExcludeTargetProcessTree)`, `AudioClient.ActivateProcessLoopbackAsync`) and
    `WithEchoCancellationReferenceEndpoint(...)` (Windows AEC, relevant to plan 016). Plan 015 can choose between the
    hand-rolled CsWin32 path proven here (full control of HRESULTs and the loop) and NAudio's wrapper (less code).
    Both use the same OS API.
  - Sample providers are span-based (`ISampleProvider.Read(Span<float>)`).
- The CsWin32 0.3.371 bindings for these APIs are classic `[ComImport]` interfaces, and `PROPVARIANT` is blittable, so the
  generated `PInvoke.ActivateAudioInterfaceAsync` overload is usable as-is. `IMMDeviceEnumerator`/`IMMNotificationClient`
  are generated (listed in `NativeMethods.txt` per the plan) but unused, because NAudio covers them.

## Go/no-go

**Verdict: GO for WASAPI process loopback (EXCLUDE_TARGET_PROCESS_TREE on our own PID) as Cue's remote channel.**
Activation succeeds, browser/app audio is captured at full rate, and Cue's own output is excluded: 440 Hz self-tone ratio
−0.3 to +1.6 dB against +33 to +47 dB for the same detector on another process's tone. The decision is conditional on the OPERATOR rows: if
row 3 or 4 fails outright (no re-activation recovers), revisit before plan 015.

**Re-activation strategy for rows 3–5 (plan 015):**
- Remote: treat any `COMException` from `GetNextPacketSize/GetBuffer/ReleaseBuffer` as fatal for the client. Stop,
  release, and re-activate a new process-loopback client with backoff (200 ms, then 250 ms × attempt, max 5, then surface
  an error state). Add a watchdog: no capture event for > 2 s while any other render session is active means re-activate.
  Process loopback is a virtual device and not bound to an endpoint, so a default-output change should not require
  re-activation. Do not tear it down on `OnDefaultDeviceChanged(Render)`; only log it, pending row 3 evidence.
- Mic: re-open on `OnDefaultDeviceChanged(Capture, Console)` (debounced about 300 ms, off the notification thread) and on
  `RecordingStopped` with an exception. Re-resolve the default endpoint each time. Expect the native rate to change across
  devices (16 kHz BT HFP vs 44.1/48 kHz wired/USB): resample to the pipeline rate instead of assuming a fixed rate.
- Never do audio work on the `IMMNotificationClient` thread. It holds an audio-service lock; hop to the thread pool.

**Format to standardize on:**
- Remote: request float32, 48 kHz, 2 ch with `AUTOCONVERTPCM | SRC_DEFAULT_QUALITY`, then downmix to mono in the loop.
- Mic: shared-mode mix format (whatever the device gives), downmixed to mono float32.
- Pipeline: float32 mono per channel, resampled once at the boundary to the STT engine's rate (plan 004 decides;
  16 kHz is the common denominator and avoids upsampling BT HFP audio).

**HRESULTs production must handle:**

| HRESULT | Name | Where | Handling |
|---|---|---|---|
| `0x88890004` | `AUDCLNT_E_DEVICE_INVALIDATED` | mic (unplug, default switch); remote loop | re-open / re-activate |
| `0x88890026` | `AUDCLNT_E_RESOURCES_INVALIDATED` | either loop | re-open / re-activate |
| `0x88890010` | `AUDCLNT_E_SERVICE_NOT_RUNNING` | activation / init | readiness error: "Windows Audio service not running", retry later |
| `0x80070005` | `E_ACCESSDENIED` | mic open with privacy off (row 7, expected) | readiness hint: open Settings > Privacy > Microphone |
| `0x88890008` | `AUDCLNT_E_UNSUPPORTED_FORMAT` | remote `Initialize` if AUTOCONVERTPCM is dropped | keep AUTOCONVERTPCM; fall back to 44.1 kHz |
| `0x80004001` / `0x80070057` | `E_NOTIMPL` / `E_INVALIDARG` | `ActivateAudioInterfaceAsync` on pre-19041 or non-MTA | require build ≥ 19041; activate from MTA |
| `0x80070490` | `E_NOTFOUND` | mic open with no capture endpoint | "no microphone" readiness state; retry on `OnDeviceAdded` |
