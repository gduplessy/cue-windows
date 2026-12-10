# Plan 005 findings: on-device speech-to-text engine and model

Spike date: 2026-12-06. Branch `claude/spike-005-speech-to-text-1a68dd`. Engine stack: sherpa-onnx (NuGet
`org.k2fsa.sherpa.onnx` 2.0.3, Apache-2.0, bundles onnxruntime 1.28.2).

Summary: every candidate keeps two channels well below real time on a 2014-era 6-core CPU (worst two-channel
RTF 0.27). The STOP condition "no candidate RTF < 0.5 with two channels on CPU" is **not** triggered. GPU is
**not** available through the NuGet build (see "GPU providers").

## Environment and caveats

- CPU: Intel i7-5820K (6 cores / 12 threads, Haswell-E, 2014), 32 GB RAM, RTX 3060. Windows 11 Pro 26100, .NET 10.0.404.
- **The machine was shared and busy** during the runs. About 40% background load came from Plex, Jellyfin, a VPN client, Chrome, Defender and sibling spike sessions. RTF and wall-clock latency are therefore pessimistic. Relative ordering is reliable; absolute numbers should improve on an idle machine.
- Each recognizer uses `NumThreads = 2`. Two-channel runs share one loaded model across two streams, which is the intended production shape.
- **Test audio is interim, not real calls.** Spike 002 recordings were not available. See "OPERATOR: real-call validation".
  - **TTS calls**: 3 scripted two-party conversations with 36 proper names in total. The 43 name occurrences come from repeats. They were synthesized with Windows SAPI voices (David, Zira, Mark, plus the Desktop variants), with one voice per speaker and the two parties laid out on separate `mic`/`remote` timelines with natural gaps.
    - `s3-interview` adds pink noise at 12 dB SNR and background babble on the mic channel, and a phone-band filter with soft clipping on the remote channel.
    - Lengths are 133–177 s per channel, shorter than the 5 min the plan asks for.
    - SAPI speech is cleaner and more regular than people, so WER here is optimistic in absolute terms but discriminates name handling well.
  - **LibriSpeech test-clean**: 3 speakers (1089, 2961, 61), each about 5 min of concatenated read speech with 1 s gaps. It provides a public, reproducible WER anchor. It has no names list.
- Metric definitions (code in `Metrics.cs` / `Runner.cs`):
  - **WER**: Levenshtein distance over normalized words (lowercase, punctuation stripped, hyphens become spaces), computed over the concatenated finals. Aggregates are Σ errors / Σ reference words. Self-test: `"a b c"` vs `"a x c"` = 33.3%.
  - **Name recall**: Σ min(hyp count, ref count) per name phrase / Σ ref count.
  - **RTF**: wall time / audio time. "1 ch" is one channel as fast as possible over all 9 files. "2 ch" means mic and remote decoded concurrently as fast as possible, divided by the length of the longer channel.
  - **Final latency**: for each reference utterance end `Te`, the delay to the first final emitted after audio up to `Te` was fed. The table uses wall-clock delay from the 2-channel **real-time-paced** runs, so it includes compute time and contention.
  - **CPU %**: process CPU time / wall time / 12 logical cores, during the 2-channel real-time runs.
  - **Size**: on-disk size of the model files actually loaded (int8 where available), plus the Silero VAD where used.
  - **Peak RAM**: peak working set of the whole process.

## Metrics table (CPU, `results/cpu-main.jsonl`, `results/cpu-nemotron.jsonl`)

