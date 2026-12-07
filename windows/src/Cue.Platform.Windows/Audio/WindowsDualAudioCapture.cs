// Windows: implements the Sources/CueCore/Audio/DualAudioCaptureManager.swift contract (IDualAudioCapture).
// AEC wiring is plan 016; this class captures, meters and reports route/config changes only.

using System.Threading.Channels;
using Cue.Core.Audio;
using Cue.Core.Logging;
using NAudio.CoreAudioApi;
using Windows.Win32.Media.Audio;

namespace Cue.Platform.Windows.Audio;

/// <summary>
/// Mic (WASAPI) + remote (process loopback excluding Cue's process tree) capture with level callbacks
/// (normalized RMS per 100 ms), the remote-silence warning, and device notifications:
/// default-capture change -> debounced mic re-open; default-render change -> log + callback only
/// (process loopback is a virtual device not bound to an endpoint, so it is not re-activated).
/// </summary>
public sealed class WindowsDualAudioCapture : IDualAudioCapture, IDisposable
{
    private readonly Lock _lock = new();
    private readonly CueLogger? _log;
    private readonly PROCESS_LOOPBACK_MODE _loopbackMode;
    private Session? _session;

    public WindowsDualAudioCapture(CueLogger? log = null)
        : this(log, PROCESS_LOOPBACK_MODE.PROCESS_LOOPBACK_MODE_EXCLUDE_TARGET_PROCESS_TREE)
    {
    }

    internal WindowsDualAudioCapture(CueLogger? log, PROCESS_LOOPBACK_MODE loopbackMode)
    {
        _log = log;
        _loopbackMode = loopbackMode;
    }

    /// <summary>Zero frames inserted into the remote stream in the current session (diagnostics/tests).</summary>
    internal long RemoteFilledFrames
    {
        get
        {
            lock (_lock)
            {
                return _session?.Remote?.FilledFrames ?? 0;
            }
        }
    }

    public async Task<DualAudioStreams> StartAsync(
        bool captureMic = true,
        bool captureSystemAudio = true,
        Action<float>? onMicLevel = null,
        Action<float>? onRemoteLevel = null,
        Action<bool>? onRemoteSilentWarning = null,
        Action? onAudioRouteOrConfigChanged = null,
        CancellationToken ct = default)
    {
        // Ensure any prior capture resources are stopped before starting anew.
        Stop();

        var session = new Session(_log, onAudioRouteOrConfigChanged);
        var clock = new AudioClock();
        try
        {
            if (captureMic)
            {
                var micChannel = AudioFrameChannel.CreateBounded();
                var meter = new ChannelMeter();
                session.MicChannel = micChannel;
                session.Mic = new WasapiMicCapture(
                    frame =>
                    {
                        if (onMicLevel is not null && meter.Add(frame.Samples.Span, frame.SampleRate) is { } level)
                        {
                            onMicLevel(level);
                        }

                        micChannel.Writer.TryWrite(frame);
                    },
                    clock,
                    _log,
                    reason =>
                    {
                        _log?.Info("audio", $"mic re-opened ({reason})");
                        session.NotifyChanged();
                    });

                var readiness = await session.Mic.StartAsync().ConfigureAwait(false);
                ct.ThrowIfCancellationRequested();
                if (readiness != AudioCaptureReadiness.Ready)
                {
                    throw new AudioCaptureException(readiness, AudioHResults.ReadinessHint(readiness));
                }
            }

            if (captureSystemAudio)
            {
                var remoteChannel = AudioFrameChannel.CreateBounded();
                var meter = new ChannelMeter();
                var silence = new RemoteSilenceMonitor();
                session.RemoteChannel = remoteChannel;
                session.Remote = new ProcessLoopbackCapture(
                    frame =>
                    {
                        var span = frame.Samples.Span;
                        if (onRemoteLevel is not null && meter.Add(span, frame.SampleRate) is { } level)
                        {
                            onRemoteLevel(level);
                        }

                        if (silence.Add(span, frame.SampleRate) is { } warning)
                        {
                            _log?.Info("audio", $"remote silent warning={warning}");
                            onRemoteSilentWarning?.Invoke(warning);
                        }

                        remoteChannel.Writer.TryWrite(frame);
                    },
                    clock,
                    _log,
                    message =>
                    {
                        // Errors after start: logged, reported as a config change; the reader stops receiving frames.
                        _log?.Error("audio", message);
                        session.NotifyChanged();
                    },
                    _loopbackMode);

                var readiness = await session.Remote.StartAsync().ConfigureAwait(false);
                ct.ThrowIfCancellationRequested();
                if (readiness != AudioCaptureReadiness.Ready)
                {
                    throw new AudioCaptureException(readiness, AudioHResults.ReadinessHint(readiness));
                }
            }

            session.StartNotifications();
            lock (_lock)
            {
                _session = session;
            }

            return new DualAudioStreams(session.MicChannel?.Reader, session.RemoteChannel?.Reader);
        }
        catch
        {
            session.Dispose();
            throw;
        }
    }

