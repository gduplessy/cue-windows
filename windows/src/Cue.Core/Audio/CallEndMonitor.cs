// Ported from macos/Sources/CueCore/Audio/CallEndMonitor.swift @ upstream 3c93cab

using System.Diagnostics;
using Cue.Core.Agents;
using Cue.Core.Logging;
using Cue.Core.Models;

namespace Cue.Core.Audio;

public static class SessionOriginExtensions
{
    extension(SessionOrigin origin)
    {
        /// <summary>Builds an auto-detected origin from a <see cref="DetectedCall"/>, resolving family metadata.</summary>
        public static SessionOrigin From(DetectedCall detected)
        {
            ArgumentNullException.ThrowIfNull(detected);
            return CallDetector.FamilyInfo(detected.BundleID) is { } info
                ? new SessionOrigin.AutoDetected(info.FamilyKey, info.DisplayName, info.IsDedicated)
                : new SessionOrigin.AutoDetected(detected.BundleID, detected.AppName, false);
        }

        /// <summary>Tracked app family key when started from an auto-detected call, or <c>null</c> when manual.</summary>
        public string? FamilyKey => (origin as SessionOrigin.AutoDetected)?.FamilyKey;

        /// <summary>Conferencing app name when started from an auto-detected call, or <c>null</c> when manual.</summary>
        public string? AppName => (origin as SessionOrigin.AutoDetected)?.AppName;
    }
}

/// <summary>
/// Thread-safe, peak-preserving level throttle that coalesces high-frequency audio callback RMS levels before they
/// reach live UI meters and <see cref="AdaptiveRMSActivityGate"/> updates.
/// </summary>
internal sealed class AudioLevelThrottle(double minInterval = 0.05)
{
    private readonly Lock _gate = new();
    private readonly double _minInterval = Math.Max(0, minInterval);
    private double _lastEmitUptime;
    private float _pendingPeak;

    /// <summary>Ingests a normalized <c>[0, 1]</c> level and returns the coalesced peak when the interval elapses.</summary>
    public float? Ingest(float level, double? uptime = null)
    {
        var now = uptime ?? ((double)Stopwatch.GetTimestamp() / Stopwatch.Frequency);
        var clamped = float.IsFinite(level) ? Math.Min(1.0f, Math.Max(0.0f, level)) : 0.0f;
        lock (_gate)
        {
            if (clamped > _pendingPeak)
            {
                _pendingPeak = clamped;
            }

            if (!(_lastEmitUptime == 0 || now - _lastEmitUptime >= _minInterval))
            {
                return null;
            }

            var emitted = _pendingPeak;
            _pendingPeak = 0;
            _lastEmitUptime = now;
            return emitted;
        }
    }

    public void Reset()
    {
        lock (_gate)
        {
            _lastEmitUptime = 0;
            _pendingPeak = 0;
        }
    }
}

/// <summary>
/// Thin coordinator bridging <see cref="CallDetector"/> snapshots, app termination, sleep/wake, capture route
/// changes and RMS levels, volatile/final speech, farewells and calendar timing into the pure
/// <see cref="CallEndStateMachine"/>. Windows: Swift's <c>@MainActor</c> is <c>CallMonitoringGate</c>; callbacks run
/// while it is held and must not block.
/// </summary>
public sealed class CallEndMonitor : IDisposable
{
    /// <summary>
    /// Minimum sustained duration (seconds) an active conferencing app must remain present across at least
    /// <see cref="LateBindMinimumPolls"/> polls before a manual session late-binds to it.
    /// </summary>
    public const double LateBindSustainSeconds = 4.0;

    public const int LateBindMinimumPolls = 2;

    private readonly double _tickIntervalSeconds;
    private readonly Func<DateTimeOffset> _nowProvider;
    private readonly Func<string, bool, bool> _wakeOSAbsentChecker;
    private readonly CueLogger? _log;

    private CallEndStateMachine? _stateMachine;
    private SessionOrigin _sessionOrigin = new SessionOrigin.Manual();
    private CancellationTokenSource? _tickCancellation;
    private ulong _lifecycleGeneration;

    // Signal aggregators (mutable structs: never readonly)
    private FarewellDetector _farewellDetector = new();
    private SpeechTextChangeTracker _speechChangeTracker = new();
    private AdaptiveRMSActivityGate _localRMSGate = new();
    private AdaptiveRMSActivityGate _remoteRMSGate = new();
    private CalendarMeetingTiming? _calendarTiming;

