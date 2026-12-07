# Plan 020: Implement on-device transcription with sherpa-onnx, including model download and vocabulary hotwords

> **Executor instructions**: Follow this plan step by step. Run every
> verification command and confirm the expected result before moving to the
> next step. If anything in the "STOP conditions" section occurs, stop and
> report — do not improvise. When done, update the status row for this plan
> in `plans/README.md` — unless a reviewer dispatched you and told you they
> maintain the index.
>
> **Drift check (run first)**: `git diff --stat ed90b84..HEAD -- Sources/CueCore/Transcription/AppleSpeechEngine.swift Sources/CueCore/Transcription/TranscriptionEngine.swift`
> If any listed file changed since this plan was written, compare the
> "Current state" facts against the live code before proceeding; on a
> mismatch, treat it as a STOP condition.

## Status

- **Priority**: P1
- **Effort**: M
- **Risk**: MED
- **Depends on**: plans/005-spike-speech-to-text.md, plans/015-audio-contracts-and-windows-capture.md
- **Category**: migration
- **Planned at**: commit `ed90b84`, 2026-12-06

## Carry-over from plan 015 (binding)

- Implement `Cue.Core.Transcription.ITranscriptionEngine` (`StartChannelAsync(AudioChannel, ChannelReader<AudioFrame>, Action<TranscriptionUpdate>, CancellationToken)`, `UpdateVocabularyAsync` (default no-op), `StopAllAsync`).
- Capture does not resample. Each `AudioFrame` carries its own `SampleRate`: remote is always 48000, and the mic runs at the device rate, which can change mid-stream after a re-open. Resample to 16 kHz once at the engine boundary, and handle a rate change between frames.
- Remote frames include zero-filled stretches when nothing renders. Treat them as silence, not as a capture failure.

## Why this matters

Without transcription there is nothing for the coach to react to. macOS uses the built-in `SpeechAnalyzer`;
on Windows Cue must ship its own engine. This plan implements the engine chosen in the plan-005 spike behind
the `ITranscriptionEngine` contract, with a verified first-run model download, two concurrent channels, and
live vocabulary biasing (names from the calendar, memory, and settings).

## Spike 005 decisions (binding)

Source: `windows/spikes/SttSpike/FINDINGS.md` (spike run 2026-12-06, CPU i7-5820K under ~40% background load,
so absolute RTF/latency are pessimistic). Everything you need is copied below; read FINDINGS only for background.
Section names in parentheses refer to FINDINGS headings.

**Runtime package** ("GPU providers"): NuGet `org.k2fsa.sherpa.onnx` **2.0.3** (Apache-2.0). It pulls
`org.k2fsa.sherpa.onnx.runtime.win-x64` 2.0.3 (`sherpa-onnx-c-api.dll` + `onnxruntime.dll` 1.28.2). This build is
**CPU-only**: `Provider = "cuda"` / `"directml"` silently fall back to CPU. Use `Provider = "cpu"`. **No GPU work in
this plan** — CPU is far below real time (worst two-channel RTF 0.27).

**Default engine** ("Recommendation"): streaming Zipformer `sherpa-onnx-streaming-zipformer-en-2023-06-21`, int8,
with hotwords. Model id `zipformer-en-2023-06-21`. License Apache-2.0 (k2-fsa/icefall). Download **only** these four
files (not the 506,956,414-byte release archive, which also carries fp32 weights and test wavs) and pin them by hash:

| File | Bytes | SHA-256 |
|---|---|---|
| `encoder-epoch-99-avg-1.int8.onnx` | 187,823,992 | `32c98281c7bd8b63e3e142d007251b37f120572e8fdea9a4f5a79ce22b10ec4f` |
| `decoder-epoch-99-avg-1.int8.onnx` | 539,246 | `093e23c90869898f761f60aa3363f96d43b9c6e5c06a57860c3a5b3407ab8320` |
| `joiner-epoch-99-avg-1.int8.onnx` | 259,335 | `831477d390e59a61f1b6a6f763b9903e6c6366ff6034f1ddba613be82637122f` |
| `tokens.txt` | 5,048 | `49e3c2646595fd907228b3c6787069658f67b17377c60aeb8619c4551b2316fb` |