| Candidate | Size (MB) | Peak RAM 1ch / 2ch (MB) | RTF 1ch | RTF 2ch | CPU % (2ch real-time, of 12 logical) | Final latency p50 / p95 (s, 2ch real-time) | WER TTS calls | WER LibriSpeech | Name recall (TTS) |
|---|---|---|---|---|---|---|---|---|---|
| zip20m | 43 | 156 / 168 | 0.100 | 0.081 | 4.7 | 1.37 / 1.74 | 14.4% | 3.4% | 7/43 |
| zip20m-hw | 43 | 157 / 168 | 0.069 | 0.071 | 4.8 | 1.32 / 1.65 | 14.9% | 7.1% | 18/43 |
| kroko | 68 | 232 / 257 | 0.069 | 0.080 | 2.5 | 2.02 / 2.90 | 5.0% | 5.2% | 22/43 |
| kroko-hw | 68 | 232 / 258 | 0.083 | 0.100 | 3.0 | 2.20 / 2.99 | 4.8% | 4.1% | 24/43 |
| zip0621 | 181 | 310 / 325 | 0.159 | 0.193 | 6.3 | 1.35 / 2.24 | 7.0% | 2.1% | 18/43 |
| zip0621-hw | 181 | 311 / 325 | 0.127 | 0.144 | 6.0 | 1.35 / 2.00 | 7.6% | 2.1% | 27/43 |
| parakeet | 631 | 1040 / 1026 | 0.119 | 0.110 | 3.0 | 1.38 / 2.63 | 3.1% | 2.0% | 25/43 |
| twopass | 813 | 1256 / 1237 | 0.238 | 0.271 | 9.2 | 1.42 / 2.66 | 3.1% | 2.0% | 25/43 |
| nemotron (TTS only; 2ch = s1 pair only; no real-time run) | 651 | 810 / 862 | 0.428 | 0.528 | n/a (about 27% in fast 2ch) | n/a | 13.2% | not run | 21/43 |

Candidate key:

- **zip20m**: `sherpa-onnx-streaming-zipformer-en-20M-2023-02-17`, int8. This is the smallest current English streaming release, as plan step 2.1 asks. It was trained on LibriSpeech only.
- **kroko**: `sherpa-onnx-streaming-zipformer-en-kroko-2025-08-06`. It is a community model, fp32 only. **Its license is blocked; see below.**
- **zip0621**: `sherpa-onnx-streaming-zipformer-en-2023-06-21`, int8, trained on LibriSpeech and GigaSpeech.
- **-hw** (plan step 2.2): the same model with hotwords built from that scenario's names list at score 2.0 with `modified_beam_search` (4 active paths). The Libri files used the union of all 36 names.
- **parakeet** (plan step 2.3): `sherpa-onnx-nemo-parakeet-tdt-0.6b-v2-int8` run offline on Silero VAD segments, producing finals only.
  - VAD settings: threshold 0.5, minimum silence 0.5 s, minimum speech 0.25 s, maximum segment 20 s, 0.1 s padding.
- **twopass** (plan step 2.4): zip0621 streaming partials, with each VAD segment re-decoded by Parakeet for the final. It is scored on Parakeet's finals, so its WER and recall equal parakeet's by construction. What it adds is volatile partials, at the cost of one extra model's CPU and RAM.
- **nemotron** (extra, not in the plan): `sherpa-onnx-nemotron-3.5-asr-streaming-0.6b-560ms-int8-2026-06-11`, a native streaming 0.6B model. It ran on the TTS set only; LibriSpeech and real-time runs were skipped because of its RTF. **Its license needs review; see below.**

## Observations

- **Accuracy**:
  - Parakeet TDT 0.6B v2 is clearly best: 3.1% WER on TTS calls and 2.0% on LibriSpeech.
  - It is also the most robust on the noisy and phone-band `s3-interview` remote channel, where it reached 1.9% WER. zip0621 reached 4.2% there and zip20m 7.3%.
  - The 20M model collapses on non-Libri speech (14.4% TTS WER), so it is not viable as a default.
- **Names**:
  - Hotwords work. zip0621 recall went from 18/43 to 27/43 and zip20m from 7/43 to 18/43, which is the best streaming name recall measured.
  - Parakeet reaches 25/43 **without** any biasing.
  - Caveat: the hotword lists were the oracle names for each scenario. In the app the list will come from the calendar invite, the CRM and the user's vocabulary, so it will be noisier.
  - Over-biasing has a cost. zip20m-hw doubled its LibriSpeech WER (3.4% → 7.1%) when given the 36-name union list, through false insertions. zip0621-hw was unaffected, and its TTS WER rose only slightly (7.0% → 7.6%). Plan 020 should cap the list size and keep the score around 1.5–2.0.