    // Latest OS presence state
    private bool _trackedAnyInput;
    private bool _trackedAnyOutput;
    private bool? _latestCameraHot;
    private bool _latestIsCoreAudioError;
    private OtherActiveCallFamily? _latestOtherActiveFamily;

    // Late-binding candidate state for manual sessions
    private string? _lateBindCandidateKey;
    private DateTimeOffset? _lateBindCandidateSince;
    private int _lateBindCandidatePolls;

    // Speech & engagement tracking
    private DateTimeOffset? _lastRemoteSpeechAt;
    private DateTimeOffset? _lastLocalSpeechAt;
    private DateTimeOffset? _lastSubstantiveSpeechAt;
    private int _remoteSegmentCount;
    private int _totalSegmentCount;

    /// <param name="wakeOSAbsentChecker">
    /// <c>(familyKey, isDedicated) =&gt; absent</c>, evaluated synchronously on wake. Windows: Core has no live
    /// inspector, so the default answers "not absent" (Swift's answer when inspection fails). Seam for plan 019:
    /// wire <see cref="DefaultWakeOSAbsentCheck"/> to the platform inspector's synchronous snapshot.
    /// </param>
    public CallEndMonitor(
        double tickIntervalSeconds = 1.0,
        Func<DateTimeOffset>? nowProvider = null,
        Func<string, bool, bool>? wakeOSAbsentChecker = null,
        CueLogger? log = null)
    {
        _tickIntervalSeconds = Math.Max(0.05, tickIntervalSeconds);
        _nowProvider = nowProvider ?? (() => DateTimeOffset.UtcNow);
        _wakeOSAbsentChecker = wakeOSAbsentChecker ?? ((_, _) => false);
        _log = log;
    }

    public bool IsRunning { get; private set; }

    public bool IsEnabled { get; private set; } = true;

    public PendingAutoEnd? PendingAutoEnd { get; private set; }

    /// <summary>Tracked app family key (from an auto-detected origin or late-bound).</summary>
    public string? TrackedFamilyKey
    {
        get
        {
            lock (CallMonitoringGate.Instance) // the state machine is a struct: unlocked reads could tear
            {
                return _stateMachine?.TrackedFamilyKey;
            }
        }
    }

    /// <summary>Current phase of the underlying state machine, or <c>null</c> when stopped.</summary>
    public CallEndPhase? Phase
    {
        get
        {
            lock (CallMonitoringGate.Instance) // the state machine is a struct: unlocked reads could tear
            {
                return _stateMachine?.Phase;
            }
        }
    }

    /// <summary>
    /// Invoked when entering, ticking, or cancelling the soft-pause countdown (<c>null</c> on cancel/disable).
    /// Auto-finalization delivers <see cref="OnAutoFinalize"/> without a cancel callback, so callers can flush
    /// staged grace segments on cancel and discard them on finalize.
    /// </summary>
    public Action<PendingAutoEnd?>? OnPendingAutoEndChanged { get; set; }

    /// <summary>Countdown hit 0, the user chose End Now, or post-sleep wake finalized the call.</summary>
    public Action<CallEndReason, DateTimeOffset>? OnAutoFinalize { get; set; }

    /// <summary>A manual session late-bound to an app family; forward to <see cref="CallDetector.BindTrackedFamily"/>.</summary>
    public Action<string>? OnLateBoundFamily { get; set; }

    private CueLogger Log => _log ?? CueLogger.Shared;

    // MARK: - Lifecycle

