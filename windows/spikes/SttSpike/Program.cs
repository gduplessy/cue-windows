using System.Diagnostics;
using System.Globalization;
using SttSpike;

CultureInfo.DefaultThreadCurrentCulture = CultureInfo.InvariantCulture;
CultureInfo.CurrentCulture = CultureInfo.InvariantCulture;

if (args.Length == 0 || args[0] is "-h" or "--help")
{
    Console.WriteLine("""
    SttSpike (plan 005) - streaming STT benchmark harness on sherpa-onnx

      selftest
      gen-tts    --scripts <testdata/tts> --out <dir>
      prep-libri --src <LibriSpeech/test-clean> --out <dir>
      run        --kind zipformer|parakeet|twopass --model <dir> [--model2 <dir>] [--vad <silero_vad.onnx>]
                 --wav <file> [--ref <txt>] [--wav2 <file> --ref2 <txt>]   (two channels run concurrently)
                 [--realtime] [--provider cpu|cuda|directml] [--threads N] [--hotwords <file>] [--hotwords-score F]
                 [--fp32] [--label <name>] [--json <append-file>] [--verbose]

    `--ref` defaults to the wav path with .txt; foo.utt.tsv / foo.names.txt next to it enable latency / name recall.
    """);
    return 0;
}

string? Arg(string name) { int i = Array.IndexOf(args, name); return i >= 0 && i + 1 < args.Length ? args[i + 1] : null; }
bool Flag(string name) => args.Contains(name);

switch (args[0])
{
    case "selftest":
        Metrics.SelfTest();
        return 0;
    case "gen-tts":
        TestData.GenTts(Arg("--scripts") ?? "testdata/tts", Arg("--out") ?? throw new ArgumentException("--out"));
        return 0;
    case "prep-libri":
        TestData.PrepLibri(Arg("--src") ?? throw new ArgumentException("--src"), Arg("--out") ?? throw new ArgumentException("--out"));
        return 0;
    case "run":
        return Run();
    case "make-hotwords":
        Hotwords.Make(Arg("--tokens")!, Arg("--names")!.Split(','), float.Parse(Arg("--score") ?? "2.0"), Arg("--out")!);
        return 0;
    default:
        Console.Error.WriteLine($"unknown command {args[0]}");
        return 2;
}