- **Hotwords API constraints (plan 020)**:
  - The models ship no `bpe.vocab`, so hotwords were pre-tokenized into tokens.txt pieces (`Hotwords.cs`, a greedy longest-match, with uppercase tokens for zip20m/zip0621 and lowercase for kroko) and written as `▁PRI YA ▁RA MAN :2.0` lines.
  - The C# wrapper exposes hotwords only per recognizer (`OnlineRecognizerConfig.HotwordsFile`), not per stream.
  - The C API has `SherpaOnnxCreateOnlineStreamWithHotwords`, which allows live `updateVocabulary` without reloading the model. Plan 020 should P/Invoke it, or recreate the stream at an utterance boundary.
  - Contextual biasing for the offline Parakeet TDT decoder was not tested.
- **Latency**:
  - Streaming Zipformer finals come from endpoint rule 2 (0.8 s trailing silence). Real-time p50 was about 1.35 s and p95 about 2.0 s under contention. Algorithmic latency on an unloaded run was 1.2–1.4 s.
  - Parakeet+VAD finals have about 0.64 s algorithmic latency (0.5 s VAD silence plus padding). Wall-clock p50 was 1.38 s, because decoding a whole segment adds about 0.7 s on this CPU under load.
  - Both can be tuned with endpoint rule 2 and VAD minimum silence. The two-pass partials appear within about 100–300 ms of speech.
- **Resource use**:
  - Every candidate except Nemotron uses less than 10% of the CPU for two channels in real time. Two-pass costs 9.2%, about 1.1 cores.
  - RAM is the real cost of Parakeet: about 1.0 GB peak working set, and about 1.25 GB with the two-pass streaming model loaded as well.
  - Parakeet takes 8–12 s to load cold. Load it at app start or before a meeting, not when a call is detected.
- **Nemotron 3.5 streaming**: RTF was 0.43 for one channel and 0.53 for two channels, and up to about 0.8 under heavy contention. It is the only candidate over the 0.5 two-channel budget, at about 3.3 cores. WER was 13.2% on TTS and 58% on the noisy `s3-interview` mic. It also drops utterance onsets after an endpoint reset (for example "Siobhan"). Not recommended for CPU.

## GPU providers (plan step 3, second half)

- The NuGet runtime package `org.k2fsa.sherpa.onnx.runtime.win-x64` 2.0.3 is **CPU-only**.
  - `--provider cuda` logs `Please compile with -DSHERPA_ONNX_ENABLE_GPU=ON ... Fallback to cpu!`.
  - `--provider directml` logs `DirectML is for Windows only. Fallback to cpu!`. This message is misleading; DirectML is simply not compiled in.
  - Measured results equal the CPU numbers. On Parakeet with `s3-interview.remote`, both providers gave 1.9% WER at RTF about 0.15.
- Not tested: swapping in the `*-cuda` Windows shared-library build from the sherpa-onnx GitHub releases under the same managed wrapper. It needs CUDA 11.8/12 and cuDNN on the user's machine, which is a poor fit for a consumer app.
- Since CPU is far below real time, **GPU is not needed**. Revisit only if laptops prove too slow.

## Recommendation

**Default: streaming Zipformer en 2023-06-21 (int8) + hotwords.**

- Why:
  - It provides native partials and finals, matching `AppleSpeechEngine`'s volatile/final contract one-to-one.
  - Vocabulary biasing works and can be updated live through the per-stream hotwords C API.
  - It uses about 6% CPU for two channels, about 325 MB RAM, and about 181 MB of model files.
  - WER is 7.6% on TTS calls and 2.1% on LibriSpeech, with the best streaming name recall (27/43).