    /// <summary>Starts active call-end monitoring for a live session.</summary>
    public void Start(
        SessionOrigin origin,
        bool enabled,
        DateTimeOffset? startedAt = null,
        int initialRemoteSegmentCount = 0,
        int initialTotalSegmentCount = 0,
        CalendarMeetingTiming? initialCalendarTiming = null)
    {
        ArgumentNullException.ThrowIfNull(origin);
        lock (CallMonitoringGate.Instance)
        {
            StopTickLoop();
            unchecked
            {
                _lifecycleGeneration++;
            }

            var startTime = startedAt ?? _nowProvider();
            _sessionOrigin = origin;
            _stateMachine = new CallEndStateMachine(origin, startTime);
            IsEnabled = enabled;
            IsRunning = true;
            PendingAutoEnd = null;

            _farewellDetector.Reset();
            _speechChangeTracker.Reset();
            _localRMSGate.Reset();
            _remoteRMSGate.Reset();
            _calendarTiming = initialCalendarTiming;

            // Assume tracked app is active at session start until a real monitoring snapshot reports otherwise.
            var autoDetected = origin is SessionOrigin.AutoDetected;
            _trackedAnyInput = autoDetected;
            _trackedAnyOutput = autoDetected;
            _latestCameraHot = null;
            _latestIsCoreAudioError = false;
            _latestOtherActiveFamily = null;

            ClearLateBindCandidate();

            _lastRemoteSpeechAt = null;
            _lastLocalSpeechAt = null;
            _lastSubstantiveSpeechAt = null;
            _remoteSegmentCount = Math.Max(0, initialRemoteSegmentCount);
            _totalSegmentCount = Math.Max(0, initialTotalSegmentCount);

            if (enabled)
            {
                StartTickLoop();
            }
        }
    }

    /// <summary>Stops monitoring, cancels the tick loop, and resets all transient state.</summary>
    public void Stop()
    {
        lock (CallMonitoringGate.Instance)
        {
            StopTickLoop();
            unchecked
            {
                _lifecycleGeneration++;
            }

            IsRunning = false;
            PendingAutoEnd = null;
            _stateMachine = null;

            _farewellDetector.Reset();
            _speechChangeTracker.Reset();
            _localRMSGate.Reset();
            _remoteRMSGate.Reset();
            _calendarTiming = null;

            _trackedAnyInput = false;
            _trackedAnyOutput = false;
            _latestCameraHot = null;
            _latestIsCoreAudioError = false;
            _latestOtherActiveFamily = null;
            ClearLateBindCandidate();

            _lastRemoteSpeechAt = null;
            _lastLocalSpeechAt = null;
            _lastSubstantiveSpeechAt = null;
            _remoteSegmentCount = 0;
            _totalSegmentCount = 0;
        }
    }

    public void Dispose() => Stop();

    /// <summary>
    /// Enables or disables auto-end detection mid-session. Turning it off cancels any active countdown so callers
    /// flush staged speech.
    /// </summary>
    public void SetEnabled(bool enabled)
    {
        lock (CallMonitoringGate.Instance)
        {
            var wasEnabled = IsEnabled;
            IsEnabled = enabled;
            if (!IsRunning)
            {
                return;
            }

            if (!enabled)
            {
                StopTickLoop();
                if (PendingAutoEnd is not null)
                {
                    PendingAutoEnd = null;
                    Log.Info("auto-end", "Auto-end disabled mid-countdown; cancelled pending auto-end");
                    OnPendingAutoEndChanged?.Invoke(null);
                }

                return;
            }

            if (!wasEnabled)
            {
                // Re-initialize the state machine at the current time, preserving the tracked family, so durations
                // elapsed while disabled never trigger an immediate finalization.
                var rebuiltOrigin = _stateMachine is { TrackedFamilyKey: { } key } sm
                    ? new SessionOrigin.AutoDetected(key, sm.TrackedFamilyName ?? "Call", sm.TrackedFamilyIsDedicated)
                    : _sessionOrigin;
                _stateMachine = new CallEndStateMachine(rebuiltOrigin, _nowProvider());
                StartTickLoop();
            }
        }
    }

    // MARK: - Signal Ingestion

