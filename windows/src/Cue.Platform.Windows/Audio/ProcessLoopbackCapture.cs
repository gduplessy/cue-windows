// Windows: replaces macos/Sources/CueCore/Audio/ProcessAudioTap.swift (Core Audio process tap) with WASAPI process
// loopback in EXCLUDE_TARGET_PROCESS_TREE mode on Cue's own PID. Interop path proven by the plan-002 spike
// (windows/spikes/AudioCaptureSpike/ProcessLoopbackCapture.cs).

using System.Runtime.InteropServices;
using Cue.Core.Audio;
using Cue.Core.Logging;
using NAudio.CoreAudioApi;
using Windows.Win32;
using Windows.Win32.Foundation;
using Windows.Win32.Media.Audio;
using Windows.Win32.System.Com;
using Windows.Win32.System.Com.StructuredStorage;
using Windows.Win32.System.Variant;

namespace Cue.Platform.Windows.Audio;

/// <summary>
/// "Remote" channel: all system output except this process tree, captured on a dedicated MTA thread as
/// 48 kHz mono float32 frames stamped with the packet QPC position. Gaps (nothing rendering, source paused,
/// re-activation) are zero-filled by <see cref="RemoteGapFiller"/> so the stream stays time-aligned with the mic.
/// </summary>
internal sealed unsafe class ProcessLoopbackCapture : IDisposable
{
    public const int SampleRate = 48_000;
    public const int Channels = 2;
    public const int MaxAttempts = 5;

    private const uint AUDCLNT_STREAMFLAGS_LOOPBACK = 0x00020000;
    private const uint AUDCLNT_STREAMFLAGS_EVENTCALLBACK = 0x00040000;
    private const uint AUDCLNT_STREAMFLAGS_AUTOCONVERTPCM = 0x80000000;
    private const uint AUDCLNT_STREAMFLAGS_SRC_DEFAULT_QUALITY = 0x08000000;
    private const uint AUDCLNT_BUFFERFLAGS_DATA_DISCONTINUITY = 0x1;
    private const uint AUDCLNT_BUFFERFLAGS_SILENT = 0x2;
    private const uint AUDCLNT_BUFFERFLAGS_TIMESTAMP_ERROR = 0x4;
    private const string VirtualAudioDeviceProcessLoopback = "VAD\\Process_Loopback";
    private const long BufferDuration100ns = 1_000_000; // 100 ms
    private const int WaitTimeoutMs = 100;
    private const long WatchdogTicks = 2 * RemoteGapFiller.TicksPerSecond;
    private const int MaxFillChunkFrames = SampleRate / 10; // emit zero fills as <= 100 ms frames

    private readonly Action<AudioFrame> _onFrame;
    private readonly AudioClock _clock;
    private readonly CueLogger? _log;
    private readonly Action<string>? _onError;
    private readonly uint _targetPid;
    private readonly PROCESS_LOOPBACK_MODE _mode;
    private readonly Thread _thread;
    private readonly TaskCompletionSource<AudioCaptureReadiness> _started = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly RemoteGapFiller _gapFiller;
    private volatile bool _stop;
    private bool _disposed;

    /// <param name="onFrame">Called on the capture thread for every frame (real or zero-filled).</param>
    /// <param name="onError">Called once when re-activation gave up after <see cref="MaxAttempts"/>.</param>
    /// <param name="mode">Exclude (production) or include (device-test control) the target process tree.</param>
    public ProcessLoopbackCapture(
        Action<AudioFrame> onFrame,
        AudioClock clock,
        CueLogger? log = null,
        Action<string>? onError = null,
        PROCESS_LOOPBACK_MODE mode = PROCESS_LOOPBACK_MODE.PROCESS_LOOPBACK_MODE_EXCLUDE_TARGET_PROCESS_TREE,
        uint? targetPid = null)
    {
        _onFrame = onFrame;
        _clock = clock;
        _log = log;
        _onError = onError;
        _mode = mode;
        _targetPid = targetPid ?? (uint)Environment.ProcessId;
        _gapFiller = new RemoteGapFiller(clock.AnchorPosition, SampleRate);
        _thread = new Thread(Run) { Name = "cue-remote-capture", IsBackground = true };
        _thread.SetApartmentState(ApartmentState.MTA);
    }

