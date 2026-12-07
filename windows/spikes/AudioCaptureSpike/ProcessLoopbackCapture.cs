using System.Runtime.InteropServices;
using NAudio.Wave;
using Windows.Win32;
using Windows.Win32.Foundation;
using Windows.Win32.Media.Audio;
using Windows.Win32.System.Com;
using Windows.Win32.System.Com.StructuredStorage;
using Windows.Win32.System.Variant;

namespace AudioCaptureSpike;

/// <summary>
/// "Remote" channel: WASAPI process loopback in EXCLUDE mode targeting our own PID, i.e. all system
/// output except this process tree (Windows equivalent of Cue's Core Audio process tap).
/// Runs an event-driven capture loop on a dedicated MTA thread, downmixes to mono, writes float32 WAV.
/// </summary>
internal sealed unsafe class ProcessLoopbackCapture : IDisposable
{
    public const int SampleRate = 48000;
    public const int Channels = 2;

    private const uint AUDCLNT_STREAMFLAGS_LOOPBACK = 0x00020000;
    private const uint AUDCLNT_STREAMFLAGS_EVENTCALLBACK = 0x00040000;
    private const uint AUDCLNT_STREAMFLAGS_AUTOCONVERTPCM = 0x80000000;
    private const uint AUDCLNT_STREAMFLAGS_SRC_DEFAULT_QUALITY = 0x08000000;
    private const uint AUDCLNT_BUFFERFLAGS_DATA_DISCONTINUITY = 0x1;
    private const uint AUDCLNT_BUFFERFLAGS_SILENT = 0x2;
    private const string VirtualAudioDeviceProcessLoopback = "VAD\\Process_Loopback";
    private const long BufferDuration100ns = 1_000_000; // 100 ms

    private readonly EventLog _log;
    private readonly ChannelMeter _meter;
    private readonly WaveFileWriter _writer;
    private readonly uint _targetPid;
    private readonly Thread _thread;
    private volatile bool _stop;

    public int Discontinuities { get; private set; }
    public int SilentPackets { get; private set; }
    public int Reactivations { get; private set; }
    public int CaptureErrors { get; private set; }
    public bool Activated { get; private set; }

    public ProcessLoopbackCapture(string wavPath, uint targetPid, EventLog log, ChannelMeter meter)
    {
        _log = log;
        _meter = meter;
        _targetPid = targetPid;
        _writer = new WaveFileWriter(wavPath, WaveFormat.CreateIeeeFloatWaveFormat(SampleRate, 1));
        _thread = new Thread(Run) { Name = "remote-capture", IsBackground = true };
        _thread.SetApartmentState(ApartmentState.MTA);
    }

    public void Start() => _thread.Start();

    public void Stop()
    {
        _stop = true;
        _thread.Join(TimeSpan.FromSeconds(5));
    }

    public void Dispose()
    {
        Stop();
        _writer.Dispose();
    }

    private void Run()
    {
        var attempt = 0;
        while (!_stop)
        {
            IAudioClient? client = null;
            IAudioCaptureClient? capture = null;
            try
            {
                client = Activate();
                if (client is null)
                {
                    if (++attempt > 5) { _log.Write("remote", "giving up after 5 failed activations"); return; }
                    Thread.Sleep(250 * attempt);
                    continue;
                }

                using var evt = new AutoResetEvent(false);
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
                var flags = AUDCLNT_STREAMFLAGS_LOOPBACK | AUDCLNT_STREAMFLAGS_EVENTCALLBACK
                            | AUDCLNT_STREAMFLAGS_AUTOCONVERTPCM | AUDCLNT_STREAMFLAGS_SRC_DEFAULT_QUALITY;
                client.Initialize(AUDCLNT_SHAREMODE.AUDCLNT_SHAREMODE_SHARED, flags, BufferDuration100ns, 0, fmt);
                client.GetBufferSize(out var bufferFrames);
                _log.Write("remote", $"Initialize S_OK format=float32 {SampleRate} Hz {Channels} ch, flags=0x{flags:X8}, bufferFrames={bufferFrames}");

                client.SetEventHandle(evt.SafeWaitHandle);
                client.GetService(out capture);
                client.Start();
                _log.Write("remote", "capture started");
                attempt = 0;
                Activated = true;

                Loop(capture!, evt);
                client.Stop();
            }
            catch (COMException ex)
            {
                CaptureErrors++;
                _log.Write("remote", $"capture loop error HRESULT=0x{ex.HResult:X8} ({HResultName(ex.HResult)}): {ex.Message.Trim()}");
                if (_stop) break;
                Reactivations++;
                _log.Write("remote", $"re-activating (#{Reactivations})");
                Thread.Sleep(200);
            }
            finally
            {
                if (capture is not null) Marshal.ReleaseComObject(capture);
                if (client is not null) Marshal.ReleaseComObject(client);
            }
        }
    }

