// Windows: replaces macos/Sources/CueCore/Audio/MicrophoneCapture.swift (AVAudioEngine input) with NAudio
// WasapiCapture on the default capture endpoint, ported from the plan-002 spike's MicRecorder.

using System.Diagnostics;
using System.Runtime.InteropServices;
using Cue.Core.Audio;
using Cue.Core.Logging;
using NAudio.CoreAudioApi;
using NAudio.Wave;

// NAudio 3.x marks WasapiCapture [Obsolete] in favor of WasapiRecorderBuilder. WasapiCapture is the
// spike-proven path (plan 015), so CS0618 is suppressed for this file only.
#pragma warning disable CS0618

namespace Cue.Platform.Windows.Audio;

/// <summary>
/// "Mic" channel: shared-mode WASAPI capture on the default capture endpoint (Console role), event sync,
/// 100 ms buffer, downmixed to mono float32 at the device's native rate. Re-opens on default-capture change
/// and on a device error; re-open work always runs on the thread pool, never on the NAudio or notification thread.
/// </summary>
internal sealed class WasapiMicCapture : IDisposable
{
    public const int MaxAttempts = 5;

    private static readonly Guid KsDataFormatSubtypeIeeeFloat = new("00000003-0000-0010-8000-00aa00389b71");

    private readonly Action<AudioFrame> _onFrame;
    private readonly AudioClock _clock;
    private readonly CueLogger? _log;
    private readonly Action<string>? _onReopened;
    private readonly Lock _gate = new();
    private readonly SemaphoreSlim _openGate = new(1, 1);
    private readonly ManualResetEventSlim _stopSignal = new(false);
    private WasapiCapture? _capture;
    private bool _disposed;
    private int _debounceVersion;

    /// <param name="onFrame">Called on NAudio's capture thread for every frame.</param>
    /// <param name="onReopened">Called after a successful re-open (route/config changed).</param>
    public WasapiMicCapture(Action<AudioFrame> onFrame, AudioClock clock, CueLogger? log = null, Action<string>? onReopened = null)
    {
        _onFrame = onFrame;
        _clock = clock;
        _log = log;
        _onReopened = onReopened;
    }

    public int Reopens { get; private set; }

    public int Errors { get; private set; }

    /// <summary>True while no capture endpoint exists; a device arrival retries.</summary>
    public bool NoMicrophone { get; private set; }

    public int? CurrentSampleRate { get; private set; }

    /// <summary>Opens the default capture endpoint. Returns the readiness of the first open.</summary>
    public async Task<AudioCaptureReadiness> StartAsync()
    {
        if (AudioHResults.IsMicConsentDenied())
        {
            _log?.Warn("audio", "microphone consent registry says Deny (readiness hint; trying to open anyway)");
        }

        var readiness = await Task.Run(() => Open("initial")).ConfigureAwait(false);
        if (readiness == AudioCaptureReadiness.Failed && AudioHResults.IsMicConsentDenied())
        {
            return AudioCaptureReadiness.MicPrivacyDenied;
        }

        return readiness;
    }

    /// <summary>Debounced (~300 ms) re-open on the thread pool, e.g. after a default-capture change.</summary>
    public void RequestReopen(string reason, int debounceMs = 300)
    {
        var version = Interlocked.Increment(ref _debounceVersion);
        _ = Task.Run(async () =>
        {
            await Task.Delay(debounceMs).ConfigureAwait(false);
            if (Volatile.Read(ref _debounceVersion) != version)
            {
                return;
            }

            Reopens++;
            var result = Open(reason);
            if (result == AudioCaptureReadiness.Ready)
            {
                _onReopened?.Invoke(reason);
            }
        });
    }

    /// <summary>Re-open only if we are in the "no microphone" state (called on device arrival).</summary>
    public void RetryIfNoMicrophone()
    {
        if (NoMicrophone)
        {
            RequestReopen("device added");
        }
    }

