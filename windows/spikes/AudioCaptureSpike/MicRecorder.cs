using System.Runtime.InteropServices;
using NAudio.CoreAudioApi;
using NAudio.Wave;

namespace AudioCaptureSpike;

/// <summary>
/// "Mic" channel: NAudio WasapiCapture on the default capture endpoint (shared mode), mono downmix,
/// float32 WAV at the device's native rate. Re-opens on the new default device when the current one
/// fails or the default changes (mirrors MicrophoneCapture.swift's route-change restart).
/// If the native rate changes across a re-open, a new segment file (mic.N.wav) is started.
/// </summary>
internal sealed class MicRecorder : IDisposable
{
    private readonly string _outDir;
    private readonly EventLog _log;
    private readonly ChannelMeter _meter;
    private readonly object _gate = new();
    private WasapiCapture? _capture;
    private WaveFileWriter? _writer;
    private int _segment;
    private bool _disposed;
    private float[] _mono = new float[48000];

    public int Reopens { get; private set; }
    public int Errors { get; private set; }

    public MicRecorder(string outDir, EventLog log, ChannelMeter meter)
    {
        _outDir = outDir;
        _log = log;
        _meter = meter;
    }

    public void Start() => Open("initial");

    /// <summary>Called on a worker thread when the default capture device changed or the device failed.</summary>
    public void Reopen(string reason)
    {
        Reopens++;
        Open(reason);
    }

    private void Open(string reason)
    {
        // Stop the old capture outside the lock: NAudio's Dispose joins the capture thread, which may be
        // blocked in OnData waiting for _gate.
        WasapiCapture? old;
        lock (_gate) { old = _capture; _capture = null; }
        StopAndDispose(old);

        lock (_gate)
        {
            if (_disposed) return;
            for (var attempt = 1; attempt <= 5; attempt++)
            {
                try
                {
                    using var enumerator = new MMDeviceEnumerator();
                    if (!enumerator.HasDefaultAudioEndpoint(DataFlow.Capture, Role.Console))
                    {
                        _log.Write("mic", $"open ({reason}) attempt {attempt}: no default capture endpoint");
                        Thread.Sleep(500 * attempt);
                        continue;
                    }

                    var device = enumerator.GetDefaultAudioEndpoint(DataFlow.Capture, Role.Console);
                    var capture = new WasapiCapture(device, useEventSync: true, audioBufferMillisecondsLength: 100);
                    var wf = capture.WaveFormat;
                    _log.Write("mic", $"open ({reason}) device=\"{device.FriendlyName}\" id={device.ID} format={Describe(wf)}");

                    EnsureWriterLocked(wf.SampleRate);
                    capture.DataAvailable += OnData;
                    capture.RecordingStopped += OnStopped;
                    capture.StartRecording();
                    _capture = capture;
                    _log.Write("mic", "capture started");
                    return;
                }
                catch (Exception ex)
                {
                    Errors++;
                    _log.Write("mic", $"open ({reason}) attempt {attempt} failed HRESULT=0x{ex.HResult:X8} ({ProcessLoopbackCapture.HResultName(ex.HResult)}) {ex.GetType().Name}: {ex.Message.Trim()}");
                    Thread.Sleep(500 * attempt);
                }
            }
            _log.Write("mic", $"open ({reason}) gave up after 5 attempts");
        }
    }

    private void EnsureWriterLocked(int sampleRate)
    {
        if (_writer is not null && _writer.WaveFormat.SampleRate == sampleRate) return;
        if (_writer is not null)
            _log.Write("mic", $"sample rate changed {_writer.WaveFormat.SampleRate} -> {sampleRate}; starting new segment");
        _writer?.Dispose();
        var name = _segment == 0 ? "mic.wav" : $"mic.{_segment}.wav";
        _segment++;
        _writer = new WaveFileWriter(Path.Combine(_outDir, name), WaveFormat.CreateIeeeFloatWaveFormat(sampleRate, 1));
    }

    private void OnData(object? sender, WaveInEventArgs e)
    {
        if (sender is not WasapiCapture cap) return;
        var wf = cap.WaveFormat;
        var frames = e.BytesRecorded / wf.BlockAlign;
        if (frames == 0) return;
        if (_mono.Length < frames) _mono = new float[frames];
        Downmix(e.Buffer.AsSpan(0, e.BytesRecorded), wf, _mono.AsSpan(0, frames));
        lock (_gate)
        {
            if (!ReferenceEquals(cap, _capture) || _writer is null) return;
            _writer.WriteSamples(_mono, 0, frames);
        }
        _meter.Add(_mono.AsSpan(0, frames));
    }

    private void OnStopped(object? sender, StoppedEventArgs e)
    {
        if (e.Exception is null) return;
        Errors++;
        _log.Write("mic", $"RecordingStopped with error HRESULT=0x{e.Exception.HResult:X8} ({ProcessLoopbackCapture.HResultName(e.Exception.HResult)}): {e.Exception.Message.Trim()}");
        bool current;
        lock (_gate) current = ReferenceEquals(sender, _capture);
        if (current)
            ThreadPool.QueueUserWorkItem(_ => { Thread.Sleep(300); Reopen("device error"); });
    }

    private static readonly Guid KsDataFormatSubtypeIeeeFloat = new("00000003-0000-0010-8000-00aa00389b71");

    private static void Downmix(ReadOnlySpan<byte> bytes, WaveFormat wf, Span<float> dst)
    {
        var ch = wf.Channels;
        var isFloat = wf.Encoding == WaveFormatEncoding.IeeeFloat
                      || (wf.Encoding == WaveFormatEncoding.Extensible && wf.BitsPerSample == 32
                          && wf is WaveFormatExtensible ext && ext.SubFormat == KsDataFormatSubtypeIeeeFloat);
        for (var f = 0; f < dst.Length; f++)
        {
            float sum = 0;
            for (var c = 0; c < ch; c++)
            {
                var i = f * ch + c;
                sum += wf.BitsPerSample switch
                {
                    32 when isFloat => MemoryMarshal.Read<float>(bytes.Slice(i * 4, 4)),
                    32 => MemoryMarshal.Read<int>(bytes.Slice(i * 4, 4)) / 2147483648f,
                    24 => ((bytes[i * 3] | (bytes[i * 3 + 1] << 8) | (bytes[i * 3 + 2] << 16)) << 8 >> 8) / 8388608f,
                    16 => MemoryMarshal.Read<short>(bytes.Slice(i * 2, 2)) / 32768f,
                    _ => 0,
                };
            }
            dst[f] = sum / ch;
        }
    }

    public static string Describe(WaveFormat wf)
    {
        var sub = wf is WaveFormatExtensible ext ? $" sub={ext.SubFormat}" : "";
        return $"{wf.Encoding} {wf.SampleRate} Hz {wf.BitsPerSample}-bit {wf.Channels} ch{sub}";
    }

    private void StopAndDispose(WasapiCapture? cap)
    {
        if (cap is null) return;
        cap.DataAvailable -= OnData;
        cap.RecordingStopped -= OnStopped;
        try { cap.StopRecording(); } catch { /* device may already be gone */ }
        try { cap.Dispose(); } catch { }
    }

    public void Dispose()
    {
        WasapiCapture? old;
        lock (_gate) { _disposed = true; old = _capture; _capture = null; }
        StopAndDispose(old);
        lock (_gate)
        {
            _writer?.Dispose();
            _writer = null;
        }
    }
}