- Source: the release archive is `https://github.com/k2-fsa/sherpa-onnx/releases/download/asr-models/sherpa-onnx-streaming-zipformer-en-2023-06-21.tar.bz2`
  (SHA-256 `455f40e556aa2b20ac9d3bffd603b58002075c1193b4070938540c11efe0a4da`, computed; none published). GitHub
  releases only host the archive, so per-file URLs must come from the k2-fsa Hugging Face mirror of the same model
  (`https://huggingface.co/<repo>/resolve/<revision>/<file>`). Resolve the repo once, download each file, and
  confirm the bytes and SHA-256 equal the table before writing it into the manifest. Pin a commit revision, not `main`.
- Measured (2 ch, real-time pace): ~6% CPU of 12 logical cores, ~325 MB peak RAM, final latency p50 1.35 s / p95 2.00 s,
  WER 7.6% on TTS calls / 2.1% LibriSpeech, name recall 27/43 with hotwords (18/43 without).

**Optional "high accuracy" download** ("Recommendation"): two-pass. Zipformer 2023-06-21 still produces the volatile
partials; each Silero VAD segment is re-decoded offline by NVIDIA Parakeet TDT 0.6B v2 int8 for the final. Model ids
`parakeet-tdt-0.6b-v2-int8` and `silero-vad`. The default model is a prerequisite.

| File | Bytes | SHA-256 |
|---|---|---|
| Parakeet `encoder.int8.onnx` | 652,282,309 | `92a10bd9c23936ea0566c29f963bc57c2a5df4261b6a8921c39abea66557ca8b` |
| Parakeet `decoder.int8.onnx` | 7,257,753 | `4d097bae3bac5c96018d5293ba39f1b657296102b142affda40378f38b020f41` |
| Parakeet `joiner.int8.onnx` | 1,739,080 | `77a29f3e5ac7d37074e0af465391b80f314015d5b97f0f90c6c7767f1d56f428` |
| Parakeet `tokens.txt` | 9,384 | `ec182b70dd42113aff6c5372c75cac58c952443eb22322f57bbd7f53977d497d` |
| `silero_vad.onnx` | 643,854 | `9e2449e1087496d8d4caba907f23e0bd3f78d91fa552479bb9c23ac09cbb1fd6` |

- Parakeet archive: `https://github.com/k2-fsa/sherpa-onnx/releases/download/asr-models/sherpa-onnx-nemo-parakeet-tdt-0.6b-v2-int8.tar.bz2`,
  482,440,461 bytes, SHA-256 `6fc4426b54aa549a0019b8a75b8dea59164e71790a37ac56a045ad57f915f714` (matches published).
  Per-file URLs: same Hugging Face rule as above. License CC-BY-4.0 (`https://huggingface.co/nvidia/parakeet-tdt-0.6b-v2`):
  commercial use allowed, attribution required, no share-alike.
- Silero VAD is a single release asset, so it can be fetched directly:
  `https://github.com/k2-fsa/sherpa-onnx/releases/download/asr-models/silero_vad.onnx` (SHA-256 matches published). License MIT.
- Measured: two-channel RTF 0.271, ~9.2% CPU, ~1.25 GB peak RAM, final latency p50 1.42 s / p95 2.66 s,
  WER 3.1% TTS / 2.0% LibriSpeech, name recall 25/43 **without** biasing; most robust on noisy/phone-band audio.
- Hotwords do **not** apply to Parakeet finals (TDT biasing untested in sherpa-onnx); they still bias the partials.
- Parakeet loads in **8–12 s cold**: load models at app start (or before a meeting), never on call detection.

