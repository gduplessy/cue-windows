using System.Diagnostics;
using System.Globalization;
using System.Speech.AudioFormat;
using System.Speech.Synthesis;
using System.Text;

namespace SttSpike;

/// <summary>
/// Interim test-set builders (real call recordings from spike 002 are not available yet).
///  - gen-tts: two-channel "calls" synthesized with Windows TTS from testdata/tts/*.txt
///  - prep-libri: ~5 min concatenations of LibriSpeech test-clean chapters (CC-BY-4.0) with 1 s gaps
/// </summary>
public static class TestData
{
    private sealed record Voice(string Name, string Channel);

    // Speaker letter -> (TTS voice, channel). Post-processing per channel: noise on mic, phone band on remote.
    private static readonly Dictionary<string, (Dictionary<string, Voice> Voices, bool NoisyMic, bool PhoneRemote)> Scenarios = new()
    {
        ["s1-sales"] = (new() { ["A"] = new("Microsoft David", "mic"), ["B"] = new("Microsoft Zira", "remote") }, false, false),
        ["s2-standup"] = (new() { ["A"] = new("Microsoft Mark", "mic"), ["B"] = new("Microsoft Zira Desktop", "remote"), ["C"] = new("Microsoft David Desktop", "remote") }, false, false),
        ["s3-interview"] = (new() { ["A"] = new("Microsoft Zira", "mic"), ["B"] = new("Microsoft Mark", "remote") }, true, true),
    };

    private static float[] Synth(SpeechSynthesizer syn, string voice, string text)
    {
        syn.SelectVoice(voice);
        using var ms = new MemoryStream();
        syn.SetOutputToAudioStream(ms, new SpeechAudioFormatInfo(16000, AudioBitsPerSample.Sixteen, AudioChannel.Mono));
        syn.Speak(text);
        syn.SetOutputToNull();
        var b = ms.ToArray();
        var f = new float[b.Length / 2];
        for (int i = 0; i < f.Length; i++) f[i] = BitConverter.ToInt16(b, i * 2) / 32768f;
        return Audio.Trim(f);
    }

    public static void GenTts(string scriptDir, string outDir)
    {
        Directory.CreateDirectory(outDir);
        using var syn = new SpeechSynthesizer();
        syn.Rate = 0;
        foreach (var (name, sc) in Scenarios)
        {
            var lines = File.ReadAllLines(Path.Combine(scriptDir, name + ".txt"));
            var names = lines.First(l => l.StartsWith("# names:"))["# names:".Length..].Split('|').Select(s => s.Trim()).ToList();
            var turns = lines.Where(l => l.Length > 2 && !l.StartsWith('#') && l[1] == ':').Select(l => (Spk: l[..1], Text: l[2..].Trim())).ToList();
            var rng = new Random(name.Sum(ch => (int)ch));
            var clips = new List<(string Ch, int Start, float[] S, string Text)>();
            int t = Audio.TargetRate / 2;
            foreach (var (spk, text) in turns)
            {
                var v = sc.Voices[spk];
                var s = Synth(syn, v.Name, text);
                clips.Add((v.Channel, t, s, text));
                t += s.Length + (int)(Audio.TargetRate * (0.35 + rng.NextDouble() * 0.55));
            }
            int total = t + Audio.TargetRate;
            foreach (var ch in new[] { "mic", "remote" })
            {
                var track = new float[total];
                var utt = new StringBuilder();
                var refText = new StringBuilder();
                foreach (var c in clips.Where(c => c.Ch == ch))
                {
                    Array.Copy(c.S, 0, track, c.Start, c.S.Length);
                    utt.Append(string.Create(CultureInfo.InvariantCulture, $"{c.Start / 16000.0:F3}\t{(c.Start + c.S.Length) / 16000.0:F3}\t{c.Text}\n"));
                    refText.AppendLine(c.Text);
                }
                double speechRms = Audio.Rms(clips.Where(c => c.Ch == ch).SelectMany(c => c.S).ToArray());
                if (ch == "remote" && sc.PhoneRemote) { var pb = Audio.PhoneBand(track); track = new float[total]; Array.Copy(pb, track, Math.Min(total, pb.Length)); }
                if (ch == "mic" && sc.NoisyMic)
                {
                    // pink noise at 12 dB SNR + intelligible background babble at 20 dB below speech
                    var pink = Audio.PinkNoise(total, 7);
                    var babbleSrc = File.ReadAllLines(Path.Combine(scriptDir, "s1-sales.txt")).Where(l => l.StartsWith("B:")).Take(6)
                        .SelectMany(l => Synth(syn, "Microsoft David Desktop", l[2..]).Concat(new float[8000])).ToArray();
                    double bRms = Audio.Rms(babbleSrc);
                    for (int i = 0; i < total; i++)
                        track[i] += (float)(pink[i] * speechRms * Math.Pow(10, -12 / 20.0)
                                          + babbleSrc[i % babbleSrc.Length] / bRms * speechRms * Math.Pow(10, -20 / 20.0));
                }
                // noise floor so "silence" is never digital zero
                var floor = new Random(11);
                for (int i = 0; i < total; i++) track[i] += (float)((floor.NextDouble() - 0.5) * 0.0006);
                var stem = Path.Combine(outDir, $"{name}.{ch}");
                Audio.WriteWav(stem + ".wav", track);
                File.WriteAllText(stem + ".txt", refText.ToString());
                File.WriteAllText(stem + ".utt.tsv", utt.ToString());
                File.WriteAllLines(stem + ".names.txt", names);
                Console.WriteLine($"{stem}.wav  {total / 16000.0:F1}s  utterances={clips.Count(c => c.Ch == ch)}");
            }
        }
    }

