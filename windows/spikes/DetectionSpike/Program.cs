using System.Globalization;
using NAudio.CoreAudioApi;
using NAudio.Wave;
using NAudio.Wave.SampleProviders;

namespace DetectionSpike;

/// <summary>
/// Plan 006 spike: record Windows "call started/ended" signal timelines.
///
///   record (default): --out DIR [--poll-ms 250] [--duration SEC] [--redact-titles] [--quiet]
///   --play-tone SEC   : render a quiet 440 Hz tone from this process (render-session test)
///   --capture SEC     : open the default mic from this process and discard samples (capture-session/consent test)
/// </summary>
internal static class Program
{
    [MTAThread]
    private static int Main(string[] args)
    {
        if (TryArg(args, "--play-tone", out var play)) return PlayTone(Seconds(play));
        if (TryArg(args, "--capture", out var cap)) return Capture(Seconds(cap));
        return Record(args);
    }

    private static int Record(string[] args)
    {
        var outDir = TryArg(args, "--out", out var o) ? o : Path.Combine(Environment.CurrentDirectory,
            "timeline-" + DateTime.Now.ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture));
        var pollMs = TryArg(args, "--poll-ms", out var p) ? int.Parse(p, CultureInfo.InvariantCulture) : 250;
        var duration = TryArg(args, "--duration", out var d) ? Seconds(d) : 0;
        var redact = args.Contains("--redact-titles");
        var quiet = args.Contains("--quiet");
        Directory.CreateDirectory(outDir);
        var csv = Path.Combine(outDir, "timeline.csv");

        using var cts = new CancellationTokenSource();
        Console.CancelKeyPress += (_, e) => { e.Cancel = true; cts.Cancel(); };
        if (duration > 0) cts.CancelAfter(TimeSpan.FromSeconds(duration));

        using var timeline = new Timeline(csv, echo: !quiet);
        using var sessions = new SessionMonitor(timeline);
        using var consent = new ConsentMonitor(timeline);
        var windows = new WindowMonitor(timeline, redact);

        Console.WriteLine($"DetectionSpike recording -> {csv} (poll {pollMs} ms{(duration > 0 ? $", {duration} s" : "")}). Ctrl+C to stop.");
        sessions.Poll(initial: true);
        consent.Poll(initial: true);
        consent.StartPush();

        var lastSummary = "";
        var sessionCost = new List<double>(); var consentCost = new List<double>();
        var lastWindowPoll = DateTime.MinValue;
        while (!cts.IsCancellationRequested)
        {
            var sw = System.Diagnostics.Stopwatch.StartNew();
            sessions.Poll(initial: false);
            sessionCost.Add(sw.Elapsed.TotalMilliseconds);
            sw.Restart();
            consent.Poll(initial: false);
            consentCost.Add(sw.Elapsed.TotalMilliseconds);
            if (DateTime.UtcNow - lastWindowPoll > TimeSpan.FromSeconds(1))
            {
                windows.Poll(sessions.ActivePids(), consent.InUseExeNames());
                lastWindowPoll = DateTime.UtcNow;
            }

            var s = sessions.Summary();
            var summary = $"render active={s.renderActive} [{string.Join(' ', s.renderExes)}] | capture active={s.captureActive} [{string.Join(' ', s.captureExes)}]"
                + $" | mic in use=[{string.Join(' ', consent.InUse("microphone"))}] | cam in use=[{string.Join(' ', consent.InUse("webcam"))}]";
            if (summary != lastSummary)
            {
                Console.WriteLine($"[{DateTime.Now:HH:mm:ss}] {summary}");
                lastSummary = summary;
            }
            cts.Token.WaitHandle.WaitOne(pollMs);
        }

        Console.WriteLine($"Stopped. {timeline.Rows} rows -> {csv}");
        static string Stat(List<double> v) => v.Count == 0 ? "n/a" :
            $"n={v.Count} median={v.Order().ElementAt(v.Count / 2):0.00} ms p95={v.Order().ElementAt((int)(v.Count * 0.95)):0.00} ms max={v.Max():0.00} ms";
        Console.WriteLine($"poll cost: sessions {Stat(sessionCost)}; consent {Stat(consentCost)}");
        return 0;
    }

    private static int PlayTone(int seconds)
    {
        var tone = new SignalGenerator(48000, 2) { Frequency = 440, Gain = 0.05, Type = SignalGeneratorType.Sin };
        using var output = new WasapiOut(AudioClientShareMode.Shared, 100);
        output.Init(tone.Take(TimeSpan.FromSeconds(seconds)));
        output.Play();
        Console.WriteLine($"[pid {Environment.ProcessId}] playing tone for {seconds} s");
        while (output.PlaybackState == PlaybackState.Playing) Thread.Sleep(100);
        Console.WriteLine("tone done");
        return 0;
    }

    private static int Capture(int seconds)
    {
        using var capture = new WasapiCapture();
        long bytes = 0;
        capture.DataAvailable += (_, e) => bytes += e.BytesRecorded; // discarded
        capture.StartRecording();
        Console.WriteLine($"[pid {Environment.ProcessId}] capturing default mic for {seconds} s (samples discarded)");
        Thread.Sleep(TimeSpan.FromSeconds(seconds));
        capture.StopRecording();
        Console.WriteLine($"capture done ({bytes} bytes seen, none kept)");
        return 0;
    }

    private static int Seconds(string s) => int.Parse(s, CultureInfo.InvariantCulture);

    private static bool TryArg(string[] args, string name, out string value)
    {
        var i = Array.IndexOf(args, name);
        if (i >= 0 && i + 1 < args.Length) { value = args[i + 1]; return true; }
        value = "";
        return false;
    }
}