    public int Reactivations { get; private set; }

    public int CaptureErrors { get; private set; }

    public long FilledFrames => _gapFiller.TotalFilledFrames;

    /// <summary>Starts the capture thread; completes once the first activation succeeded or gave up.</summary>
    public Task<AudioCaptureReadiness> StartAsync()
    {
        if (Environment.OSVersion.Version.Build < AudioHResults.MinimumBuild)
        {
            return Task.FromResult(AudioCaptureReadiness.UnsupportedOs);
        }

        _thread.Start();
        return _started.Task;
    }

    public void Stop()
    {
        _stop = true;
        if (_thread.IsAlive)
        {
            _thread.Join(TimeSpan.FromSeconds(5));
        }

        _started.TrySetResult(AudioCaptureReadiness.Failed);
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        Stop();
    }

    private void Run()
    {
        var attempt = 0;
        var lastHr = 0;
        while (!_stop)
        {
            IAudioClient? client = null;
            IAudioCaptureClient? capture = null;
            AutoResetEvent? evt = null;
            var started = false;
            try
            {
                client = Activate(out lastHr);
                if (client is null)
                {
                    if (!Backoff(ref attempt, lastHr))
                    {
                        return;
                    }

                    continue;
                }

                evt = new AutoResetEvent(false);
                var fmt = new WAVEFORMATEX
                {
                    wFormatTag = 3, // WAVE_FORMAT_IEEE_FLOAT
                    nChannels = Channels,
                    nSamplesPerSec = SampleRate,
                    wBitsPerSample = 32,
                    nBlockAlign = Channels * 4,
                    nAvgBytesPerSec = SampleRate * Channels * 4,
                    cbSize = 0,
                };
                const uint flags = AUDCLNT_STREAMFLAGS_LOOPBACK | AUDCLNT_STREAMFLAGS_EVENTCALLBACK
                                   | AUDCLNT_STREAMFLAGS_AUTOCONVERTPCM | AUDCLNT_STREAMFLAGS_SRC_DEFAULT_QUALITY;

                // Never query the mix format here: unsupported on process-loopback clients (explicit 48 kHz float32 instead).
                client.Initialize(AUDCLNT_SHAREMODE.AUDCLNT_SHAREMODE_SHARED, flags, BufferDuration100ns, 0, fmt);
                client.GetBufferSize(out var bufferFrames);
                client.SetEventHandle(evt.SafeWaitHandle);
                client.GetService(out capture);
                client.Start();
                started = true;
                _log?.Info("audio", $"remote capture started (float32 {SampleRate} Hz {Channels} ch, flags=0x{flags:X8}, bufferFrames={bufferFrames}, mode={_mode})");
                attempt = 0;
                _started.TrySetResult(AudioCaptureReadiness.Ready);

                Loop(capture!, evt);
            }
            catch (COMException ex)
            {
                CaptureErrors++;
                lastHr = ex.HResult;
                _log?.Warn("audio", $"remote capture error HRESULT={AudioHResults.Describe(ex.HResult)}: {ex.Message.Trim()}");
                if (_stop)
                {
                    break;
                }

                Reactivations++;
                _gapFiller.ResetAfterReactivation();
                if (!Backoff(ref attempt, lastHr))
                {
                    return;
                }
            }
            catch (WatchdogException)
            {
                Reactivations++;
                _gapFiller.ResetAfterReactivation();
                if (!Backoff(ref attempt, 0))
                {
                    return;
                }
            }
            finally
            {
                if (started && client is not null)
                {
                    try
                    {
                        client.Stop();
                    }
                    catch (COMException)
                    {
                    }
                }

                if (capture is not null)
                {
                    Marshal.ReleaseComObject(capture);
                }

                if (client is not null)
                {
                    Marshal.ReleaseComObject(client);
                }

                evt?.Dispose();
            }
        }
    }

    /// <summary>Backoff 200 ms, then 250 ms x attempt, max 5 attempts; false = gave up (error state).</summary>
    private bool Backoff(ref int attempt, int hr)
    {
        attempt++;
        if (attempt > MaxAttempts)
        {
            var message = $"remote capture gave up after {MaxAttempts} attempts (last HRESULT={AudioHResults.Describe(hr)})";
            _log?.Error("audio", message);
            if (!_started.TrySetResult(AudioHResults.ToReadiness(hr)))
            {
                _onError?.Invoke(message);
            }

            return false;
        }

        var delay = attempt == 1 ? 200 : 250 * attempt;
        _log?.Info("audio", $"remote re-activation attempt {attempt}/{MaxAttempts} in {delay} ms");
        for (var waited = 0; waited < delay && !_stop; waited += 50)
        {
            Thread.Sleep(50);
        }

        return !_stop;
    }