    /// <summary>Feeds the latest monitoring snapshot from <see cref="CallDetector"/>.</summary>
    public void RecordMonitoringSnapshot(ActiveCallMonitoringSnapshot snapshot, DateTimeOffset? date = null)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        lock (CallMonitoringGate.Instance)
        {
            if (!IsRunning || _stateMachine is null)
            {
                return;
            }

            var now = date ?? _nowProvider();

            if (snapshot.CameraHot is { } cameraHot)
            {
                _latestCameraHot = cameraHot;
            }

            _latestIsCoreAudioError = snapshot.IsCoreAudioError;

            // Opportunistic late-binding for manual sessions when another call family stays active >= 4s.
            if (IsEnabled && _stateMachine?.TrackedFamilyKey is null)
            {
                HandleOpportunisticLateBinding(snapshot, now);
            }

            var other = snapshot.OtherActiveCall;
            if (_stateMachine?.TrackedFamilyKey is { } boundKey)
            {
                if (snapshot.TrackedFamilyKey == boundKey)
                {
                    _trackedAnyInput = snapshot.TrackedAnyInput;
                    _trackedAnyOutput = snapshot.TrackedAnyOutput;
                    _latestOtherActiveFamily = OtherFamily(other);
                }
                else if (other is not null && CanonicalFamilyKey(other.BundleID) == boundKey)
                {
                    // In-flight snapshot captured just before the detector's bind applied: treat the newly bound
                    // family as active rather than falsely absent.
                    _trackedAnyInput = other.MicActive;
                    _trackedAnyOutput = true;
                    _latestOtherActiveFamily = null;
                }
                else if (snapshot.TrackedFamilyKey is null)
                {
                    // Stale pre-bind snapshot without the newly bound app; keep prior tracked OS flags.
                    _latestOtherActiveFamily = OtherFamily(other);
                }
                else
                {
                    _trackedAnyInput = snapshot.TrackedAnyInput;
                    _trackedAnyOutput = snapshot.TrackedAnyOutput;
                    _latestOtherActiveFamily = OtherFamily(other);
                }
            }
            else
            {
                _trackedAnyInput = false;
                _trackedAnyOutput = false;
                _latestOtherActiveFamily = OtherFamily(other);
            }

            if (IsEnabled)
            {
                EvaluateNow(now);
            }
        }
    }

    /// <summary>Feeds an instant main-app termination notification for a tracked family.</summary>
    public void RecordTrackedAppTerminated(string familyKey, DateTimeOffset? date = null)
    {
        ArgumentNullException.ThrowIfNull(familyKey);
        lock (CallMonitoringGate.Instance)
        {
            if (!IsRunning || !IsEnabled || _stateMachine is not { } sm || sm.TrackedFamilyKey is not { } trackedKey)
            {
                return;
            }

            if (!string.Equals(CanonicalFamilyKey(familyKey), trackedKey, StringComparison.OrdinalIgnoreCase))
            {
                return;
            }

            var now = date ?? _nowProvider();
            // Clear cached OS presence for the terminated family so immediate ticks or audio callbacks before the
            // next poll do not auto-cancel the app-terminated countdown.
            _trackedAnyInput = false;
            _trackedAnyOutput = false;

            var appName = sm.TrackedFamilyName ?? CallDetector.FamilyInfo(familyKey)?.DisplayName ?? "Call app";
            var transition = sm.HandleEvent(new CallEndEvent.TrackedAppTerminated(appName), now);
            _stateMachine = sm;
            ApplyTransition(transition);
        }
    }

    /// <summary>Feeds audio output route changes or microphone reconfigurations.</summary>
    public void RecordRouteOrConfigChange(DateTimeOffset? date = null)
    {
        lock (CallMonitoringGate.Instance)
        {
            if (!IsRunning || !IsEnabled || _stateMachine is not { } sm)
            {
                return;
            }

            var transition = sm.HandleEvent(new CallEndEvent.RouteOrAudioConfigChanged(), date ?? _nowProvider());
            _stateMachine = sm;
            ApplyTransition(transition);
        }
    }

    /// <summary>Records the timestamp when the machine begins sleeping.</summary>
    public void RecordSystemWillSleep(DateTimeOffset? date = null)
    {
        lock (CallMonitoringGate.Instance)
        {
            if (!IsRunning || _stateMachine is not { } sm)
            {
                return;
            }

            var transition = sm.HandleEvent(new CallEndEvent.SystemWillSleep(), date ?? _nowProvider());
            _stateMachine = sm;
            if (IsEnabled)
            {
                ApplyTransition(transition);
            }
        }
    }

    /// <summary>
    /// Checks live OS presence on wake and evaluates sleep finalization BEFORE any wake-induced route change can
    /// enter route-change immunity.
    /// </summary>
    public void RecordSystemDidWake(double sleepDuration, DateTimeOffset? date = null)
    {
        lock (CallMonitoringGate.Instance)
        {
            if (!IsRunning || !IsEnabled || _stateMachine is not { } sm)
            {
                return;
            }

            var now = date ?? _nowProvider();
            var trackedOSAbsentOnWake = sm.TrackedFamilyKey is not { } trackedKey
                || _wakeOSAbsentChecker(trackedKey, sm.TrackedFamilyIsDedicated);
            if (trackedOSAbsentOnWake)
            {
                // Clear stale pre-sleep presence so ticks before the first post-wake poll do not falsely auto-cancel
                // the reversible post-sleep countdown.
                _trackedAnyInput = false;
                _trackedAnyOutput = false;
            }

            var transition = sm.HandleEvent(new CallEndEvent.SystemDidWake(sleepDuration, trackedOSAbsentOnWake), now);
            _stateMachine = sm;
            ApplyTransition(transition);
        }
    }

    /// <summary>Feeds normalized <c>[0, 1]</c> RMS levels into the adaptive noise-floor safety veto.</summary>
    public void RecordAudioLevel(AudioChannel channel, float level, DateTimeOffset? date = null)
    {
        lock (CallMonitoringGate.Instance)
        {
            if (!IsRunning)
            {
                return;
            }

            var now = date ?? _nowProvider();
            bool changed;
            if (channel == AudioChannel.LocalMic)
            {
                var previous = _localRMSGate.IsActive;
                changed = _localRMSGate.Ingest(level, now) != previous;
            }
            else
            {
                var previous = _remoteRMSGate.IsActive;
                changed = _remoteRMSGate.Ingest(level, now) != previous;
            }

            if (changed && IsEnabled && PendingAutoEnd is not null)
            {
                EvaluateNow(now);
            }
        }
    }

    /// <summary>Feeds volatile STT text; refreshes speech clocks only when normalized tokens change.</summary>
    public void RecordVolatileSpeech(AudioChannel channel, string text, DateTimeOffset? date = null)
    {
        lock (CallMonitoringGate.Instance)
        {
            if (!IsRunning)
            {
                return;
            }

            var now = date ?? _nowProvider();
            if (!_speechChangeTracker.Record(channel, text, isFinal: false))
            {
                return;
            }

            if (channel == AudioChannel.LocalMic)
            {
                _lastLocalSpeechAt = MaxDate(_lastLocalSpeechAt, now);
            }
            else
            {
                _lastRemoteSpeechAt = MaxDate(_lastRemoteSpeechAt, now);
            }

            if (IsEnabled && PendingAutoEnd is not null)
            {
                EvaluateNow(now);
            }
        }
    }

    /// <summary>Feeds an accepted final segment for engagement, farewell, and speech-clock tracking.</summary>
    public void RecordAcceptedFinalSegment(TranscriptSegment segment, int removedEchoCount = 0, DateTimeOffset? date = null)
    {
        lock (CallMonitoringGate.Instance)
        {
            if (!IsRunning)
            {
                return;
            }

            var timestamp = segment.Timestamp;
            _ = _speechChangeTracker.Record(segment.Channel, segment.Text, isFinal: true);

            if (removedEchoCount > 0)
            {
                _totalSegmentCount = Math.Max(0, _totalSegmentCount - removedEchoCount);
            }

            _totalSegmentCount++;
            if (segment.Channel == AudioChannel.LocalMic)
            {
                _lastLocalSpeechAt = MaxDate(_lastLocalSpeechAt, timestamp);
            }
            else
            {
                _remoteSegmentCount++;
                _lastRemoteSpeechAt = MaxDate(_lastRemoteSpeechAt, timestamp);
            }

            var utteranceKind = FarewellDetector.Classify(segment.Text);
            _ = _farewellDetector.Record(segment.Channel, segment.Text, timestamp);

            if (utteranceKind == FarewellUtteranceKind.None && HeuristicSpeechTrigger.IsSubstantive([segment]))
            {
                _lastSubstantiveSpeechAt = MaxDate(_lastSubstantiveSpeechAt, timestamp);
            }

            if (IsEnabled)
            {
                var now = _nowProvider();
                EvaluateNow(date ?? (now > timestamp ? now : timestamp));
            }
        }
    }

    /// <summary>Updates the calendar timing used for the soft timeout multiplier.</summary>
    public void SetCalendarTiming(CalendarMeetingTiming? timing)
    {
        lock (CallMonitoringGate.Instance)
        {
            _calendarTiming = timing;
        }
    }

    /// <summary>Cancels the active countdown and snoozes the triggering path.</summary>
    public void UserKeepListening(DateTimeOffset? date = null) => HandleUserEvent(new CallEndEvent.UserKeepListening(), date);

    /// <summary>Immediately finalizes an active countdown.</summary>
    public void UserEndNow(DateTimeOffset? date = null) => HandleUserEvent(new CallEndEvent.UserEndNow(), date);

    /// <summary>Advances debounce, silence, and countdown timers (called by the tick loop and tests).</summary>
    public void Tick(DateTimeOffset? date = null)
    {
        lock (CallMonitoringGate.Instance)
        {
            if (!IsRunning || !IsEnabled || _stateMachine is null)
            {
                return;
            }

            EvaluateNow(date ?? _nowProvider());
        }
    }

    // MARK: - Default Wake Presence Helper

    /// <summary>
    /// Wake presence check over a freshly captured process list (<c>null</c> = inspection failed, treated as not
    /// absent). Windows: Swift fetches the list itself; here the caller supplies it.
    /// </summary>
    public static bool DefaultWakeOSAbsentCheck(
        IReadOnlyList<AudioProcessSnapshot>? processes,
        string familyKey,
        bool isDedicated)
    {
        if (processes is null)
        {
            return false;
        }

        var snapshot = CallDetector.EvaluateMonitoringSnapshot(processes, cameraHot: null, trackedFamilyKey: familyKey);
        return isDedicated
            ? !snapshot.TrackedAnyInput && !snapshot.TrackedAnyOutput
            : !snapshot.TrackedAnyInput;
    }

    // MARK: - Private Helpers

    private void HandleUserEvent(CallEndEvent @event, DateTimeOffset? date)
    {
        lock (CallMonitoringGate.Instance)
        {
            if (!IsRunning || _stateMachine is not { } sm)
            {
                return;
            }

            var transition = sm.HandleEvent(@event, date ?? _nowProvider());
            _stateMachine = sm;
            ApplyTransition(transition);
        }
    }

    private void StartTickLoop()
    {
        StopTickLoop();
        _tickCancellation = new CancellationTokenSource();
        var expectedGeneration = _lifecycleGeneration;
        var token = _tickCancellation.Token;
        _ = Task.Run(() => TickLoopAsync(expectedGeneration, token), CancellationToken.None);
    }

    private void StopTickLoop()
    {
        _tickCancellation?.Cancel();
        _tickCancellation?.Dispose();
        _tickCancellation = null;
    }

    private async Task TickLoopAsync(ulong expectedGeneration, CancellationToken token)
    {
        var interval = TimeSpan.FromSeconds(_tickIntervalSeconds);
        while (!token.IsCancellationRequested)
        {
            try
            {
                await Task.Delay(interval, token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                break;
            }

            lock (CallMonitoringGate.Instance)
            {
                if (token.IsCancellationRequested || !IsRunning || !IsEnabled || _lifecycleGeneration != expectedGeneration)
                {
                    break;
                }

                try
                {
                    Tick();
                }
                catch (Exception ex)
                {
                    // Windows: a throwing callback must not silently end the countdown.
                    Log.Error("auto-end", $"Tick failed: {ex.GetType().Name}: {ex.Message}");
                }
            }
        }
    }

    private void HandleOpportunisticLateBinding(ActiveCallMonitoringSnapshot snapshot, DateTimeOffset now)
    {
        if (snapshot.IsCoreAudioError)
        {
            return;
        }

        if (snapshot.OtherActiveCall is not { } candidate)
        {
            ClearLateBindCandidate();
            return;
        }

        var info = CallDetector.FamilyInfo(candidate.BundleID);
        var familyKey = info?.FamilyKey ?? candidate.BundleID;
        var appName = info?.DisplayName ?? candidate.AppName;
        var isDedicated = info?.IsDedicated ?? false;

        if (_lateBindCandidateKey == familyKey)
        {
            _lateBindCandidatePolls++;
        }
        else
        {
            _lateBindCandidateKey = familyKey;
            _lateBindCandidateSince = now;
            _lateBindCandidatePolls = 1;
        }

        if (_lateBindCandidatePolls < LateBindMinimumPolls
            || _lateBindCandidateSince is not { } since
            || (now - since).TotalSeconds + 1e-6 < LateBindSustainSeconds)
        {
            return;
        }

        ClearLateBindCandidate();
        if (_stateMachine is not { } sm)
        {
            return;
        }

        var transition = sm.HandleEvent(new CallEndEvent.LateBindFamily(familyKey, appName, isDedicated), now);
        _stateMachine = sm;

        Log.Info("auto-end", $"Opportunistically late-bound manual session to {appName} ({familyKey})");
        OnLateBoundFamily?.Invoke(familyKey);
        ApplyTransition(transition);
    }

    private void ClearLateBindCandidate()
    {
        _lateBindCandidateKey = null;
        _lateBindCandidateSince = null;
        _lateBindCandidatePolls = 0;
    }

    private void EvaluateNow(DateTimeOffset now)
    {
        if (_stateMachine is not { } sm)
        {
            return;
        }

        var transition = sm.Evaluate(now, BuildSignalSnapshot(sm));
        _stateMachine = sm;
        ApplyTransition(transition);
    }

    private CallEndSignalSnapshot BuildSignalSnapshot(CallEndStateMachine sm) => new(
        trackedFamilyKey: sm.TrackedFamilyKey,
        trackedFamilyName: sm.TrackedFamilyName,
        trackedFamilyIsDedicated: sm.TrackedFamilyIsDedicated,
        trackedAnyInput: _trackedAnyInput,
        trackedAnyOutput: _trackedAnyOutput,
        cameraHot: _latestCameraHot,
        isCoreAudioError: _latestIsCoreAudioError,
        otherActiveFamily: _latestOtherActiveFamily,
        lastRemoteSpeechAt: _lastRemoteSpeechAt,
        lastLocalSpeechAt: _lastLocalSpeechAt,
        lastSubstantiveSpeechAt: _lastSubstantiveSpeechAt,
        remoteAdaptiveAudioActive: _remoteRMSGate.IsActive,
        localAdaptiveAudioActive: _localRMSGate.IsActive,
        remoteSegmentCount: _remoteSegmentCount,
        totalSegmentCount: _totalSegmentCount,
        farewellState: _farewellDetector.State,
        calendarTiming: _calendarTiming);

    private void ApplyTransition(CallEndTransition transition)
    {
        switch (transition)
        {
            case CallEndTransition.EnterPendingAutoEnd enter:
                PendingAutoEnd = enter.Pending;
                Log.Info("auto-end", $"Entered soft-pause countdown ({enter.Pending.TotalSeconds}s): {enter.Pending.Reason.CountdownTitle}");
                OnPendingAutoEndChanged?.Invoke(enter.Pending);
                break;

            case CallEndTransition.UpdatePendingAutoEnd update:
                PendingAutoEnd = update.Pending;
                OnPendingAutoEndChanged?.Invoke(update.Pending);
                break;

            case CallEndTransition.CancelPendingAutoEnd:
                if (PendingAutoEnd is not null)
                {
                    PendingAutoEnd = null;
                    Log.Info("auto-end", "Cancelled soft-pause countdown");
                    OnPendingAutoEndChanged?.Invoke(null);
                }

                break;

            case CallEndTransition.FinalizeCall finalize:
                PendingAutoEnd = null;
                StopTickLoop();
                IsRunning = false;
                Log.Info("auto-end", $"Auto-finalizing call: {finalize.Reason.BadgeLabel}");
                OnAutoFinalize?.Invoke(finalize.Reason, finalize.EffectiveEndedAt);
                break;
        }
    }

    private static OtherActiveCallFamily? OtherFamily(DetectedCall? call)
    {
        if (call is null)
        {
            return null;
        }

        return CallDetector.FamilyInfo(call.BundleID) is { } info
            ? new OtherActiveCallFamily(info.FamilyKey, info.DisplayName, info.IsDedicated)
            : new OtherActiveCallFamily(call.BundleID, call.AppName, false);
    }

    private static string CanonicalFamilyKey(string rawBundleID) =>
        CallDetector.FamilyInfo(rawBundleID)?.FamilyKey ?? rawBundleID.Trim();

    private static DateTimeOffset? MaxDate(DateTimeOffset? lhs, DateTimeOffset rhs) =>
        lhs is { } value && value > rhs ? value : rhs;
}