- Archive: `sherpa-onnx-streaming-zipformer-en-2023-06-21.tar.bz2`
  - URL: https://github.com/k2-fsa/sherpa-onnx/releases/download/asr-models/sherpa-onnx-streaming-zipformer-en-2023-06-21.tar.bz2
  - SHA-256 (computed; none is published): `455f40e556aa2b20ac9d3bffd603b58002075c1193b4070938540c11efe0a4da`
  - Size: 506,956,414 bytes. The archive also carries fp32 weights and test wavs.
- Plan 020's first-run downloader should fetch **only** these files, mirrored from the release or from the k2-fsa Hugging Face repo, and pin them by hash:

  | File | Bytes | SHA-256 |
  |---|---|---|
  | `encoder-epoch-99-avg-1.int8.onnx` | 187,823,992 | `32c98281c7bd8b63e3e142d007251b37f120572e8fdea9a4f5a79ce22b10ec4f` |
  | `decoder-epoch-99-avg-1.int8.onnx` | 539,246 | `093e23c90869898f761f60aa3363f96d43b9c6e5c06a57860c3a5b3407ab8320` |
  | `joiner-epoch-99-avg-1.int8.onnx` | 259,335 | `831477d390e59a61f1b6a6f763b9903e6c6366ff6034f1ddba613be82637122f` |
  | `tokens.txt` | 5,048 | `49e3c2646595fd907228b3c6787069658f67b17377c60aeb8619c4551b2316fb` |

- License: Apache-2.0 (k2-fsa/icefall recipe weights).

**High accuracy (optional download): two-pass, Zipformer 2023-06-21 partials + NVIDIA Parakeet TDT 0.6B v2 (int8) finals on Silero VAD segments.**

- Why:
  - Best accuracy measured: 3.1% WER on TTS calls, 2.0% on LibriSpeech, and the most robust on noisy and phone-band audio.
  - 25/43 name recall with no biasing.
  - Two-channel RTF 0.27 and about 9% CPU, so it is comfortably real-time.
  - Partials still come from the default model, so the UI behaves identically.