    private void Loop(IAudioCaptureClient capture, AutoResetEvent evt)
    {
        var lastPacketAt = AudioClock.Now100ns();
        var lastWatchdogCheck = lastPacketAt;
        while (!_stop)
        {
            if (!evt.WaitOne(WaitTimeoutMs))
            {
                var now = AudioClock.Now100ns();
                EmitZeros(_gapFiller.ExpectedPosition, _gapFiller.OnWaitTimeout(now));
                if (now - lastPacketAt > WatchdogTicks && now - lastWatchdogCheck > WatchdogTicks)
                {
                    lastWatchdogCheck = now;
                    if (IsOtherRenderSessionActive())
                    {
                        _log?.Warn("audio", "remote watchdog: no capture event for > 2 s while another render session is active; re-activating");
                        throw new WatchdogException();
                    }
                }

                continue;
            }

            capture.GetNextPacketSize(out var packet);
            while (packet > 0)
            {
                ulong devicePosition;
                ulong qpcPosition;
                byte* data;
                capture.GetBuffer(&data, out var frames, out var bufFlags, &devicePosition, &qpcPosition);
                var count = (int)frames;
                var samples = new float[count];
                if ((bufFlags & AUDCLNT_BUFFERFLAGS_SILENT) == 0)
                {
                    var src = (float*)data;
                    for (var i = 0; i < count; i++)
                    {
                        samples[i] = 0.5f * (src[2 * i] + src[(2 * i) + 1]);
                    }
                }

                capture.ReleaseBuffer(frames);

                if ((bufFlags & AUDCLNT_BUFFERFLAGS_DATA_DISCONTINUITY) != 0)
                {
                    _log?.Info("audio", "remote DATA_DISCONTINUITY flag");
                }

                var reliable = (bufFlags & AUDCLNT_BUFFERFLAGS_TIMESTAMP_ERROR) == 0;
                var position = reliable ? (long)qpcPosition : _gapFiller.ExpectedPosition;
                var fillStart = _gapFiller.ExpectedPosition;
                var fill = _gapFiller.OnPacket(position, count, reliable);
                if (fill > 0)
                {
                    if (fill >= SampleRate / 2)
                    {
                        _log?.Info("audio", $"remote gap zero-filled: {fill} frames ({(double)fill / SampleRate:F2} s)");
                    }

                    EmitZeros(fillStart, fill);
                }

                _onFrame(new AudioFrame(samples, SampleRate, _clock.ToDateTimeOffset(position)));
                lastPacketAt = AudioClock.Now100ns();
                capture.GetNextPacketSize(out packet);
            }
        }
    }

    private void EmitZeros(long startPosition, int frames)
    {
        var position = startPosition;
        while (frames > 0)
        {
            var n = Math.Min(frames, MaxFillChunkFrames);
            _onFrame(new AudioFrame(new float[n], SampleRate, _clock.ToDateTimeOffset(position)));
            position += (long)Math.Round((double)n * RemoteGapFiller.TicksPerSecond / SampleRate);
            frames -= n;
        }
    }

    /// <summary>True when an app other than this process renders audibly on the default render endpoint.</summary>
    private bool IsOtherRenderSessionActive()
    {
        try
        {
            using var enumerator = new MMDeviceEnumerator();
            if (!enumerator.HasDefaultAudioEndpoint(DataFlow.Render, Role.Console))
            {
                return false;
            }

            using var device = enumerator.GetDefaultAudioEndpoint(DataFlow.Render, Role.Console);
            var sessions = device.AudioSessionManager.Sessions;
            for (var i = 0; i < sessions.Count; i++)
            {
                using var s = sessions[i];
                if (s.State != NAudio.CoreAudioApi.Interfaces.AudioSessionState.AudioSessionStateActive)
                {
                    continue;
                }

                var pid = s.GetProcessID;
                if (pid == 0 || pid == _targetPid)
                {
                    continue;
                }

                if (s.AudioMeterInformation.MasterPeakValue > 0.001f)
                {
                    return true;
                }
            }
        }
        catch (Exception ex) when (ex is COMException or InvalidOperationException)
        {
            _log?.Warn("audio", $"render session enumeration failed: {ex.Message}");
        }

        return false;
    }

