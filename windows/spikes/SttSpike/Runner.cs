using System.Diagnostics;
using System.Globalization;
using System.Text.Json;

namespace SttSpike;

public sealed record StampedEvent(double FedSec, double WallSec, bool IsFinal, string Text);

public sealed record Utterance(double Start, double End, string Text);

/// <summary>Reference bundle: foo.txt (+ optional foo.utt.tsv, foo.names.txt next to it).</summary>
public sealed class Reference
{
    public string Text = "";
    public List<Utterance> Utterances = new();
    public List<string> Names = new();

    public static Reference Load(string txtPath)
    {
        var r = new Reference { Text = File.ReadAllText(txtPath) };
        var stem = txtPath[..^4];
        if (File.Exists(stem + ".utt.tsv"))
            foreach (var line in File.ReadAllLines(stem + ".utt.tsv"))
            {
                var p = line.Split('\t');
                if (p.Length >= 3) r.Utterances.Add(new(double.Parse(p[0], CultureInfo.InvariantCulture), double.Parse(p[1], CultureInfo.InvariantCulture), p[2]));
            }
        if (File.Exists(stem + ".names.txt"))
            r.Names = File.ReadAllLines(stem + ".names.txt").Select(l => l.Trim()).Where(l => l.Length > 0 && !l.StartsWith('#')).ToList();
        return r;
    }
}

public sealed class ChannelResult
{
    public string Wav = "";
    public double AudioSec;
    public List<StampedEvent> Events = new();
    public double Wer; public int WerErrors; public int RefWords;
    public int NamesHit; public int NamesTotal; public List<string> NamesMissed = new();
    public List<double> FinalDelays = new();     // seconds, end of utterance -> final emitted
    public int UtterancesWithoutFinal;
    public int Partials; public int Finals;
    public string Hypothesis = "";
}

public static class Runner
{
    public const int ChunkSamples = 1600; // 100 ms

    public static ChannelResult RunChannel(IChannelEngine eng, float[] audio, bool realtime, Stopwatch clock, double t0)
    {
        var res = new ChannelResult { AudioSec = audio.Length / (double)Audio.TargetRate };
        var sink = new List<EngineEvent>();
        int n = (audio.Length + ChunkSamples - 1) / ChunkSamples;
        for (int i = 0; i < n; i++)
        {
            int off = i * ChunkSamples, len = Math.Min(ChunkSamples, audio.Length - off);
            var chunk = audio.AsSpan(off, len).ToArray();
            double fed = (off + len) / (double)Audio.TargetRate;
            if (realtime)
            {
                // a chunk becomes available only once its last sample has "happened"
                double due = t0 + fed;
                double wait = due - clock.Elapsed.TotalSeconds;
                if (wait > 0.002) Thread.Sleep(TimeSpan.FromSeconds(wait));
            }
            sink.Clear();
            eng.Accept(chunk, sink);
            double wall = clock.Elapsed.TotalSeconds - t0;
            foreach (var e in sink) res.Events.Add(new(fed, wall, e.IsFinal, e.Text));
        }
        sink.Clear();
        eng.Finish(sink);
        double endWall = clock.Elapsed.TotalSeconds - t0;
        foreach (var e in sink) res.Events.Add(new(res.AudioSec, endWall, e.IsFinal, e.Text));
        return res;
    }

    public static void Score(ChannelResult r, Reference reference, bool realtime)
    {
        var finals = r.Events.Where(e => e.IsFinal).ToList();
        r.Finals = finals.Count;
        r.Partials = r.Events.Count - finals.Count;
        r.Hypothesis = string.Join(" ", finals.Select(f => f.Text));
        var (e, n) = Metrics.WordErrors(Metrics.Normalize(reference.Text), Metrics.Normalize(r.Hypothesis));
        r.WerErrors = e; r.RefWords = n; r.Wer = n == 0 ? 0 : (double)e / n;
        var nr = Metrics.NameRecall(reference.Text, r.Hypothesis, reference.Names);
        r.NamesHit = nr.Hit; r.NamesTotal = nr.Total; r.NamesMissed = nr.Missed;

        // Final latency: for each reference utterance end Te, the first final emitted after audio up to Te was fed.
        // realtime: wall-clock delay (includes compute). fast: audio-domain (algorithmic) delay only.
        foreach (var u in reference.Utterances)
        {
            var f = finals.FirstOrDefault(x => x.FedSec >= u.End - 1e-6);
            if (f == null) { r.UtterancesWithoutFinal++; continue; }
            r.FinalDelays.Add(realtime ? f.WallSec - u.End : f.FedSec - u.End);
        }
    }
}

public sealed class RunSummary
{
    public string Label = "", Kind = "", Provider = "", Mode = "";
    public int Channels; public int Threads;
    public double LoadSec, AudioSec, WallSec, Rtf, CpuPercent, CoresUsed;
    public double PeakWorkingSetMB, PrivateMB;
    public double WerPct; public int WerErrors, RefWords;
    public int NamesHit, NamesTotal;
    public double FinalP50, FinalP95; public int LatencySamples, UtterancesWithoutFinal;
    public long ModelBytes;
    public List<string> Wavs = new();
    public List<double> Delays = new();
    public List<object> PerChannel = new();

    public string ToJson() => JsonSerializer.Serialize(this, new JsonSerializerOptions { IncludeFields = true });
}