int Run()
{
    var o = new EngineOptions
    {
        Kind = Arg("--kind") ?? "zipformer",
        Model = Arg("--model") ?? throw new ArgumentException("--model"),
        Model2 = Arg("--model2") ?? "",
        Vad = Arg("--vad") ?? "",
        Provider = Arg("--provider") ?? "cpu",
        Threads = int.Parse(Arg("--threads") ?? "2"),
        Hotwords = Arg("--hotwords"),
        HotwordsScore = float.Parse(Arg("--hotwords-score") ?? "1.5"),
        PreferInt8 = !Flag("--fp32"),
    };
    bool realtime = Flag("--realtime"), verbose = Flag("--verbose");
    var wavs = new List<string> { Arg("--wav") ?? throw new ArgumentException("--wav") };
    var refs = new List<string> { Arg("--ref") ?? Path.ChangeExtension(wavs[0], ".txt") };
    if (Arg("--wav2") is { } w2) { wavs.Add(w2); refs.Add(Arg("--ref2") ?? Path.ChangeExtension(w2, ".txt")); }

    var proc = Process.GetCurrentProcess();
    var audio = wavs.Select(Audio.LoadMono16k).ToList();
    var references = refs.Select(Reference.Load).ToList();

    var loadSw = Stopwatch.StartNew();
    using var models = new ModelSet(o);
    var engines = audio.Select(_ => models.CreateChannel()).ToList();
    double loadSec = loadSw.Elapsed.TotalSeconds;

    proc.Refresh();
    var cpu0 = proc.TotalProcessorTime;
    var clock = Stopwatch.StartNew();
    double t0 = 0;
    var results = new ChannelResult[audio.Count];
    var threads = audio.Select((a, i) => new Thread(() => results[i] = Runner.RunChannel(engines[i], a, realtime, clock, t0)) { IsBackground = true }).ToList();
    threads.ForEach(t => t.Start());
    threads.ForEach(t => t.Join());
    double wall = clock.Elapsed.TotalSeconds;
    proc.Refresh();
    double cpuSec = (proc.TotalProcessorTime - cpu0).TotalSeconds;
    engines.ForEach(e => e.Dispose());

    for (int i = 0; i < results.Length; i++)
    {
        results[i].Wav = Path.GetFileName(wavs[i]);
        Runner.Score(results[i], references[i], realtime);
    }

    double audioSec = results.Max(r => r.AudioSec);
    var delays = results.SelectMany(r => r.FinalDelays).ToList();
    int errs = results.Sum(r => r.WerErrors), words = results.Sum(r => r.RefWords);
    var sum = new RunSummary
    {
        Label = Arg("--label") ?? o.Kind, Kind = o.Kind, Provider = o.Provider, Mode = realtime ? "realtime" : "fast",
        Channels = audio.Count, Threads = o.Threads,
        LoadSec = loadSec, AudioSec = audioSec, WallSec = wall, Rtf = wall / audioSec,
        CoresUsed = cpuSec / wall, CpuPercent = cpuSec / wall / Environment.ProcessorCount * 100,
        PeakWorkingSetMB = proc.PeakWorkingSet64 / 1048576.0, PrivateMB = proc.PrivateMemorySize64 / 1048576.0,
        WerPct = words == 0 ? 0 : 100.0 * errs / words, WerErrors = errs, RefWords = words,
        NamesHit = results.Sum(r => r.NamesHit), NamesTotal = results.Sum(r => r.NamesTotal),
        FinalP50 = Metrics.Percentile(delays, 0.5), FinalP95 = Metrics.Percentile(delays, 0.95),
        LatencySamples = delays.Count, UtterancesWithoutFinal = results.Sum(r => r.UtterancesWithoutFinal),
        ModelBytes = models.ModelBytes, Wavs = results.Select(r => r.Wav).ToList(), Delays = delays.Select(d => Math.Round(d, 3)).ToList(),
    };
    foreach (var r in results)
        sum.PerChannel.Add(new { r.Wav, r.AudioSec, WerPct = r.Wer * 100, r.NamesHit, r.NamesTotal, r.NamesMissed, r.Finals, r.Partials,
            P50 = Metrics.Percentile(r.FinalDelays, 0.5), P95 = Metrics.Percentile(r.FinalDelays, 0.95) });

    foreach (var r in results)
    {
        if (verbose)
            foreach (var e in r.Events)
                Console.WriteLine($"  [{r.Wav}] fed={e.FedSec,7:F2}s wall={e.WallSec,7:F2}s {(e.IsFinal ? "FINAL  " : "partial")} {e.Text}");
        Console.WriteLine($"[{r.Wav}] audio={r.AudioSec:F1}s WER={r.Wer * 100:F1}% ({r.WerErrors}/{r.RefWords}) names={r.NamesHit}/{r.NamesTotal} finals={r.Finals} partials={r.Partials}"
            + (r.NamesMissed.Count > 0 ? $" missed=[{string.Join(", ", r.NamesMissed)}]" : ""));
        if (verbose) Console.WriteLine($"  HYP: {r.Hypothesis}");
    }
    Console.WriteLine($"RTF={sum.Rtf:F3}  final-latency p50={sum.FinalP50:F2}s p95={sum.FinalP95:F2}s ({(realtime ? "wall-clock" : "algorithmic")}, n={sum.LatencySamples}, no-final={sum.UtterancesWithoutFinal})  WER={sum.WerPct:F1}%  names={sum.NamesHit}/{sum.NamesTotal}");
    Console.WriteLine($"load={loadSec:F1}s  cpu={sum.CpuPercent:F0}% of {Environment.ProcessorCount} logical ({sum.CoresUsed:F2} cores)  peakWS={sum.PeakWorkingSetMB:F0} MB  private={sum.PrivateMB:F0} MB");

    if (Arg("--json") is { } jf) File.AppendAllText(jf, sum.ToJson() + Environment.NewLine);
    return 0;
}