    public void Stop()
    {
        Session? session;
        lock (_lock)
        {
            session = _session;
            _session = null;
        }

        session?.Dispose();
    }

    public void Dispose() => Stop();

    private sealed class Session : IDisposable
    {
        private readonly CueLogger? _log;
        private readonly Action? _onChanged;
        private MMDeviceEnumerator? _enumerator;
        private MMDeviceNotificationClient? _client;
        private string? _lastCaptureDefault;
        private int _disposed;

        public Session(CueLogger? log, Action? onChanged)
        {
            _log = log;
            _onChanged = onChanged;
        }

        public WasapiMicCapture? Mic { get; set; }

        public ProcessLoopbackCapture? Remote { get; set; }

        public Channel<AudioFrame>? MicChannel { get; set; }

        /// <summary>Default-output route (Swift's manager owns one too); plan 016 consumes it for AEC bypass.</summary>
        public WindowsAudioOutputRouteMonitor? RouteMonitor { get; private set; }

        public Channel<AudioFrame>? RemoteChannel { get; set; }

        public void NotifyChanged()
        {
            if (Volatile.Read(ref _disposed) == 0)
            {
                _onChanged?.Invoke();
            }
        }

        public void StartNotifications()
        {
            RouteMonitor = new WindowsAudioOutputRouteMonitor(_log);
            RouteMonitor.Start(route => _log?.Info("aec", $"Output route changed to {route.Summary}"));
            _log?.Info("aec", $"Started with route={RouteMonitor.Current.Summary} (aec={(RouteMonitor.Current.ShouldEnableAEC ? "enabled" : "bypassed")}, hfp={RouteMonitor.Current.IsBluetoothHandsFree})");

            _enumerator = new MMDeviceEnumerator();
            if (_enumerator.TryGetDefaultAudioEndpoint(DataFlow.Capture, Role.Console, out var d) && d is not null)
            {
                _lastCaptureDefault = d.ID;
                d.Dispose();
            }

            // Never do audio work on the notification thread (it holds an audio-service lock): hop to the pool.
            _client = _enumerator.CreateNotificationClient(false);
            _client.DefaultDeviceChanged += (_, e) => OnDefaultDeviceChanged(e.Flow, e.Role, e.DeviceId);
            _client.DeviceAdded += (_, e) =>
            {
                _log?.Info("audio", $"device added id={e.DeviceId}");
                Mic?.RetryIfNoMicrophone();
            };
            _client.DeviceRemoved += (_, e) => _log?.Info("audio", $"device removed id={e.DeviceId}");
            _client.DeviceStateChanged += (_, e) => _log?.Info("audio", $"device state id={e.DeviceId} state={e.NewState}");
        }

        private void OnDefaultDeviceChanged(DataFlow flow, Role role, string? deviceId)
        {
            _log?.Info("audio", $"default device changed flow={flow} role={role} id={deviceId ?? "(none)"}");
            if (flow == DataFlow.Capture && role == Role.Console)
            {
                if (deviceId != _lastCaptureDefault)
                {
                    _lastCaptureDefault = deviceId;
                    Mic?.RequestReopen("default capture changed");
                    ThreadPool.QueueUserWorkItem(_ => NotifyChanged());
                }
            }
            else if (flow == DataFlow.Render && role == Role.Console)
            {
                // Process loopback is not bound to an endpoint: log and report, no remote re-activation.
                RouteMonitor?.RequestRefresh();
                ThreadPool.QueueUserWorkItem(_ => NotifyChanged());
            }
        }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0)
            {
                return;
            }

            _client?.Dispose();
            _enumerator?.Dispose();
            RouteMonitor?.Dispose();
            Mic?.Dispose();
            Remote?.Dispose();
            MicChannel?.Writer.TryComplete();
            RemoteChannel?.Writer.TryComplete();
        }
    }
}