    private void Loop(IAudioCaptureClient capture, AutoResetEvent evt)
    {
        var mono = new float[SampleRate];
        var lastWarn = DateTime.MinValue;
        while (!_stop)
        {
            if (!evt.WaitOne(2000))
            {
                if (DateTime.UtcNow - lastWarn > TimeSpan.FromSeconds(10))
                {
                    _log.Write("remote", "no capture event for 2 s (engine idle or stream stalled)");
                    lastWarn = DateTime.UtcNow;
                }
                continue;
            }

            capture.GetNextPacketSize(out var packet);
            while (packet > 0)
            {
                capture.GetBuffer(out byte* data, out var frames, out var bufFlags);
                if (mono.Length < frames) mono = new float[frames];
                var span = mono.AsSpan(0, (int)frames);

                if ((bufFlags & AUDCLNT_BUFFERFLAGS_SILENT) != 0)
                {
                    span.Clear();
                    SilentPackets++;
                }
                else
                {
                    var src = (float*)data;
                    for (var i = 0; i < frames; i++)
                        span[i] = 0.5f * (src[2 * i] + src[2 * i + 1]);
                }

                if ((bufFlags & AUDCLNT_BUFFERFLAGS_DATA_DISCONTINUITY) != 0)
                {
                    Discontinuities++;
                    if (Discontinuities <= 20)
                        _log.Write("remote", $"DATA_DISCONTINUITY flag (#{Discontinuities})");
                }

                capture.ReleaseBuffer(frames);
                _writer.WriteSamples(mono, 0, (int)frames);
                _meter.Add(span);
                capture.GetNextPacketSize(out packet);
            }
        }
    }

    private IAudioClient? Activate()
    {
        var handler = new ActivationHandler();
        var p = new AUDIOCLIENT_ACTIVATION_PARAMS
        {
            ActivationType = AUDIOCLIENT_ACTIVATION_TYPE.AUDIOCLIENT_ACTIVATION_TYPE_PROCESS_LOOPBACK,
        };
        p.Anonymous.ProcessLoopbackParams = new AUDIOCLIENT_PROCESS_LOOPBACK_PARAMS
        {
            TargetProcessId = _targetPid,
            ProcessLoopbackMode = PROCESS_LOOPBACK_MODE.PROCESS_LOOPBACK_MODE_EXCLUDE_TARGET_PROCESS_TREE,
        };

        var pv = new PROPVARIANT();
        pv.vt = VARENUM.VT_BLOB;
        pv.blob.cbSize = (uint)sizeof(AUDIOCLIENT_ACTIVATION_PARAMS);
        pv.blob.pBlobData = (byte*)&p;

        var iid = typeof(IAudioClient).GUID;
        _log.Write("remote", $"ActivateAudioInterfaceAsync(\"{VirtualAudioDeviceProcessLoopback}\", EXCLUDE_TARGET_PROCESS_TREE, pid={_targetPid}) apartment={Thread.CurrentThread.GetApartmentState()}");
        var hr = PInvoke.ActivateAudioInterfaceAsync(VirtualAudioDeviceProcessLoopback, iid, pv, handler, out var op);
        if (hr.Failed)
        {
            _log.Write("remote", $"ActivateAudioInterfaceAsync call failed HRESULT=0x{hr.Value:X8} ({HResultName(hr.Value)})");
            return null;
        }

        if (!handler.Done.Wait(TimeSpan.FromSeconds(5)))
        {
            _log.Write("remote", "ActivateAudioInterfaceAsync completion handler not called within 5 s");
            return null;
        }
        GC.KeepAlive(op);

        if (handler.Result.Failed || handler.Interface is not IAudioClient client)
        {
            _log.Write("remote", $"ActivateAudioInterfaceAsync completed with HRESULT=0x{handler.Result.Value:X8} ({HResultName(handler.Result.Value)}) {handler.Error}");
            return null;
        }

        _log.Write("remote", "ActivateAudioInterfaceAsync S_OK");
        return client;
    }

    internal static string HResultName(int hr) => unchecked((uint)hr) switch
    {
        0x00000000 => "S_OK",
        0x80004001 => "E_NOTIMPL",
        0x80070057 => "E_INVALIDARG",
        0x80070005 => "E_ACCESSDENIED",
        0x8007000E => "E_OUTOFMEMORY",
        0x88890001 => "AUDCLNT_E_NOT_INITIALIZED",
        0x88890002 => "AUDCLNT_E_ALREADY_INITIALIZED",
        0x88890004 => "AUDCLNT_E_DEVICE_INVALIDATED",
        0x88890006 => "AUDCLNT_E_BUFFER_TOO_LARGE",
        0x88890008 => "AUDCLNT_E_UNSUPPORTED_FORMAT",
        0x8889000A => "AUDCLNT_E_DEVICE_IN_USE",
        0x8889000E => "AUDCLNT_E_ENDPOINT_CREATE_FAILED",
        0x88890010 => "AUDCLNT_E_SERVICE_NOT_RUNNING",
        0x88890026 => "AUDCLNT_E_RESOURCES_INVALIDATED",
        0x80070490 => "E_NOTFOUND (ERROR_NOT_FOUND)",
        _ => "unknown",
    };

    [ComVisible(true)]
    private sealed class ActivationHandler : IActivateAudioInterfaceCompletionHandler, IAgileObject
    {
        public readonly ManualResetEventSlim Done = new();
        public HRESULT Result;
        public object? Interface;
        public string Error = "";

        public void ActivateCompleted(IActivateAudioInterfaceAsyncOperation activateOperation)
        {
            try
            {
                activateOperation.GetActivateResult(out Result, out Interface);
            }
            catch (Exception ex)
            {
                Result = new HRESULT(ex.HResult);
                Error = ex.Message;
            }
            finally
            {
                Done.Set();
            }
        }
    }
}
