// Windows: implements the macos/Sources/CueCore/Audio/DualAudioCaptureManager.swift contract (IDualAudioCapture).
// Echo cancellation (plan 016) runs through Cue.Core.Audio.EchoCancellationStage when both channels are captured.

using System.Globalization;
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
/// With both channels running, remote frames feed the echo canceller and pass through; mic frames are
/// echo-cancelled (16 kHz) on loudspeakers and pass through at the device rate on headphones. The mic level is
/// measured on what the mic reader receives.
/// </summary>
public sealed class WindowsDualAudioCapture : IDualAudioCapture, IDisposable
{
    private readonly Lock _lock = new();
    private readonly CueLogger? _log;
    private readonly PROCESS_LOOPBACK_MODE _loopbackMode;
    private Session? _session;
    private bool _disposed;
    private int _generation;

    public WindowsDualAudioCapture(CueLogger? log = null)
        : this(log, PROCESS_LOOPBACK_MODE.PROCESS_LOOPBACK_MODE_EXCLUDE_TARGET_PROCESS_TREE)
    {
    }

    internal WindowsDualAudioCapture(CueLogger? log, PROCESS_LOOPBACK_MODE loopbackMode)
    {
        _log = log;
        _loopbackMode = loopbackMode;
    }

    /// <summary>Device-test hook: engage echo cancellation whatever the output route is.</summary>
    internal bool ForceEchoCancellation { get; init; }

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
        int gen;
        Session? previous;
        lock (_lock)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            gen = ++_generation;
            previous = _session;
            _session = null;
        }

        // Ensure any prior capture resources are stopped before starting anew.
        previous?.Dispose();

        var session = new Session(_log, onAudioRouteOrConfigChanged);
        var clock = new AudioClock();
        try
        {
            // Created before either capture starts: both capture callbacks use it.
            EchoCancellationStage? echo = null;
            if (captureMic && captureSystemAudio)
            {
                var route = new WindowsAudioOutputRouteMonitor(_log);
                var meter = new ChannelMeter();
                var canceller = new AcousticEchoCanceller();
                echo = new EchoCancellationStage(
                    canceller,
                    () => ForceEchoCancellation || route.Current.ShouldEnableAEC,
                    frame => DeliverMic(frame, meter, onMicLevel, session.MicChannel!));
                session.RouteMonitor = route;
                session.Canceller = canceller;
                session.Echo = echo;
            }

            if (captureMic)
            {
                var micChannel = AudioFrameChannel.CreateBounded();
                var meter = new ChannelMeter();
                session.MicChannel = micChannel;
                session.Mic = new WasapiMicCapture(
                    frame =>
                    {
                        if (echo is not null)
                        {
                            echo.PushMicrophone(frame);
                        }
                        else
                        {
                            DeliverMic(frame, meter, onMicLevel, micChannel);
                        }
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
                ThrowIfDisposedOrSuperseded(gen, ct);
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

                        echo?.PushReference(frame);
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
                ObjectDisposedException.ThrowIf(_disposed, this);
                if (_generation != gen)
                {
                    throw new OperationCanceledException("Audio capture start was canceled by Stop.", ct);
                }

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
            _generation++;
            session = _session;
            _session = null;
        }

        session?.Dispose();
    }

    public void Dispose()
    {
        Session? session;
        lock (_lock)
        {
            _disposed = true;
            _generation++;
            session = _session;
            _session = null;
        }

        session?.Dispose();
    }

    private void ThrowIfDisposedOrSuperseded(int generation, CancellationToken ct)
    {
        lock (_lock)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_generation != generation)
            {
                throw new OperationCanceledException("Audio capture start was canceled by Stop.", ct);
            }
        }
    }

    private static void DeliverMic(AudioFrame frame, ChannelMeter meter, Action<float>? onLevel, Channel<AudioFrame> channel)
    {
        if (onLevel is not null && meter.Add(frame.Samples.Span, frame.SampleRate) is { } level)
        {
            onLevel(level);
        }

        channel.Writer.TryWrite(frame);
    }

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

        /// <summary>Default-output route (Swift's manager owns one too); decides AEC engage/bypass.</summary>
        public WindowsAudioOutputRouteMonitor? RouteMonitor { get; set; }

        /// <summary>Set together with <see cref="Echo"/> when both channels are captured.</summary>
        public AcousticEchoCanceller? Canceller { get; set; }

        public EchoCancellationStage? Echo { get; set; }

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
            RouteMonitor ??= new WindowsAudioOutputRouteMonitor(_log);
            RouteMonitor.Start(_ => Echo?.Reset()); // the monitor logs the new route and AEC mode itself
            var current = RouteMonitor.Current;
            var mode = Echo is null ? "off" : current.ShouldEnableAEC ? "enabled" : "bypassed";
            _log?.Info("aec", $"Started with route={current.Summary} (aec={mode}, hfp={current.IsBluetoothHandsFree})");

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
            Echo?.Flush();
            if (Canceller?.SnapshotStats() is { } stats)
            {
                _log?.Info("aec", string.Create(
                    CultureInfo.InvariantCulture,
                    $"Stopped (frames={stats.FramesProcessed}, farEndActive={stats.FarEndActiveFrames}, delay={stats.EstimatedDelayMs:F1}ms, erle={stats.ErleDB:F1}dB, clock={Echo?.ClockCorrectionPpm ?? 0:F0}ppm, resyncs={Echo?.Resyncs ?? 0})"));
            }

            MicChannel?.Writer.TryComplete();
            RemoteChannel?.Writer.TryComplete();
        }
    }
}
