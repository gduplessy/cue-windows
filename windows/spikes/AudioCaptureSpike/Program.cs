// Plan 002 spike: dual-channel capture (mic + process loopback excluding this process tree).
//
//   dotnet run -- --seconds 60 --out <dir> [--tone] [--tone-freq 440] [--check-freq 440,1000]
//   dotnet run -- --play-tone 1000 --seconds 20      (separate process: a control signal that MUST appear in remote.wav)
//   dotnet run -- --analyze <file.wav> --check-freq 440,1000
using System.Diagnostics;
using System.Globalization;
using Microsoft.Win32;
using NAudio.CoreAudioApi;
using NAudio.Wave;
using NAudio.Wave.SampleProviders;
using AudioCaptureSpike;

var opts = Options.Parse(args);

if (opts.AnalyzeFile is not null)
{
    foreach (var f in opts.CheckFreqs) Console.WriteLine(Analysis.DetectTone(opts.AnalyzeFile, f));
    return 0;
}

if (opts.PlayToneFreq is double playFreq)
{
    using var player = PlayTone(playFreq, opts.ToneGain, out var fmt);
    Console.WriteLine($"pid={Environment.ProcessId} playing {playFreq} Hz for {opts.Seconds} s via {fmt}");
    Thread.Sleep(TimeSpan.FromSeconds(opts.Seconds));
    return 0;
}

Directory.CreateDirectory(opts.OutDir);
using var log = new EventLog(Path.Combine(opts.OutDir, "events.log"));
var proc = Process.GetCurrentProcess();
log.Write("env", $"OS={Environment.OSVersion} build={Environment.OSVersion.Version.Build} pid={Environment.ProcessId} runtime={Environment.Version} x64={Environment.Is64BitProcess}");
log.Write("env", $"args: {string.Join(' ', args)}");
LogMicPrivacy(log);
log.Write("mem", $"start workingSet={proc.WorkingSet64 / 1024 / 1024.0:F1} MB managed={GC.GetTotalMemory(false) / 1024 / 1024.0:F1} MB");

var remoteMeter = new ChannelMeter();
var micMeter = new ChannelMeter();
var mic = new MicRecorder(opts.OutDir, log, micMeter);
using var watcher = new DeviceWatcher(log, reason => mic.Reopen(reason));
var remote = new ProcessLoopbackCapture(Path.Combine(opts.OutDir, "remote.wav"), (uint)Environment.ProcessId, log, remoteMeter);

var stopwatch = Stopwatch.StartNew();
remote.Start();
mic.Start();

WasapiOut? tone = null;
if (opts.Tone)
{
    tone = PlayTone(opts.ToneFreq, opts.ToneGain, out var fmt);
    log.Write("tone", $"self-tone {opts.ToneFreq} Hz gain={opts.ToneGain} playing via {fmt} (must be ABSENT from remote.wav)");
}

using var cts = new CancellationTokenSource();
Console.CancelKeyPress += (_, e) => { e.Cancel = true; cts.Cancel(); };

var lowRemoteSeconds = 0;
var lowMicSeconds = 0;
var deadline = TimeSpan.FromSeconds(opts.Seconds);
var tick = 0;
while (stopwatch.Elapsed < deadline && !cts.IsCancellationRequested)
{
    try { await Task.Delay(1000, cts.Token); } catch (OperationCanceledException) { break; }
    tick++;
    var (rDb, rN) = remoteMeter.Swap();
    var (mDb, mN) = micMeter.Swap();
    // A second with far fewer samples than the rate means the stream stalled (dropout) or the engine is idle.
    if (rN < ProcessLoopbackCapture.SampleRate * 0.8) lowRemoteSeconds++;
    if (mN < 16000 * 0.8) lowMicSeconds++;
    log.Write("rms", $"t={tick,4}s remote={rDb,7:F1} dBFS ({rN,6} smp)  mic={mDb,7:F1} dBFS ({mN,6} smp)");
    if (tick % 60 == 0)
    {
        proc.Refresh();
        log.Write("mem", $"t={tick}s workingSet={proc.WorkingSet64 / 1024 / 1024.0:F1} MB managed={GC.GetTotalMemory(false) / 1024 / 1024.0:F1} MB");
    }
}