    private IAudioClient? Activate(out int hresult)
    {
        var handler = new ActivationHandler();
        var p = new AUDIOCLIENT_ACTIVATION_PARAMS
        {
            ActivationType = AUDIOCLIENT_ACTIVATION_TYPE.AUDIOCLIENT_ACTIVATION_TYPE_PROCESS_LOOPBACK,
        };
        p.Anonymous.ProcessLoopbackParams = new AUDIOCLIENT_PROCESS_LOOPBACK_PARAMS
        {
            TargetProcessId = _targetPid,
            ProcessLoopbackMode = _mode,
        };

        var pv = default(PROPVARIANT);
        pv.Anonymous.Anonymous.vt = VARENUM.VT_BLOB;
        pv.Anonymous.Anonymous.Anonymous.blob.cbSize = (uint)sizeof(AUDIOCLIENT_ACTIVATION_PARAMS);
        pv.Anonymous.Anonymous.Anonymous.blob.pBlobData = (byte*)&p;

        var iid = typeof(IAudioClient).GUID;
        var hr = PInvoke.ActivateAudioInterfaceAsync(VirtualAudioDeviceProcessLoopback, iid, pv, handler, out var op);
        try
        {
            if (hr.Failed)
            {
                hresult = hr.Value;
                _log?.Warn("audio", $"ActivateAudioInterfaceAsync failed HRESULT={AudioHResults.Describe(hr.Value)} apartment={Thread.CurrentThread.GetApartmentState()} build={Environment.OSVersion.Version.Build}");
                return null;
            }

            if (!handler.Done.Wait(TimeSpan.FromSeconds(5)))
            {
                handler.Abandon();
                hresult = unchecked((int)0x80004005);
                _log?.Warn("audio", "ActivateAudioInterfaceAsync completion handler not called within 5 s");
                return null;
            }

            hresult = handler.Result.Value;
            if (handler.Result.Failed || handler.Interface is not IAudioClient client)
            {
                handler.Abandon();
                _log?.Warn("audio", $"ActivateAudioInterfaceAsync completed with HRESULT={AudioHResults.Describe(handler.Result.Value)} {handler.Error}");
                return null;
            }

            return client;
        }
        finally
        {
            if (op is not null)
            {
                Marshal.ReleaseComObject(op);
            }
        }
    }

    private sealed class WatchdogException : Exception
    {
    }

    [ComVisible(true)]
    private sealed class ActivationHandler : IActivateAudioInterfaceCompletionHandler, IAgileObject
    {
        private readonly Lock _gate = new();
        private bool _abandoned;

        public ManualResetEventSlim Done { get; } = new();

        public HRESULT Result { get; private set; }

        public object? Interface { get; private set; }

        public string Error { get; private set; } = "";

        public void Abandon()
        {
            object? iface;
            lock (_gate)
            {
                _abandoned = true;
                iface = Interface;
                Interface = null;
            }

            ReleaseIfComObject(iface);
        }

        public void ActivateCompleted(IActivateAudioInterfaceAsyncOperation activateOperation)
        {
            object? ifaceToRelease = null;
            try
            {
                activateOperation.GetActivateResult(out var result, out var iface);
                lock (_gate)
                {
                    if (_abandoned)
                    {
                        ifaceToRelease = iface;
                    }
                    else
                    {
                        Result = result;
                        Interface = iface;
                    }
                }
            }
            catch (Exception ex) when (ex is COMException or InvalidComObjectException)
            {
                lock (_gate)
                {
                    if (!_abandoned)
                    {
                        Result = new HRESULT(ex.HResult);
                        Error = ex.Message;
                    }
                }
            }
            finally
            {
                ReleaseIfComObject(ifaceToRelease);
                Done.Set();
            }
        }

        private static void ReleaseIfComObject(object? obj)
        {
            if (obj is not null && Marshal.IsComObject(obj))
            {
                Marshal.ReleaseComObject(obj);
            }
        }
    }
}