    public static void PrepLibri(string testClean, string outDir, double minSec = 300)
    {
        Directory.CreateDirectory(outDir);
        var chapters = Directory.GetDirectories(testClean).OrderBy(d => d, StringComparer.Ordinal)
            .SelectMany(s => Directory.GetDirectories(s).OrderBy(d => d, StringComparer.Ordinal)).ToList();
        // deterministic spread across the speaker list; skip chapters too short to fill minSec
        var picked = new List<string>();
        foreach (var idx in new[] { 0, chapters.Count / 3, 2 * chapters.Count / 3, chapters.Count - 1 })
        {
            for (int k = idx; k < chapters.Count && picked.Count < 3; k++)
            {
                var ch = chapters[k];
                if (picked.Contains(ch)) continue;
                long bytes = Directory.GetFiles(ch, "*.flac").Sum(f => new FileInfo(f).Length);
                if (bytes < minSec * 16000 * 2 * 0.45) continue; // flac ~ 45-60% of pcm16
                picked.Add(ch); break;
            }
            if (picked.Count == 3) break;
        }
        foreach (var ch in picked)
        {
            var trans = Directory.GetFiles(ch, "*.trans.txt").Single();
            var lines = File.ReadAllLines(trans).Select(l => (Id: l[..l.IndexOf(' ')], Text: l[(l.IndexOf(' ') + 1)..])).ToList();
            var track = new List<float>(); var utt = new StringBuilder(); var refText = new StringBuilder();
            track.AddRange(new float[8000]);
            foreach (var (id, text) in lines)
            {
                var s = DecodeFlac(Path.Combine(ch, id + ".flac"));
                double st = track.Count / 16000.0;
                track.AddRange(s);
                utt.Append(string.Create(CultureInfo.InvariantCulture, $"{st:F3}\t{track.Count / 16000.0:F3}\t{text}\n"));
                refText.AppendLine(text);
                track.AddRange(new float[16000]);
                if (track.Count / 16000.0 >= minSec) break;
            }
            var name = "libri-" + Path.GetFileName(Path.GetDirectoryName(ch)) + "-" + Path.GetFileName(ch);
            var stem = Path.Combine(outDir, name);
            Audio.WriteWav(stem + ".wav", track.ToArray());
            File.WriteAllText(stem + ".txt", refText.ToString());
            File.WriteAllText(stem + ".utt.tsv", utt.ToString());
            Console.WriteLine($"{stem}.wav  {track.Count / 16000.0:F1}s");
        }
    }

    private static float[] DecodeFlac(string path)
    {
        var tmp = Path.Combine(Path.GetTempPath(), "sttspike-" + Guid.NewGuid().ToString("N") + ".wav");
        var psi = new ProcessStartInfo("ffmpeg", $"-v error -y -i \"{path}\" -ac 1 -ar 16000 -c:a pcm_s16le \"{tmp}\"") { UseShellExecute = false };
        using (var p = Process.Start(psi)!) { p.WaitForExit(); if (p.ExitCode != 0) throw new Exception("ffmpeg failed on " + path); }
        var s = Audio.LoadMono16k(tmp);
        File.Delete(tmp);
        return s;
    }
}