tone?.Stop();
tone?.Dispose();
remote.Dispose();
mic.Dispose();
var elapsed = stopwatch.Elapsed.TotalSeconds;
proc.Refresh();

var expected = elapsed * ProcessLoopbackCapture.SampleRate;
log.Write("summary", $"elapsed={elapsed:F2}s remoteFrames={remoteMeter.TotalSamples} (expected~{expected:F0}, {100.0 * remoteMeter.TotalSamples / expected:F1}%) micSamples={micMeter.TotalSamples}");
log.Write("summary", $"remote: activated={remote.Activated} discontinuities={remote.Discontinuities} silentPackets={remote.SilentPackets} errors={remote.CaptureErrors} reactivations={remote.Reactivations} lowSampleSeconds={lowRemoteSeconds}");
log.Write("summary", $"mic: errors={mic.Errors} reopens={mic.Reopens} lowSampleSeconds={lowMicSeconds}");
log.Write("mem", $"end workingSet={proc.WorkingSet64 / 1024 / 1024.0:F1} MB managed={GC.GetTotalMemory(false) / 1024 / 1024.0:F1} MB");

foreach (var file in Directory.GetFiles(opts.OutDir, "*.wav").Order())
{
    log.Write("wav", $"{Path.GetFileName(file)} {new FileInfo(file).Length} bytes");
    foreach (var f in opts.CheckFreqs)
    {
        try { log.Write("fft", Analysis.DetectTone(file, f).ToString()); }
        catch (Exception ex) { log.Write("fft", $"{Path.GetFileName(file)}: analysis failed: {ex.Message}"); }
    }
}
return 0;

static WasapiOut PlayTone(double freq, float gain, out string format)
{
    var gen = new SignalGenerator(48000, 2) { Frequency = freq, Gain = gain, Type = SignalGeneratorType.Sin };
    var output = new WasapiOut(AudioClientShareMode.Shared, 100);
    output.Init(gen.ToWaveProvider());
    output.Play();
    format = $"WasapiOut shared {MicRecorder.Describe(output.OutputWaveFormat)}";
    return output;
}

static void LogMicPrivacy(EventLog log)
{
    const string key = @"Software\Microsoft\Windows\CurrentVersion\CapabilityAccessManager\ConsentStore\microphone";
    string Read(RegistryKey root, string sub) =>
        root.OpenSubKey(sub)?.GetValue("Value") as string ?? "(unset)";
    log.Write("privacy", $"microphone consent: HKLM={Read(Registry.LocalMachine, key)} HKCU={Read(Registry.CurrentUser, key)} HKCU\\NonPackaged(desktop apps)={Read(Registry.CurrentUser, key + @"\NonPackaged")}");
}

internal sealed record Options(int Seconds, string OutDir, bool Tone, double ToneFreq, float ToneGain, double? PlayToneFreq, string? AnalyzeFile, double[] CheckFreqs)
{
    public static Options Parse(string[] a)
    {
        int seconds = 10;
        string outDir = Path.Combine(Path.GetTempPath(), $"acs-{DateTime.Now:yyyyMMdd-HHmmss}");
        bool tone = false;
        double toneFreq = 440;
        float gain = 0.1f;
        double? play = null;
        string? analyze = null;
        double[] freqs = [440, 1000];
        for (var i = 0; i < a.Length; i++)
        {
            string Next() => a[++i];
            switch (a[i])
            {
                case "--seconds": seconds = int.Parse(Next(), CultureInfo.InvariantCulture); break;
                case "--out": outDir = Next(); break;
                case "--tone": tone = true; break;
                case "--tone-freq": toneFreq = double.Parse(Next(), CultureInfo.InvariantCulture); break;
                case "--gain": gain = float.Parse(Next(), CultureInfo.InvariantCulture); break;
                case "--play-tone": play = double.Parse(Next(), CultureInfo.InvariantCulture); break;
                case "--analyze": analyze = Next(); break;
                case "--check-freq": freqs = Next().Split(',').Select(s => double.Parse(s, CultureInfo.InvariantCulture)).ToArray(); break;
                default: throw new ArgumentException($"unknown argument {a[i]}");
            }
        }
        return new Options(seconds, outDir, tone, toneFreq, gain, play, analyze, freqs);
    }
}