    private AudioCaptureReadiness Open(string reason)
    {
        _openGate.Wait();
        try
        {
            lock (_gate)
            {
                if (_disposed)
                {
                    return AudioCaptureReadiness.Failed;
                }
            }

            // Stop the old capture outside _gate: NAudio's Dispose joins the capture thread, which may be
            // blocked in OnData waiting for _gate.
            WasapiCapture? old;
            lock (_gate)
            {
                old = _capture;
                _capture = null;
            }

            StopAndDispose(old);

            var readiness = AudioCaptureReadiness.Failed;
            for (var attempt = 1; attempt <= MaxAttempts; attempt++)
            {
                lock (_gate)
                {
                    if (_disposed)
                    {
                        return AudioCaptureReadiness.Failed;
                    }
                }

                readiness = TryOpenOnce(reason, attempt);
                if (readiness == AudioCaptureReadiness.Ready)
                {
                    return readiness;
                }

                if (readiness is AudioCaptureReadiness.NoMicrophone or AudioCaptureReadiness.MicPrivacyDenied)
                {
                    // No endpoint: wait for OnDeviceAdded. Privacy off: retrying cannot help.
                    return readiness;
                }

                if (attempt < MaxAttempts && _stopSignal.Wait(500 * attempt))
                {
                    return AudioCaptureReadiness.Failed;
                }
            }

            _log?.Error("audio", $"mic open ({reason}) gave up after {MaxAttempts} attempts");
            return readiness;
        }
        finally
        {
            _openGate.Release();
        }
    }

    private AudioCaptureReadiness TryOpenOnce(string reason, int attempt)
    {
        WasapiCapture? capture = null;
        var published = false;
        try
        {
            using var enumerator = new MMDeviceEnumerator();
            if (!enumerator.HasDefaultAudioEndpoint(DataFlow.Capture, Role.Console))
            {
                NoMicrophone = true;
                _log?.Warn("audio", $"mic open ({reason}) attempt {attempt}: no default capture endpoint");
                return AudioCaptureReadiness.NoMicrophone;
            }

            NoMicrophone = false;
            // NAudio's WasapiCapture does not dispose the passed MMDevice and only touches it in ctor/StartRecording.
            using var device = enumerator.GetDefaultAudioEndpoint(DataFlow.Capture, Role.Console);
            var friendlyName = device.FriendlyName;
            capture = new WasapiCapture(device, useEventSync: true, audioBufferMillisecondsLength: 100);
            var wf = capture.WaveFormat;
            capture.DataAvailable += OnData;
            capture.RecordingStopped += OnStopped;

            lock (_gate)
            {
                if (_disposed)
                {
                    return AudioCaptureReadiness.Failed;
                }
            }

            capture.StartRecording();

            lock (_gate)
            {
                if (_disposed)
                {
                    return AudioCaptureReadiness.Failed;
                }

                _capture = capture;
                published = true;
            }

            CurrentSampleRate = wf.SampleRate;
            _log?.Info("audio", $"mic open ({reason}) device=\"{friendlyName}\" format={Describe(wf)}");
            return AudioCaptureReadiness.Ready;
        }
        catch (Exception ex) when (ex is COMException or InvalidOperationException or ArgumentException)
        {
            Errors++;
            _log?.Warn("audio", $"mic open ({reason}) attempt {attempt} failed HRESULT={AudioHResults.Describe(ex.HResult)} {ex.GetType().Name}: {ex.Message.Trim()}");
            if (ex.HResult == AudioHResults.NotFound)
            {
                NoMicrophone = true;
            }

            return AudioHResults.ToReadiness(ex.HResult);
        }
        finally
        {
            if (!published && capture is not null)
            {
                StopAndDispose(capture);
            }
        }
    }