- Costs: about 630 MB of extra model files, about 1.25 GB RAM, and an 8–12 s cold load. Hotword biasing does not apply to the Parakeet finals (untested in sherpa for TDT).
- Parakeet archive: `sherpa-onnx-nemo-parakeet-tdt-0.6b-v2-int8.tar.bz2`
  - URL: https://github.com/k2-fsa/sherpa-onnx/releases/download/asr-models/sherpa-onnx-nemo-parakeet-tdt-0.6b-v2-int8.tar.bz2
  - SHA-256 (matches the published value): `6fc4426b54aa549a0019b8a75b8dea59164e71790a37ac56a045ad57f915f714`
  - Size: 482,440,461 bytes.
  - Files:

    | File | Bytes | SHA-256 |
    |---|---|---|
    | `encoder.int8.onnx` | 652,282,309 | `92a10bd9c23936ea0566c29f963bc57c2a5df4261b6a8921c39abea66557ca8b` |
    | `decoder.int8.onnx` | 7,257,753 | `4d097bae3bac5c96018d5293ba39f1b657296102b142affda40378f38b020f41` |
    | `joiner.int8.onnx` | 1,739,080 | `77a29f3e5ac7d37074e0af465391b80f314015d5b97f0f90c6c7767f1d56f428` |
    | `tokens.txt` | 9,384 | `ec182b70dd42113aff6c5372c75cac58c952443eb22322f57bbd7f53977d497d` |

  - License: CC-BY-4.0 (https://huggingface.co/nvidia/parakeet-tdt-0.6b-v2). Commercial use is allowed; attribution is required; there is no share-alike term.
- Silero VAD: `silero_vad.onnx`
  - URL: https://github.com/k2-fsa/sherpa-onnx/releases/download/asr-models/silero_vad.onnx
  - SHA-256 (matches the published value): `9e2449e1087496d8d4caba907f23e0bd3f78d91fa552479bb9c23ac09cbb1fd6`
  - Size: 643,854 bytes. License: MIT.

**Fallback for low-end machines**:

- If the default proves too heavy on target laptops, the same API supports zip20m (43 MB, Apache-2.0).
- Its 14% TTS WER makes it a last resort, not a default.
- Plan 020 should keep the model directory configurable.

### License obligations for `windows/THIRD_PARTY_NOTICES.md`

- **sherpa-onnx** (Apache-2.0, https://github.com/k2-fsa/sherpa-onnx): include the license text and any NOTICE contents, and keep copyright headers.
- **onnxruntime** (MIT, bundled in the NuGet runtime package): include the copyright and permission notice.
- **Zipformer en 2023-06-21 weights** (Apache-2.0, k2-fsa / icefall): include the license and attribution.
- **NVIDIA Parakeet TDT 0.6B v2** (CC-BY-4.0): attribution is required. Give the title, NVIDIA as author, a link to the model card and to the license, and state that the weights were converted to ONNX and int8-quantized by k2-fsa/sherpa-onnx (an indication of changes).
- **Silero VAD** (MIT, https://github.com/snakers4/silero-vad): include the copyright and permission notice.
- **LibriSpeech** (CC-BY-4.0) is used only as spike test data. It is not shipped, so no app notice is needed.

### Licenses flagged for the operator (not recommended until resolved)

- **Kroko** (`sherpa-onnx-streaming-zipformer-en-kroko-2025-08-06`, Banafo/Kroko-ASR):
  - The HF metadata shows a placeholder license.
  - The card states that community models are CC-BY-SA, with a separate commercial OEM license.
  - Share-alike and unclear redistribution terms make it **not clearly permissive**, so it is excluded despite good accuracy (4.8% TTS WER) and the best latency-to-size ratio. Revisit only with a commercial license from Kroko.
- **Nemotron 3.5 ASR streaming 0.6B**:
  - Governed by "OpenMDW-1.1" (https://openmdw.ai/license/1-1/). The card says it is ready for commercial use, but the redistribution and attribution terms were not reviewed.
  - It is excluded anyway on CPU performance.

## OPERATOR: real-call validation (pending spike 002 recordings)

The numbers above come from synthetic and read speech. Before plan 020 locks the default, run the harness on
real calls:

1. Record 3 real calls of at least 5 minutes each with the spike 002 capture tool, producing `mic.wav` and `remote.wav` per call. Include at least 10 proper names across the set: people, companies and products.
2. For each wav, hand-check a reference transcript `<name>.txt` next to it (for example `call1.mic.txt`). Add `<name>.names.txt` with one proper-name phrase per line.
   - Optionally add `<name>.utt.tsv` (`start<TAB>end<TAB>text`, seconds) to get latency numbers.
   - Put everything under `%LOCALAPPDATA%\CueSpike\testset-real\` and never commit it.
3. Run the two recommended configurations on each pair, concurrently and at real-time pace:
   ```powershell
   $m = "$env:LOCALAPPDATA\CueSpike\models"; $t = "$env:LOCALAPPDATA\CueSpike\testset-real"
   dotnet run --project windows/spikes/SttSpike -c Release -- make-hotwords --tokens "$m\sherpa-onnx-streaming-zipformer-en-2023-06-21\tokens.txt" --names "$t\call1.mic.names.txt" --score 2.0 --out "$t\call1.hw.txt"
   dotnet run --project windows/spikes/SttSpike -c Release -- run --kind zipformer --model "$m\sherpa-onnx-streaming-zipformer-en-2023-06-21" --hotwords "$t\call1.hw.txt" --wav "$t\call1.mic.wav" --wav2 "$t\call1.remote.wav" --realtime --label real-default --json windows/spikes/SttSpike/results/real.jsonl
   dotnet run --project windows/spikes/SttSpike -c Release -- run --kind twopass --model "$m\sherpa-onnx-streaming-zipformer-en-2023-06-21" --model2 "$m\sherpa-onnx-nemo-parakeet-tdt-0.6b-v2-int8" --vad "$m\silero_vad.onnx" --wav "$t\call1.mic.wav" --wav2 "$t\call1.remote.wav" --realtime --label real-hq --json windows/spikes/SttSpike/results/real.jsonl
   ```
   Alternatively, name the files `<scenario>.mic.wav` / `<scenario>.remote.wav` and point `bench.ps1` at the folder by editing `$ts` and `$scenarios`.
4. Accept the default if the real-call WER is within roughly 2× the high-accuracy WER and name recall is at least 60% with the call's own names list. Otherwise make two-pass the default and ship zip0621-only as the "lite" option.

## Reproduce

```powershell
# models (official sherpa-onnx releases) -> %LOCALAPPDATA%\CueSpike\models ; verify SHA-256 against the values above
# test set
dotnet build windows/spikes/SttSpike -c Release
$exe = "windows/spikes/SttSpike/bin/Release/net10.0-windows/win-x64/SttSpike.exe"
& $exe selftest
& $exe gen-tts --scripts windows/spikes/SttSpike/testdata/tts --out "$env:LOCALAPPDATA\CueSpike\testset"
# LibriSpeech test-clean: https://www.openslr.org/resources/12/test-clean.tar.gz
#   SHA-256 39fde525e59672dc6d1551919b1478f724438a95aa55f874b576be21967e6c23 ; needs ffmpeg on PATH for FLAC
& $exe prep-libri --src <extracted>\LibriSpeech\test-clean --out "$env:LOCALAPPDATA\CueSpike\testset"
# full benchmark (~2 h on the machine above) and table
pwsh windows/spikes/SttSpike/bench.ps1 -RunId cpu-main
pwsh windows/spikes/SttSpike/aggregate.ps1 -Path windows/spikes/SttSpike/results/cpu-main.jsonl
```

All downloaded files and their SHA-256 (the "published" ones were checked against the release's checksum listing):

| File (release `asr-models`) | Bytes | SHA-256 | License |
|---|---|---|---|
| silero_vad.onnx | 643,854 | `9e2449e1087496d8d4caba907f23e0bd3f78d91fa552479bb9c23ac09cbb1fd6` (published) | MIT |
| sherpa-onnx-streaming-zipformer-en-20M-2023-02-17.tar.bz2 | 127,887,156 | `9c559283e8498d3fe95913c79ca1cb454bb26281ac2b102b41306c7d752765d9` (computed) | Apache-2.0 |
| sherpa-onnx-streaming-zipformer-en-2023-06-21.tar.bz2 | 506,956,414 | `455f40e556aa2b20ac9d3bffd603b58002075c1193b4070938540c11efe0a4da` (computed) | Apache-2.0 |
| sherpa-onnx-streaming-zipformer-en-kroko-2025-08-06.tar.bz2 | 57,267,600 | `c8676e5ff9ac2a85296e53ee0fd4d5fb1db6770e7a7647166eeafe349ade6834` (published) | CC-BY-SA / commercial OEM (flagged) |
| sherpa-onnx-nemo-parakeet-tdt-0.6b-v2-int8.tar.bz2 | 482,440,461 | `6fc4426b54aa549a0019b8a75b8dea59164e71790a37ac56a045ad57f915f714` (published) | CC-BY-4.0 |
| sherpa-onnx-nemotron-3.5-asr-streaming-0.6b-560ms-int8-2026-06-11.tar.bz2 | 475,271,763 | `c6bf5e0df765f9d5b43bc9e0536d4b4b3e7d40bdf5ecf13e45f134c51c05ae3a` (published) | OpenMDW-1.1 (flagged) |
| LibriSpeech test-clean.tar.gz (openslr.org, test data only) | n/a | `39fde525e59672dc6d1551919b1478f724438a95aa55f874b576be21967e6c23` | CC-BY-4.0 |

Deviations from plan 005:

- The branch name is the session's branch, not `win/005-…`.
- Package versions are pinned in the spike `.csproj` instead of `windows/Directory.Packages.props`, as the dispatcher instructed.
- `plans/README.md` was not updated, also as instructed.
- The TTS and LibriSpeech test set stands in for the spike 002 recordings until the operator step above is done.