**Low-end fallback** ("Recommendation", "Fallback"): `sherpa-onnx-streaming-zipformer-en-20M-2023-02-17` int8 ("zip20m",
43 MB, Apache-2.0) runs on the same code path. It is a last resort (14.4% TTS WER; LibriSpeech-only training; over-biasing
doubled its LibriSpeech WER). FINDINGS pins only its archive hash (`9c559283e8498d3fe95913c79ca1cb454bb26281ac2b102b41306c7d752765d9`,
127,887,156 bytes), not per-file hashes, so it is **not** a manifest entry in this plan. Instead, keep the model
directory configurable so a manually provisioned folder can be used.

**Recognizer settings** (spike `Engines.cs`, "Observations → Latency"):
- Online (Zipformer): `NumThreads = 2`, `EnableEndpoint = 1`, `Rule1MinTrailingSilence = 2.4f`,
  `Rule2MinTrailingSilence = 0.8f` (finals come from rule 2), `Rule3MinUtteranceLength = 20f`. With hotwords:
  `DecodingMethod = "modified_beam_search"`, `MaxActivePaths = 4`; without: `"greedy_search"`.
- VAD (two-pass only): `Threshold = 0.5f`, `MinSilenceDuration = 0.5f`, `MinSpeechDuration = 0.25f`,
  `MaxSpeechDuration = 20f`, `WindowSize = 512`, `SampleRate = 16000`, `NumThreads = 1`, buffer 60 s; pad each segment
  with 0.1 s (1,600 samples) of silence on both sides before the offline decode.
- Offline (Parakeet): `NumThreads = 2`, `DecodingMethod = "greedy_search"`.
- One loaded recognizer (model) is shared by both channels; each channel owns its own stream. This is the shape the
  spike measured.

**Hotwords** ("Observations → Hotwords API constraints"):
- The models ship no `bpe.vocab`, so plain-text hotwords cannot be encoded by sherpa-onnx. Pre-tokenize each term into
  `tokens.txt` pieces with a greedy longest match and write lines such as `▁PRI YA ▁RA MAN :2.0`. Zipformer 2023-06-21
  uses **uppercase** pieces (detect with `tokens.txt` containing `▁THE`). Reference: `windows/spikes/SttSpike/Hotwords.cs`.
- The C# wrapper only exposes hotwords per recognizer (`OnlineRecognizerConfig.HotwordsFile`). For live updates,
  P/Invoke the C API `SherpaOnnxCreateOnlineStreamWithHotwords` (in `sherpa-onnx-c-api.dll`) to create a new stream
  with the new list; if that cannot be made to work, recreate the stream at the next utterance boundary (endpoint).
  Never reload the model and never drop audio.
- Score: default **2.0** (what was measured), allowed range 1.5–2.0. Cap the list size: over-biasing with a 36-name
  list doubled zip20m's LibriSpeech WER; zip0621 tolerated it (TTS WER 7.0% → 7.6%). The spike used oracle name lists;
  production lists (calendar, memory, settings) will be noisier.

**Excluded models** ("Licenses flagged for the operator"): do not use or substitute these.
- Kroko (`sherpa-onnx-streaming-zipformer-en-kroko-2025-08-06`): license not clearly permissive (CC-BY-SA community
  terms, separate commercial OEM license, placeholder HF metadata), despite 4.8% TTS WER. Revisit only with a commercial license.
- Nemotron 3.5 ASR streaming 0.6B: two-channel RTF 0.53 (over the 0.5 budget, ~3.3 cores), 13.2% TTS WER, drops
  utterance onsets after endpoint resets; OpenMDW-1.1 terms not reviewed.

**Pending gate: real-call validation** ("OPERATOR: real-call validation"). All numbers come from synthetic TTS and
LibriSpeech, not real calls. The default stays Zipformer-only **only if**, on the operator's real recordings, real-call
WER ≤ ~2× the two-pass WER **and** name recall ≥ 60% with the call's own names list. Otherwise two-pass becomes the
default and Zipformer-only ships as "lite". Status: **pending operator recordings** (Step 6). Build so that the
default is a single configuration value, not a code path.