    private void OnData(object? sender, WaveInEventArgs e)
    {
        // NAudio exposes no device position: stamp with callback-time QPC minus the buffer duration
        // (approximation; plan 016 may switch to an IAudioCaptureClient loop reading QPC if it needs tighter alignment).
        var callbackAt = AudioClock.Now100ns();
        if (sender is not WasapiCapture cap)
        {
            return;
        }

        lock (_gate)
        {
            if (!ReferenceEquals(cap, _capture))
            {
                return;
            }
        }

        var wf = cap.WaveFormat;
        var frames = e.BytesRecorded / wf.BlockAlign;
        if (frames == 0)
        {
            return;
        }

        var mono = new float[frames];
        Downmix(e.Buffer.AsSpan(0, e.BytesRecorded), wf, mono);
        var duration100ns = (long)((double)frames * RemoteGapFiller.TicksPerSecond / wf.SampleRate);
        _onFrame(new AudioFrame(mono, wf.SampleRate, _clock.ToDateTimeOffset(callbackAt - duration100ns)));
    }

    private void OnStopped(object? sender, StoppedEventArgs e)
    {
        if (e.Exception is null)
        {
            return;
        }

        Errors++;
        _log?.Warn("audio", $"mic RecordingStopped with error HRESULT={AudioHResults.Describe(e.Exception.HResult)}: {e.Exception.Message.Trim()}");
        bool current;
        lock (_gate)
        {
            current = ReferenceEquals(sender, _capture);
        }

        if (current)
        {
            RequestReopen("device error");
        }
    }

    /// <summary>Downmixes interleaved PCM (IEEE float, Extensible-float, 32/24/16-bit int) to mono float.</summary>
    internal static void Downmix(ReadOnlySpan<byte> bytes, WaveFormat wf, Span<float> dst)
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
                var i = (f * ch) + c;
                sum += wf.BitsPerSample switch
                {
                    32 when isFloat => MemoryMarshal.Read<float>(bytes.Slice(i * 4, 4)),
                    32 => MemoryMarshal.Read<int>(bytes.Slice(i * 4, 4)) / 2147483648f,
                    24 => ((bytes[i * 3] | (bytes[(i * 3) + 1] << 8) | (bytes[(i * 3) + 2] << 16)) << 8 >> 8) / 8388608f,
                    16 => MemoryMarshal.Read<short>(bytes.Slice(i * 2, 2)) / 32768f,
                    _ => 0,
                };
            }

            dst[f] = sum / ch;
        }
    }

    internal static string Describe(WaveFormat wf)
    {
        var sub = wf is WaveFormatExtensible ext ? $" sub={ext.SubFormat}" : "";
        return $"{wf.Encoding} {wf.SampleRate} Hz {wf.BitsPerSample}-bit {wf.Channels} ch{sub}";
    }

    private void StopAndDispose(WasapiCapture? cap)
    {
        if (cap is null)
        {
            return;
        }

        cap.DataAvailable -= OnData;
        cap.RecordingStopped -= OnStopped;
        try
        {
            cap.StopRecording();
        }
        catch (Exception ex) when (ex is COMException or InvalidOperationException)
        {
            Debug.WriteLine($"mic stop: {ex.Message}"); // device may already be gone
        }

        try
        {
            cap.Dispose();
        }
        catch (Exception ex) when (ex is COMException or InvalidOperationException)
        {
            Debug.WriteLine($"mic dispose: {ex.Message}");
        }
    }

    public void Stop()
    {
        WasapiCapture? old;
        lock (_gate)
        {
            old = _capture;
            _capture = null;
        }

        StopAndDispose(old);
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
        }

        Interlocked.Increment(ref _debounceVersion);
        _stopSignal.Set();
        Stop();

        // Wait for an in-flight open; it sees _disposed and stops the capture it may have created.
        var drained = _openGate.Wait(TimeSpan.FromSeconds(10));
        if (drained)
        {
            _openGate.Release();
        }

        Stop();
        if (drained)
        {
            _stopSignal.Dispose();
        }
    }
}