**Reusable spike code** (copy patterns, do not reference the spike project; it is not in `Cue.sln`):
- `windows/spikes/SttSpike/Engines.cs` — `ModelSet` (load once, share), `StreamingChannel` (partials/finals on endpoint,
  reset after final, tail padding on finish), `VadOfflineChannel` (VAD segments → offline finals, optional partials).
- `windows/spikes/SttSpike/Hotwords.cs` — token-piece hotword encoder (throws on untokenizable words; production must skip and log instead).
- `windows/spikes/SttSpike/Audio.cs` — WAV I/O and a windowed-sinc resampler. Its `Resample` is whole-buffer, not streaming.
- `windows/spikes/SttSpike/Metrics.cs` — WER, name recall, percentiles (`"a b c"` vs `"a x c"` = 33.3%). Use for the model tests.

## Current state

### Repository facts (apply to every Windows-port plan)

- This repo is `gduplessy/cue-windows`, an unofficial Windows port of the MIT-licensed macOS app `maccman/cue`. The only git remote is `origin` = `https://github.com/gduplessy/cue-windows.git`. Never add `maccman/cue` as a remote you push to.
- The macOS app is Swift 6.2 (SwiftPM): `Sources/CueCore` (logic), `Sources/CueApp` (UI), `Tests/CueCoreTests` (177 Swift Testing `@Test`s). These upstream files are the **behavioral spec** for the port. They must stay byte-for-byte untouched so upstream merges never conflict.
- All Windows code lives under `windows/` (C# / .NET 10, WPF). Layout:
  - `windows/Cue.sln`
  - `windows/src/Cue.Core/` — `net10.0`, pure logic ported 1:1 from `Sources/CueCore`, no Windows APIs
  - `windows/src/Cue.Platform.Windows/` — `net10.0-windows`, Win32/WASAPI/process/OS integration
  - `windows/src/Cue.Speech/` — speech-to-text engine adapters
  - `windows/src/Cue.App/` — WPF app (tray, HUD, settings)
  - `windows/tests/Cue.Core.Tests/` — xUnit port of the Swift tests
  - `windows/tests/Cue.Platform.Tests/` — tests needing real devices; tagged `[Trait("Category","Device")]` and excluded from CI
  - `windows/spikes/` — throwaway Phase-0 console experiments (not in the main solution build)
- Background design doc: `docs/WINDOWS_PORT_PLAN.md` (sections cited as §N). This plan is authoritative for this task if they disagree.

### Porting conventions (Swift → C#)

- **Names stay 1:1** so future upstream diffs port mechanically: Swift type `CallEndStateMachine` → C# `CallEndStateMachine`; members become PascalCase (`selectBestMeeting` → `SelectBestMeeting`, `isFinal` → `IsFinal`). Enum cases → PascalCase enum members. Keep one C# file per Swift file, same base name, in a folder mirroring `Sources/CueCore/<Folder>/`. Namespace `Cue.Core.<Folder>` (e.g. `Cue.Core.Audio`).
- Swift `struct` with value semantics → C# `record struct` or `sealed record` (use `record struct` for small hot-path values, `sealed record` otherwise). Swift `mutating func` on a value type → keep the type a `struct` and mutate in place, or return a new instance — match how the Swift caller uses it.
- Swift `actor` → `sealed class` that serializes access with a private `SemaphoreSlim(1,1)` (async methods) or `lock` (sync methods). Swift `async throws` → `Task<T>` + exceptions. `Sendable` closures → `Action<T>` / `Func<T>`.
- Swift `Codable` → `System.Text.Json` with `JsonSerializerDefaults.Web` (camelCase) so the JSON field names match the Swift ones exactly. Missing keys must decode to the same defaults the Swift `init(from:)` uses — read the Swift decoder for each type, not just the property defaults.
- `Date` → `DateTimeOffset`; `TimeInterval` → `double` seconds (keep units identical to Swift; do not switch to `TimeSpan` in ported logic). Inject time as a parameter wherever Swift does (`at now: Date`) — never call `DateTimeOffset.Now` inside logic Swift receives as a parameter.
- Regex: Swift `NSRegularExpression`/`Regex` → `System.Text.RegularExpressions.Regex` with `RegexOptions.CultureInvariant`; string comparisons use `StringComparison.Ordinal`/`OrdinalIgnoreCase` unless Swift uses locale-aware APIs.
- Every C# file ported from Swift starts with: `// Ported from Sources/CueCore/<path>.swift @ upstream 3c93cab` — the sync process (§7 of the design doc) relies on this header.
- **Tests**: each Swift `@Suite` becomes one xUnit test class in `windows/tests/Cue.Core.Tests/<SameFileName>.cs`. Each `@Test("description") func name()` becomes `[Fact(DisplayName = "description")] public void Name()` (or `async Task`). Port assertions one-for-one (`#expect(a == b)` → `Assert.Equal(b, a)`); do not weaken, merge, or drop assertions. If a Swift test is impossible on Windows (macOS-only API), port it as `[Fact(Skip = "macOS-only: <reason>")]` and add a Windows-equivalent test next to it when the plan says so.

- Engine choice, model files, hashes, provider (CPU only), recognizer/VAD settings and the single-pass default with optional two-pass are fixed in "Spike 005 decisions" above (from `windows/spikes/SttSpike/FINDINGS.md`). They are binding.
- Contract (plan 015, `Cue.Core/Transcription/TranscriptionEngine.cs`): `ITranscriptionEngine { string Name; Task StartChannelAsync(AudioChannel, ChannelReader<AudioFrame>, Action<TranscriptionUpdate>, CancellationToken); Task UpdateVocabularyAsync(IReadOnlyList<string>); Task StopAllAsync(); }`. `TranscriptionUpdate(Channel, Text, IsFinal, Timestamp)`.
- Behavior reference: `Sources/CueCore/Transcription/AppleSpeechEngine.swift` (371) — one analyzer per channel; volatile results replace the previous volatile text for that channel; finals commit; vocabulary updates apply live without restarting audio; `stopAll` finalizes pending text.
- Audio arrives as mono float at the device rate; sherpa-onnx needs 16 kHz — resample (reuse the ported `StreamingLinearResampler` from the AEC if it is exposed; otherwise a windowed-sinc resampler in `Cue.Speech`). The spike's `Audio.Resample` (`windows/spikes/SttSpike/Audio.cs`) is a whole-buffer windowed-sinc; a streaming version must carry filter history across chunks. Feed the recognizer in ~100 ms chunks, as the spike did.

Model management (`Cue.Speech/Models/ModelManager.cs`):
- Models live in `%LOCALAPPDATA%\Cue\models\<model-id>\` by default. The models root is configurable (constructor/options parameter, plus a settings override) so a manually provisioned folder, such as the zip20m fallback, can be used. A JSON manifest in code lists files, URLs (HTTPS, GitHub releases of `k2-fsa/sherpa-onnx` or Hugging Face only), sizes, SHA-256.
- Manifest entries for this plan: `zipformer-en-2023-06-21` (default, 4 files), `parakeet-tdt-0.6b-v2-int8` (4 files) and `silero-vad` (1 file); the last two form the optional high-accuracy download. Values are exactly the tables in "Spike 005 decisions". Total default download ≈ 188.6 MB; high-accuracy adds ≈ 661.9 MB.
- Download with resume (`Range`), verify SHA-256 before atomically renaming the folder into place; report progress via `IProgress<ModelDownloadProgress>`; never execute downloaded content (models are data files only).
- `GetStatus()` → `NotInstalled | Downloading(pct) | Ready | Corrupt` for System Readiness (plan 021).

## Commands you will need

| Purpose | Command (run from repo root) | Expected on success |
|---|---|---|
| SDK present | `dotnet --list-sdks` | a line starting `10.` |
| Build | `dotnet build windows/Cue.sln -c Debug` | `Build succeeded.` with `0 Warning(s)` and `0 Error(s)` |
| Tests | `dotnet test windows/Cue.sln --filter "Category!=Device"` | `Passed!` with `Failed: 0` |
| One test class | `dotnet test windows/tests/Cue.Core.Tests --filter "FullyQualifiedName~<ClassName>"` | `Failed: 0` |
| Format check | `dotnet format windows/Cue.sln --verify-no-changes` | exit code 0 |
| Upstream untouched | `git diff --stat main -- Sources Tests Package.swift scripts Resources .github/workflows/ci.yml .github/workflows/release.yml LICENSE` | empty output |


## Scope

**In scope**: `windows/src/Cue.Speech/**`, `windows/tests/Cue.Platform.Tests/Speech/**` (device/model tests), `windows/tests/Cue.Core.Tests/` only for pure helpers if any, `windows/Directory.Packages.props` (add `org.k2fsa.sherpa.onnx` `2.0.3`), `windows/THIRD_PARTY_NOTICES.md` (entries listed in Step 5), `windows/UPSTREAM_SYNC.md` (`AppleSpeechEngine.swift` → `REPLACED`).
**Out of scope**: UI for download progress and the high-accuracy toggle (plan 021), orchestrator changes, upstream files, GPU providers (DirectML/CUDA), the spike project `windows/spikes/SttSpike/**` (read-only reference), excluded models (Kroko, Nemotron).

## Git workflow

- Branch from `windows-port-plan` (it holds `plans/` and `windows/`; `main` does not until PR #1 merges, after which branch from `main`): `git fetch origin && git switch -c win/020-speech-engine-sherpa-onnx origin/windows-port-plan`.
- Conventional commits, matching repo history (e.g. `fix(calendar): add Hardened Runtime calendars entitlement…`). Use scope `win-<area>`, e.g. `feat(win-core): port CallEndStateMachine`.
- Commit per step or logical unit. Do NOT push or open a PR unless the operator told you to; if told to push, push only to `origin` (the fork).


## Steps

### Step 1: `ModelManager` with manifest, resumable download, SHA-256 verification
Manifest entries and per-file sizes/SHA-256 exactly as in "Spike 005 decisions" (`zipformer-en-2023-06-21`,
`parakeet-tdt-0.6b-v2-int8`, `silero-vad`). Before committing the manifest, resolve the Hugging Face per-file URLs
(pinned revision) and confirm each downloaded file's byte count and SHA-256 equal the table; GitHub release URL for
`silero_vad.onnx`. Verify size first (cheap), then SHA-256, then atomically move into place. Models root is
configurable (default `%LOCALAPPDATA%\Cue\models`). `GetStatus(modelId)` per entry, so plan 021 can show the default
and the high-accuracy download separately. Add `windows/Directory.Packages.props` entry `org.k2fsa.sherpa.onnx` `2.0.3`.
**Verify**: unit tests with a local `HttpListener` serving a small file: success, resume after interruption, hash mismatch → `Corrupt` and partial files deleted, size mismatch → `Corrupt`. A unit test asserts every manifest entry's SHA-256 is 64 lowercase hex chars and matches the values in this plan (guards copy errors).
### Step 2: `SherpaTranscriptionEngine`
Load once, share across channels (pattern: `ModelSet` in `windows/spikes/SttSpike/Engines.cs`). Expose an explicit
`LoadAsync` (or equivalent warm-up) that the app calls at start-up, so call detection never waits on a load
(Parakeet is 8–12 s cold). Use the recognizer and VAD settings from "Spike 005 decisions" verbatim, `Provider = "cpu"`.
Mode is one configuration value: `Default` (Zipformer partials + endpoint finals) or `HighAccuracy` (two-pass).
Per channel: a dedicated stream and a long-running task reading the `ChannelReader`, resampling to 16 kHz and feeding
~100 ms chunks.
- `Default` (pattern: `StreamingChannel`): partials → `IsFinal=false` (only when text changes); on `IsEndpoint`, emit
  non-empty text as `IsFinal=true` and `Reset` the stream. On `StopAllAsync`: feed 0.6 s of silence, `InputFinished`,
  emit the pending text as final.
- `HighAccuracy` (pattern: `VadOfflineChannel`): Zipformer partials only (its endpoint text is emitted as
  `IsFinal=false`, never final); each Silero VAD segment, padded 0.1 s each side, is decoded by Parakeet and emitted as
  the final. On `StopAllAsync`: `Flush` the VAD and decode the remainder. If the Parakeet files are not `Ready`, fall
  back to `Default` and log it; never block transcription on the optional download.
**Verify**: build → `0 Error(s)`.
### Step 3: Vocabulary hotwords
`UpdateVocabularyAsync` rebuilds the hotword list (cap 200 terms, the same cap/dedupe as `VocabularyHelper` from plan
007), pre-tokenizes each term against the loaded model's `tokens.txt` (greedy longest match, uppercase pieces when
`tokens.txt` contains `▁THE`; port `windows/spikes/SttSpike/Hotwords.cs`, but skip and log untokenizable terms instead
of throwing), and writes lines `<pieces> :<score>` with score 2.0 (configurable, clamp to 1.5–2.0). When the list is
non-empty the online recognizer must use `modified_beam_search` with `MaxActivePaths = 4`.
Apply live: P/Invoke `SherpaOnnxCreateOnlineStreamWithHotwords` from `sherpa-onnx-c-api.dll` to create each channel's
next stream with the new list, swapping it in at the next endpoint (after the final is emitted). If the P/Invoke cannot
be made to work with the 2.0.3 managed wrapper's handles, fall back to recreating the recognizer stream at the next
utterance boundary. Never reload the model and never drop audio. Hotwords do not affect Parakeet finals in
`HighAccuracy` mode; that is expected.
**Verify**: model test (below) shows a rare name recognized only after adding it.
### Step 4: Model tests (`[Trait("Category","Device")]`, require the downloaded model)
Use the WER/name-recall code from `windows/spikes/SttSpike/Metrics.cs` (copy into the test project).
- `TranscribesSampleWav`: a committed 10 s 16 kHz WAV of clear speech (record one yourself or generate with Windows TTS `System.Speech` and commit it under `windows/tests/Cue.Platform.Tests/Speech/assets/`) → final text WER < 15% against its known script.
- `TwoChannelsRunConcurrently`: both channels produce finals; RTF < 0.5 on the dev machine (spike measured 0.144–0.193 for `Default`, 0.271 for `HighAccuracy`).
- `PartialsPrecedeFinals`: for one utterance, at least one `IsFinal=false` update arrives before its `IsFinal=true`, in both modes.
- `HotwordImprovesNameRecall`: a rare name is missed without hotwords and recognized after `UpdateVocabularyAsync` adds it, without restarting the channel.
- `HighAccuracyTranscribesSampleWav` (skipped with a clear reason when the Parakeet files are not installed): same WAV, WER ≤ the `Default` result.
**Verify**: `dotnet test windows/tests/Cue.Platform.Tests --filter "Category=Device&FullyQualifiedName~Speech"` → 0 failed.
### Step 5: Third-party notices and upstream sync
Add to `windows/THIRD_PARTY_NOTICES.md` ("License obligations" in FINDINGS):
- sherpa-onnx (Apache-2.0, `https://github.com/k2-fsa/sherpa-onnx`): license text plus any NOTICE contents; keep copyright headers.
- onnxruntime (MIT, bundled in the NuGet runtime package): copyright and permission notice.
- Zipformer en 2023-06-21 weights (Apache-2.0, k2-fsa/icefall): license and attribution.
- NVIDIA Parakeet TDT 0.6B v2 (CC-BY-4.0): title, NVIDIA as author, link to `https://huggingface.co/nvidia/parakeet-tdt-0.6b-v2` and to the CC-BY-4.0 license, and the change notice "converted to ONNX and int8-quantized by k2-fsa/sherpa-onnx".
- Silero VAD (MIT, `https://github.com/snakers4/silero-vad`): copyright and permission notice.
- Not needed: LibriSpeech (spike test data only, not shipped).
Set `AppleSpeechEngine.swift` → `REPLACED` in `windows/UPSTREAM_SYNC.md`.
**Verify**: `Select-String windows/THIRD_PARTY_NOTICES.md -Pattern "sherpa-onnx","onnxruntime","icefall","Parakeet","Silero"` → at least one match per pattern.
### Step 6: Real-call validation gate (pending operator recordings)
Do not block merging Steps 1–5 on this step. If the operator has provided recordings (FINDINGS "OPERATOR: real-call
validation": 3 calls ≥ 5 min, `mic.wav`/`remote.wav`, hand-checked transcripts, names lists, under
`%LOCALAPPDATA%\CueSpike\testset-real\`, never committed), run both modes with the spike harness commands listed
there, and apply the rule: keep `Default` if real-call WER ≤ ~2× the `HighAccuracy` WER **and** name recall ≥ 60%
with the call's own names list. Otherwise report; switching the default to `HighAccuracy` (with Zipformer-only as
"lite") is a one-value configuration change that the owner approves.
**Verify**: the result (or "pending operator recordings") is recorded in this plan's `plans/README.md` status note.

## Test plan

ModelManager unit tests incl. manifest-hash guard (CI), 5 device/model tests (local), real-call gate (operator, Step 6).

## Done criteria

- [ ] `dotnet build windows/Cue.sln -c Debug` → `0 Warning(s)`, `0 Error(s)`
- [ ] `dotnet test windows/Cue.sln --filter "Category!=Device"` → `Failed: 0`
- [ ] `dotnet format windows/Cue.sln --verify-no-changes` exits 0
- [ ] Upstream untouched: `git diff --stat main -- Sources Tests Package.swift scripts Resources .github/workflows/ci.yml .github/workflows/release.yml LICENSE` prints nothing
- [ ] `plans/README.md` status row for this plan updated
- [ ] `windows/THIRD_PARTY_NOTICES.md` lists sherpa-onnx, onnxruntime, Zipformer weights, Parakeet (CC-BY-4.0 attribution with change notice) and Silero VAD
- [ ] No model binaries committed (`git ls-files | Select-String "\.onnx$"` → nothing)
- [ ] Manifest sizes and SHA-256 equal the tables in "Spike 005 decisions"; `org.k2fsa.sherpa.onnx` pinned to `2.0.3`
- [ ] Models load at app start via the explicit load call; mode (`Default`/`HighAccuracy`) and models root are configuration values
- [ ] Real-call gate result recorded, or marked "pending operator recordings"

## STOP conditions

- The drift check shows an in-scope upstream Swift file changed and the facts in "Current state" no longer match.
- A verification step fails twice after a reasonable fix attempt.
- The work appears to require editing anything outside `windows/` and `plans/README.md` (upstream Swift sources are read-only).
- The FINDINGS model URL or hash no longer matches what is downloadable, or no HTTPS per-file source (GitHub release / Hugging Face) serves bytes matching the pinned SHA-256 — report; do not substitute a different model or re-pin a new hash silently.
- The sherpa-onnx NuGet package lacks a native binary for `win-arm64` — record it and continue with x64; plan 024 decides ARM64.
- Neither live-hotword path (P/Invoke `SherpaOnnxCreateOnlineStreamWithHotwords`, or stream recreation at an endpoint) works without reloading the model or dropping audio.
- You find yourself adding GPU providers (DirectML/CUDA builds) or a model not listed in "Spike 005 decisions" (in particular Kroko or Nemotron).
- Step 6 results fail the acceptance rule — report the numbers; do not flip the default yourself.

## Maintenance notes

- Model upgrades = new manifest entry + new hash; keep old entries for rollback.
- The WER harness from plan 005 should be rerun whenever the model or sherpa-onnx version changes.
- Revisit GPU only if target laptops prove too slow on CPU (FINDINGS "GPU providers"); it would need a non-NuGet `*-cuda` build plus CUDA/cuDNN on the user's machine.
- Adding the zip20m fallback as a downloadable entry requires computing per-file hashes first (FINDINGS pins only its archive).
