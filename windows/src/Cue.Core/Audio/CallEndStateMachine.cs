// Ported from macos/Sources/CueCore/Audio/CallEndStateMachine.swift @ upstream 3c93cab

using Cue.Core.Models;

namespace Cue.Core.Audio;

// MARK: - Pure Multi-Signal Fusion State Machine

/// <summary>
/// Pure, deterministic value-type state machine that fuses OS audio process presence,
/// camera hardware state, dual-channel speech/RMS activity, deterministic farewells, calendar
/// timing priors, route changes, and sleep/wake events into reversible call-end transitions.
/// Swift value type with <c>mutating</c> methods: hold it in a variable or non-readonly field and call the
/// methods on it (never a class, never a <c>readonly</c> field).
/// </summary>
public record struct CallEndStateMachine
{
    public const double AutoDetectedStartupGraceSeconds = 15.0;
    public const double ManualStartupGraceSeconds = 60.0;
    public const double RouteChangeImmunitySeconds = 10.0;
    public const double SleepFinalizeThresholdSeconds = 15.0;
    public const double SilenceSnoozeSeconds = 5 * 60;

    public const double DedicatedRemoteSilenceForInputOnlyDropSeconds = 12.0;
    public const double DuplexLiveRemoteSpeechRecencySeconds = 4.0;
    public const double FarewellRecencyForPath1Seconds = 45.0;
    public const double CameraVetoCapSeconds = 30.0;
    public const double CrossAppSwitchSustainSeconds = 4.0;
    public const double SustainedAudioCancelSeconds = 1.5;

    public const double Path1ADebounceSeconds = 4.0;
    public const int Path1ACountdownSeconds = 10;
    public const double Path1BBaseDebounceSeconds = 10.0;
    public const double Path1BAcceleratedDebounceSeconds = 7.0;
    public const double Path1BDuplexLiveSpeechDebounceSeconds = 18.0;
    public const int Path1BCountdownSeconds = 15;
    public const int CrossAppSwitchCountdownSeconds = 5;
    public const int AppTerminatedCountdownSeconds = 10;
    public const int SystemSleepCountdownSeconds = 10;

    // Windows: Swift `ClosedRange<TimeInterval>` constants become (Lower, Upper) tuples with the same names.
    public const double Path2ABaseSilenceSeconds = 15.0;
    public static readonly (double Lower, double Upper) Path2AClampRange = (12.0, 20.0);
    public const int Path2ACountdownSeconds = 15;

    public const double Path2BBaseSilenceSeconds = 35.0;
    public static readonly (double Lower, double Upper) Path2BClampRange = (25.0, 45.0);
    public const int Path2BCountdownSeconds = 15;

    public const double Path3ABaseSilenceSeconds = 180.0;
    public static readonly (double Lower, double Upper) Path3AClampRange = (120.0, 240.0);
    public const int Path3ACountdownSeconds = 20;

    public const double Path3BBaseSilenceSeconds = 300.0;
    public const double UnengagedIdleCapSeconds = 600.0;
    public const int Path3BCountdownSeconds = 20;

    private record struct ConfirmContext(
        CallEndPath Path,
        DateTimeOffset StartedAt,
        int TotalSeconds,
        DateTimeOffset EffectiveEndedAt,
        CallEndReason Reason,
        string? SourceAppName,
        string? NextCallAppName,
        bool CameraWasHotAtStart,
        int LastReportedSecondsRemaining,
        int RemoteSpeechCountSinceStart,
        DateTimeOffset? FirstRemoteSpeechSinceStart);

    public SessionOrigin Origin { get; }

    public DateTimeOffset SessionStartedAt { get; }

    public CallEndPhase Phase { get; private set; }

    public string? TrackedFamilyKey { get; private set; }

    public string? TrackedFamilyName { get; private set; }

    public bool TrackedFamilyIsDedicated { get; private set; }

    public bool HasObservedCallEngagement { get; private set; }

    private DateTimeOffset? _graceHoldUntil;
    private bool _lastKnownCameraHot;
    private DateTimeOffset? _sleepStartedAt;

    // Monotonic activity tracking
    private DateTimeOffset? _lastObservedRemoteSpeechAt;
    private DateTimeOffset? _lastObservedLocalSpeechAt;
    private DateTimeOffset? _lastObservedSubstantiveSpeechAt;
    private DateTimeOffset? _lastObservedFarewellAt;
    private DateTimeOffset? _lastAdaptiveAudioAt;
    private DateTimeOffset? _remoteAdaptiveActiveSince;
    private DateTimeOffset? _localAdaptiveActiveSince;
    private DateTimeOffset? _lastActivityBeforeSuspect;

    // Debounce timers
    private DateTimeOffset? _inputAbsentSince;
    private DateTimeOffset? _osAbsentSince;
    private bool _duplexOutputDroppedWhileInputAbsent;
    private string? _otherFamilyKey;
    private DateTimeOffset? _otherFamilySince;

    // Snooze tracking
    private DateTimeOffset? _silenceSnoozedUntil;
    private bool _osPathSnoozedUntilInputReturns;

    // Active confirmation context
    private ConfirmContext? _confirmContext;

    public CallEndStateMachine(SessionOrigin origin, DateTimeOffset startedAt)
    {
        ArgumentNullException.ThrowIfNull(origin);
        Origin = origin;
        SessionStartedAt = startedAt;

        switch (origin)
        {
            case SessionOrigin.AutoDetected auto:
                {
                    TrackedFamilyKey = auto.FamilyKey;
                    TrackedFamilyName = auto.AppName;
                    TrackedFamilyIsDedicated = auto.IsDedicated;
                    var until = startedAt.AddSeconds(AutoDetectedStartupGraceSeconds);
                    _graceHoldUntil = until;
                    Phase = new CallEndPhase.GraceHold(until);
                    break;
                }

            default:
                {
                    TrackedFamilyKey = null;
                    TrackedFamilyName = null;
                    TrackedFamilyIsDedicated = false;
                    var until = startedAt.AddSeconds(ManualStartupGraceSeconds);
                    _graceHoldUntil = until;
                    Phase = new CallEndPhase.GraceHold(until);
                    break;
                }
        }
    }

    // MARK: - Event Handling

    /// <summary>Processes a discrete lifecycle, hardware, or user event at <paramref name="now"/>.</summary>
    public CallEndTransition HandleEvent(CallEndEvent @event, DateTimeOffset now)
    {
        ArgumentNullException.ThrowIfNull(@event);
        if (Phase is CallEndPhase.Ended)
        {
            return new CallEndTransition.None();
        }

        switch (@event)
        {
            case CallEndEvent.SystemWillSleep:
                _sleepStartedAt = now;
                return new CallEndTransition.None();

            case CallEndEvent.SystemDidWake wake:
                {
                    var recordedSleepStart = _sleepStartedAt ?? now.AddSeconds(-Math.Max(0, wake.SleepDuration));
                    _sleepStartedAt = null;

                    // Evaluate sleep before any wake-induced route change can swallow it, and route through
                    // a reversible 10s soft-pause countdown (clamped to sleep start) so a live call whose audio
                    // IO reconnects a couple seconds after wake auto-cancels instead of being torn down instantly.
                    if (wake.SleepDuration > SleepFinalizeThresholdSeconds &&
                        (wake.TrackedOSAbsentOnWake || TrackedFamilyKey is null))
                    {
                        var effectiveEndedAt = SleepEffectiveEndedAt(recordedSleepStart);
                        return BeginConfirmation(
                            path: CallEndPath.SystemSleep,
                            reason: new CallEndReason.SystemSleep(),
                            totalSeconds: SystemSleepCountdownSeconds,
                            effectiveEndedAt: effectiveEndedAt,
                            sourceAppName: TrackedFamilyName,
                            nextCallAppName: null,
                            now: now);
                    }

                    // Brief sleep or call still alive on wake: reset transient OS counters and hold 10s.
                    return EnterRouteChangeImmunity(now);
                }

            case CallEndEvent.RouteOrAudioConfigChanged:
                return EnterRouteChangeImmunity(now);

            case CallEndEvent.TrackedAppTerminated terminated:
                {
                    var resolvedAppName = terminated.AppName.Length == 0 ? (TrackedFamilyName ?? "Call app") : terminated.AppName;
                    var suspectAt = _osAbsentSince ?? now;
                    var effectiveEndedAt = ClampedEffectiveEndedAt(suspectAt);
                    return BeginConfirmation(
                        path: CallEndPath.AppTerminated,
                        reason: new CallEndReason.AppTerminated(resolvedAppName),
                        totalSeconds: AppTerminatedCountdownSeconds,
                        effectiveEndedAt: effectiveEndedAt,
                        sourceAppName: resolvedAppName,
                        nextCallAppName: null,
                        now: now);
                }

            case CallEndEvent.LateBindFamily bind:
                TrackedFamilyKey = bind.FamilyKey;
                TrackedFamilyName = bind.AppName;
                TrackedFamilyIsDedicated = bind.IsDedicated;
                _osPathSnoozedUntilInputReturns = false;
                ClearOSTimers();
                return new CallEndTransition.None();

            case CallEndEvent.UserKeepListening:
                {
                    if (_confirmContext is not { } context)
                    {
                        return new CallEndTransition.None();
                    }

                    if (context.Path.IsOSDriven)
                    {
                        _osPathSnoozedUntilInputReturns = true;
                    }
                    else
                    {
                        _silenceSnoozedUntil = now.AddSeconds(SilenceSnoozeSeconds);
                    }

                    _confirmContext = null;
                    ClearOSTimers();
                    Phase = new CallEndPhase.Snoozed();
                    return new CallEndTransition.CancelPendingAutoEnd();
                }

            case CallEndEvent.UserEndNow:
                {
                    if (_confirmContext is { } context)
                    {
                        _confirmContext = null;
                        Phase = new CallEndPhase.Ended();
                        return new CallEndTransition.FinalizeCall(context.Reason, context.EffectiveEndedAt);
                    }

                    CallEndReason fallbackReason = TrackedFamilyName is { } appName
                        ? new CallEndReason.OsCallEnded(appName)
                        : new CallEndReason.DeepSilence(null);
                    var effectiveEndedAt = ClampedEffectiveEndedAt(now);
                    Phase = new CallEndPhase.Ended();
                    return new CallEndTransition.FinalizeCall(fallbackReason, effectiveEndedAt);
                }

            default:
                throw new InvalidOperationException("Unknown CallEndEvent case.");
        }
    }

    // MARK: - Snapshot Evaluation

    /// <summary>Evaluates the latest fused signal snapshot at <paramref name="now"/> and returns any state transition.</summary>
    public CallEndTransition Evaluate(DateTimeOffset now, CallEndSignalSnapshot snapshot)
    {
        if (Phase is CallEndPhase.Ended)
        {
            return new CallEndTransition.None();
        }

        // Preserve prior camera state when CMIO returns a transient nil error.
        if (snapshot.CameraHot is { } cameraHot)
        {
            _lastKnownCameraHot = cameraHot;
        }

        // Update engagement and speech/RMS activity clocks even during errors or grace holds.
        UpdateEngagementAndActivity(now, snapshot);

        // CoreAudio transient inspection error: never advance OS-drop counters,
        // but keep an already-running soft-pause countdown ticking instead of freezing it.
        if (snapshot.IsCoreAudioError)
        {
            if (_confirmContext is not null)
            {
                return EvaluateConfirmingEnd(
                    now,
                    snapshot,
                    osAbsent: true,
                    allowOSAutoCancel: false);
            }

            return new CallEndTransition.None();
        }

        // Clear OS-drop snooze only when tracked app input genuinely returns (false -> true).
        if (TrackedFamilyKey is not null && snapshot.TrackedAnyInput)
        {
            _osPathSnoozedUntilInputReturns = false;
        }

        // Clear expired silence snooze.
        if (_silenceSnoozedUntil is { } snoozeUntil && now >= snoozeUntil)
        {
            _silenceSnoozedUntil = null;
        }

        // Track cross-app switch persistence independently of current phase.
        UpdateOtherFamilyTracking(now, snapshot);

        // Track tracked-family input drop & OS-absence start timestamps.
        if (TrackedFamilyKey is not null)
        {
            if (snapshot.TrackedAnyInput)
            {
                _inputAbsentSince = null;
                _duplexOutputDroppedWhileInputAbsent = false;
            }
            else if (_inputAbsentSince is null)
            {
                _inputAbsentSince = now;
            }
        }
        else
        {
            _inputAbsentSince = null;
            _duplexOutputDroppedWhileInputAbsent = false;
        }

        var osAbsent = ComputeIsTrackedOSAbsent(now, snapshot);
        if (TrackedFamilyKey is not null)
        {
            if (osAbsent)
            {
                if (_osAbsentSince is null)
                {
                    _osAbsentSince = now;
                    _lastActivityBeforeSuspect = LatestCommittedSpeechAt();
                }
            }
            else
            {
                _osAbsentSince = null;
            }
        }
        else
        {
            _osAbsentSince = null;
        }

        // Handle active soft-pause countdown BEFORE grace holds so explicit countdowns
        // (e.g. `.trackedAppTerminated` or `.systemSleep` triggered during a grace window)
        // never freeze and then silently expire.
        if (_confirmContext is not null)
        {
            return EvaluateConfirmingEnd(
                now,
                snapshot,
                osAbsent: osAbsent,
                allowOSAutoCancel: true);
        }

        // Keep adaptive-audio and speech activity fresh while waiting out a startup or route grace hold.
        if (_graceHoldUntil is { } holdUntil)
        {
            if (now < holdUntil)
            {
                _lastActivityBeforeSuspect = LatestCommittedSpeechAt();
                ClearOSTimers();
                Phase = new CallEndPhase.GraceHold(holdUntil);
                return new CallEndTransition.None();
            }

            _graceHoldUntil = null;
            if (Phase is CallEndPhase.GraceHold)
            {
                Phase = IsAnySnoozeActive(now) ? new CallEndPhase.Snoozed() : new CallEndPhase.Monitoring();
            }
        }

        // Refresh pre-suspect activity watermark while not suspecting OS absence.
        if (_osAbsentSince is null)
        {
            _lastActivityBeforeSuspect = LatestCommittedSpeechAt();
        }

        var effectiveFarewell = SanitizedFarewellState(snapshot);
        var mutualSilence = ComputeMutualSilence(now, snapshot, effectiveFarewell);
        var mCal = CalendarEndPrior.Multiplier(snapshot.CalendarTiming, now);
        var nearCalEnd = CalendarEndPrior.IsNearScheduledEnd(snapshot.CalendarTiming, now);
        var appName = TrackedFamilyName ?? snapshot.TrackedFamilyName ?? "Call";

        // 1. Cross-app switch (e.g. Zoom -> Chrome Meet)
        if (TrackedFamilyKey is not null &&
            !_osPathSnoozedUntilInputReturns &&
            osAbsent &&
            snapshot.OtherActiveFamily is { } other &&
            !string.Equals(other.FamilyKey, TrackedFamilyKey, StringComparison.Ordinal) &&
            _otherFamilySince is { } otherSince)
        {
            var sustained = (now - otherSince).TotalSeconds;
            if (sustained + 1e-6 >= CrossAppSwitchSustainSeconds)
            {
                var suspectAt = _osAbsentSince ?? otherSince;
                var effectiveEndedAt = ClampedEffectiveEndedAt(suspectAt);
                return BeginConfirmation(
                    path: CallEndPath.CrossAppSwitch,
                    reason: new CallEndReason.SwitchedToNewCall(appName, other.AppName),
                    totalSeconds: CrossAppSwitchCountdownSeconds,
                    effectiveEndedAt: effectiveEndedAt,
                    sourceAppName: appName,
                    nextCallAppName: other.AppName,
                    now: now);
            }

            Phase = new CallEndPhase.SuspectEnding(CallEndPath.CrossAppSwitch, _osAbsentSince ?? otherSince);
            return new CallEndTransition.None();
        }

        // 2. Path 1A & Path 1B (OS Teardown)
        if (TrackedFamilyKey is not null &&
            !_osPathSnoozedUntilInputReturns &&
            osAbsent &&
            _osAbsentSince is { } absentSince)
        {
            var absentDuration = (now - absentSince).TotalSeconds;
            var hasBilateralFarewell =
                effectiveFarewell.Kind == FarewellStateKind.Bilateral &&
                effectiveFarewell.DetectedAt is { } bilateralAt &&
                (now - bilateralAt).TotalSeconds <= FarewellRecencyForPath1Seconds;

            var hasUnilateralFarewell =
                effectiveFarewell.Kind == FarewellStateKind.Unilateral &&
                effectiveFarewell.DetectedAt is { } unilateralAt &&
                (now - unilateralAt).TotalSeconds <= FarewellRecencyForPath1Seconds;

            var cameraVetoState = EvaluateCameraVetoForOSPath(snapshot, mutualSilence);
            switch (cameraVetoState)
            {
                case CameraVetoResult.Blocked:
                    // Camera hot while audio output still active (e.g. Zoom Disconnect Computer Audio with webcam on).
                    Phase = new CallEndPhase.SuspectEnding(
                        hasBilateralFarewell ? CallEndPath.OsFarewell : CallEndPath.OsStandard,
                        absentSince);
                    return new CallEndTransition.None();

                case CameraVetoResult.Capped capped:
                    {
                        var chosenPath = hasBilateralFarewell ? CallEndPath.OsFarewell : CallEndPath.OsStandard;
                        var countdown = hasBilateralFarewell ? Path1ACountdownSeconds : Path1BCountdownSeconds;
                        if (absentDuration + 1e-6 >= capped.RequiredSeconds && mutualSilence + 1e-6 >= capped.RequiredSeconds)
                        {
                            var effectiveEndedAt = ClampedEffectiveEndedAt(absentSince);
                            return BeginConfirmation(
                                path: chosenPath,
                                reason: new CallEndReason.OsCallEnded(appName),
                                totalSeconds: countdown,
                                effectiveEndedAt: effectiveEndedAt,
                                sourceAppName: appName,
                                nextCallAppName: null,
                                now: now);
                        }

                        Phase = new CallEndPhase.SuspectEnding(chosenPath, absentSince);
                        return new CallEndTransition.None();
                    }

                default:
                    {
                        if (hasBilateralFarewell)
                        {
                            if (absentDuration + 1e-6 >= Path1ADebounceSeconds)
                            {
                                var effectiveEndedAt = ClampedEffectiveEndedAt(absentSince);
                                return BeginConfirmation(
                                    path: CallEndPath.OsFarewell,
                                    reason: new CallEndReason.OsCallEnded(appName),
                                    totalSeconds: Path1ACountdownSeconds,
                                    effectiveEndedAt: effectiveEndedAt,
                                    sourceAppName: appName,
                                    nextCallAppName: null,
                                    now: now);
                            }

                            Phase = new CallEndPhase.SuspectEnding(CallEndPath.OsFarewell, absentSince);
                            return new CallEndTransition.None();
                        }

                        var debounceTarget = Path1BDebounceSeconds(
                            now,
                            snapshot,
                            nearCalEnd: nearCalEnd,
                            hasUnilateralFarewell: hasUnilateralFarewell);
                        if (absentDuration + 1e-6 >= debounceTarget)
                        {
                            var effectiveEndedAt = ClampedEffectiveEndedAt(absentSince);
                            return BeginConfirmation(
                                path: CallEndPath.OsStandard,
                                reason: new CallEndReason.OsCallEnded(appName),
                                totalSeconds: Path1BCountdownSeconds,
                                effectiveEndedAt: effectiveEndedAt,
                                sourceAppName: appName,
                                nextCallAppName: null,
                                now: now);
                        }

                        Phase = new CallEndPhase.SuspectEnding(CallEndPath.OsStandard, absentSince);
                        return new CallEndTransition.None();
                    }
            }
        }

        // Silence-driven paths (2A, 2B, 3A, 3B, unengaged 10m cap) respect the 5-minute silence snooze.
        var silenceSnoozed = IsSilenceSnoozed(now);
        if (!silenceSnoozed)
        {
            // 3. Path 2A (Lingering OS / Manual + Bilateral Farewell)
            if (HasObservedCallEngagement &&
                effectiveFarewell.Kind == FarewellStateKind.Bilateral &&
                effectiveFarewell.DetectedAt is { } bilateralFarewellAt &&
                (!_lastKnownCameraHot || TrackedFamilyKey is null))
            {
                var threshold = Clamp(Path2ABaseSilenceSeconds * mCal, Path2AClampRange);
                var postFarewellSilence = Math.Min(mutualSilence, Math.Max(0, (now - bilateralFarewellAt).TotalSeconds));
                if (postFarewellSilence + 1e-6 >= threshold)
                {
                    var effectiveEndedAt = ClampedEffectiveEndedAt(now);
                    return BeginConfirmation(
                        path: CallEndPath.FarewellBilateral,
                        reason: new CallEndReason.FarewellSilence(TrackedFamilyName),
                        totalSeconds: Path2ACountdownSeconds,
                        effectiveEndedAt: effectiveEndedAt,
                        sourceAppName: TrackedFamilyName,
                        nextCallAppName: null,
                        now: now);
                }

                if (postFarewellSilence > 0)
                {
                    Phase = new CallEndPhase.SuspectEnding(CallEndPath.FarewellBilateral, bilateralFarewellAt);
                    return new CallEndTransition.None();
                }
            }

            // 4. Path 2B (Lingering OS / Manual + Unilateral Farewell)
            if (HasObservedCallEngagement &&
                effectiveFarewell.Kind == FarewellStateKind.Unilateral &&
                effectiveFarewell.DetectedAt is { } unilateralFarewellAt &&
                !_lastKnownCameraHot)
            {
                var threshold = Clamp(Path2BBaseSilenceSeconds * mCal, Path2BClampRange);
                var postFarewellSilence = Math.Min(mutualSilence, Math.Max(0, (now - unilateralFarewellAt).TotalSeconds));
                if (postFarewellSilence + 1e-6 >= threshold)
                {
                    var effectiveEndedAt = ClampedEffectiveEndedAt(now);
                    return BeginConfirmation(
                        path: CallEndPath.FarewellUnilateral,
                        reason: new CallEndReason.FarewellSilence(TrackedFamilyName),
                        totalSeconds: Path2BCountdownSeconds,
                        effectiveEndedAt: effectiveEndedAt,
                        sourceAppName: TrackedFamilyName,
                        nextCallAppName: null,
                        now: now);
                }

                if (postFarewellSilence > 0)
                {
                    Phase = new CallEndPhase.SuspectEnding(CallEndPath.FarewellUnilateral, unilateralFarewellAt);
                    return new CallEndTransition.None();
                }
            }

            // 5. Path 3A (Deep Silence - Manual / No Attached OS App)
            if (TrackedFamilyKey is null && HasObservedCallEngagement)
            {
                var threshold = Clamp(Path3ABaseSilenceSeconds * mCal, Path3AClampRange);
                if (mutualSilence + 1e-6 >= threshold)
                {
                    var effectiveEndedAt = ClampedEffectiveEndedAt(now);
                    return BeginConfirmation(
                        path: CallEndPath.DeepSilenceManual,
                        reason: new CallEndReason.DeepSilence(null),
                        totalSeconds: Path3ACountdownSeconds,
                        effectiveEndedAt: effectiveEndedAt,
                        sourceAppName: null,
                        nextCallAppName: null,
                        now: now);
                }
            }

            // 6. Path 3B (Deep Silence - Tracked OS Still Active)
            if (TrackedFamilyKey is not null && HasObservedCallEngagement && !_lastKnownCameraHot)
            {
                var threshold = Path3BBaseSilenceSeconds * mCal;
                if (mutualSilence + 1e-6 >= threshold)
                {
                    var effectiveEndedAt = ClampedEffectiveEndedAt(now);
                    return BeginConfirmation(
                        path: CallEndPath.DeepSilenceTracked,
                        reason: new CallEndReason.DeepSilence(TrackedFamilyName),
                        totalSeconds: Path3BCountdownSeconds,
                        effectiveEndedAt: effectiveEndedAt,
                        sourceAppName: TrackedFamilyName,
                        nextCallAppName: null,
                        now: now);
                }
            }

            // 7. Unengaged Lobby 10-minute Idle Cap
            if (!HasObservedCallEngagement && (!_lastKnownCameraHot || TrackedFamilyKey is null))
            {
                if (mutualSilence + 1e-6 >= UnengagedIdleCapSeconds)
                {
                    var effectiveEndedAt = ClampedEffectiveEndedAt(now);
                    return BeginConfirmation(
                        path: CallEndPath.DeepSilenceUnengaged,
                        reason: new CallEndReason.DeepSilence(TrackedFamilyName),
                        totalSeconds: Path3BCountdownSeconds,
                        effectiveEndedAt: effectiveEndedAt,
                        sourceAppName: TrackedFamilyName,
                        nextCallAppName: null,
                        now: now);
                }
            }
        }

        Phase = IsAnySnoozeActive(now) ? new CallEndPhase.Snoozed() : new CallEndPhase.Monitoring();
        return new CallEndTransition.None();
    }

    // MARK: - Private Helpers

    private abstract record CameraVetoResult
    {
        public sealed record Clear : CameraVetoResult;

        public sealed record Capped(double RequiredSeconds) : CameraVetoResult;

        public sealed record Blocked : CameraVetoResult;
    }

    private CallEndTransition EnterRouteChangeImmunity(DateTimeOffset now)
    {
        // Wake always triggers audio device re-enumeration; never let wake route churn
        // cancel an active post-sleep countdown (only a genuinely reconnected call app cancels it).
        if (_confirmContext?.Path == CallEndPath.SystemSleep)
        {
            return new CallEndTransition.None();
        }

        var until = now.AddSeconds(RouteChangeImmunitySeconds);
        if (_graceHoldUntil is { } existing)
        {
            _graceHoldUntil = existing > until ? existing : until;
        }
        else
        {
            _graceHoldUntil = until;
        }

        var wasConfirming = _confirmContext is not null;
        _confirmContext = null;
        ClearOSTimers();
        Phase = new CallEndPhase.GraceHold(_graceHoldUntil ?? until);
        return wasConfirming ? new CallEndTransition.CancelPendingAutoEnd() : new CallEndTransition.None();
    }

    private void ClearOSTimers()
    {
        _inputAbsentSince = null;
        _osAbsentSince = null;
        _duplexOutputDroppedWhileInputAbsent = false;
        _otherFamilyKey = null;
        _otherFamilySince = null;
    }

    // Windows: returns the concrete case (CA1859); callers widen to CallEndTransition.
    private CallEndTransition.EnterPendingAutoEnd BeginConfirmation(
        CallEndPath path,
        CallEndReason reason,
        int totalSeconds,
        DateTimeOffset effectiveEndedAt,
        string? sourceAppName,
        string? nextCallAppName,
        DateTimeOffset now)
    {
        _graceHoldUntil = null;
        var clampedTotal = Math.Max(1, totalSeconds);
        var pending = new PendingAutoEnd(
            reason: reason,
            secondsRemaining: clampedTotal,
            totalSeconds: clampedTotal,
            effectiveEndedAt: effectiveEndedAt,
            sourceAppName: sourceAppName,
            nextCallAppName: nextCallAppName);
        _confirmContext = new ConfirmContext(
            Path: path,
            StartedAt: now,
            TotalSeconds: clampedTotal,
            EffectiveEndedAt: effectiveEndedAt,
            Reason: reason,
            SourceAppName: sourceAppName,
            NextCallAppName: nextCallAppName,
            CameraWasHotAtStart: _lastKnownCameraHot,
            LastReportedSecondsRemaining: clampedTotal,
            RemoteSpeechCountSinceStart: 0,
            FirstRemoteSpeechSinceStart: null);
        Phase = new CallEndPhase.ConfirmingEnd(path, now, clampedTotal);
        return new CallEndTransition.EnterPendingAutoEnd(pending);
    }

    private CallEndTransition EvaluateConfirmingEnd(
        DateTimeOffset now,
        CallEndSignalSnapshot snapshot,
        bool osAbsent,
        bool allowOSAutoCancel)
    {
        if (_confirmContext is not { } context)
        {
            return new CallEndTransition.None();
        }

        // Track sustained remote speech during confirmation for Path 2 auto-cancel.
        if (_lastObservedRemoteSpeechAt is { } remoteAt && remoteAt > context.StartedAt)
        {
            if (context.FirstRemoteSpeechSinceStart is null)
            {
                context.FirstRemoteSpeechSinceStart = remoteAt;
            }

            context.RemoteSpeechCountSinceStart += 1;
        }

        if (ShouldAutoCancelConfirmation(
            context,
            now,
            snapshot,
            osAbsent: osAbsent,
            allowOSAutoCancel: allowOSAutoCancel))
        {
            _confirmContext = null;
            ClearOSTimers();
            Phase = new CallEndPhase.Monitoring();
            return new CallEndTransition.CancelPendingAutoEnd();
        }

        var elapsed = Math.Max(0, (now - context.StartedAt).TotalSeconds);
        if (elapsed + 1e-6 >= context.TotalSeconds)
        {
            _confirmContext = null;
            Phase = new CallEndPhase.Ended();
            return new CallEndTransition.FinalizeCall(context.Reason, context.EffectiveEndedAt);
        }

        var remaining = Math.Max(1, (int)Math.Ceiling(context.TotalSeconds - elapsed - 1e-6));
        if (remaining != context.LastReportedSecondsRemaining)
        {
            context.LastReportedSecondsRemaining = remaining;
            _confirmContext = context;
            var pending = new PendingAutoEnd(
                reason: context.Reason,
                secondsRemaining: remaining,
                totalSeconds: context.TotalSeconds,
                effectiveEndedAt: context.EffectiveEndedAt,
                sourceAppName: context.SourceAppName,
                nextCallAppName: context.NextCallAppName);
            return new CallEndTransition.UpdatePendingAutoEnd(pending);
        }

        _confirmContext = context;
        return new CallEndTransition.None();
    }

    private readonly bool ShouldAutoCancelConfirmation(
        ConfirmContext context,
        DateTimeOffset now,
        CallEndSignalSnapshot snapshot,
        bool osAbsent,
        bool allowOSAutoCancel)
    {
        var cameraTurnedOn = _lastKnownCameraHot && !context.CameraWasHotAtStart;
        var remoteAdaptiveDuration = _remoteAdaptiveActiveSince is { } remoteSince ? Math.Max(0, (now - remoteSince).TotalSeconds) : 0;
        var localAdaptiveDuration = _localAdaptiveActiveSince is { } localSince ? Math.Max(0, (now - localSince).TotalSeconds) : 0;

        switch (context.Path)
        {
            case CallEndPath.AppTerminated:
                // Only cancel app-terminated countdown if the app relaunched and resumed input.
                return allowOSAutoCancel && snapshot.TrackedAnyInput;

            case CallEndPath.SystemSleep:
                // Cancel post-sleep countdown if the tracked call app reconnects audio IO after wake,
                // or (for manual/untracked sessions) if substantive speech resumes post-wake.
                if (TrackedFamilyKey is not null)
                {
                    return allowOSAutoCancel && snapshot.TrackedAnyInput;
                }

                if (_lastObservedSubstantiveSpeechAt is { } substantiveAfterWake && substantiveAfterWake > context.StartedAt)
                {
                    return true;
                }

                return false;

            case CallEndPath.OsFarewell:
            case CallEndPath.OsStandard:
            case CallEndPath.CrossAppSwitch:
                if (!allowOSAutoCancel)
                {
                    return false;
                }

                // Tracked OS family returning (or camera turning back on from off) cancels Path 1;
                // post-call YouTube audio/speech does NOT cancel Path 1.
                if (!osAbsent || snapshot.TrackedAnyInput)
                {
                    return true;
                }

                if (context.Path != CallEndPath.CrossAppSwitch && cameraTurnedOn)
                {
                    return true;
                }

                return false;

            case CallEndPath.FarewellBilateral:
            case CallEndPath.FarewellUnilateral:
                {
                    // Substantive speech, farewell invalidation, or sustained remote speech (>1.5s) cancels Path 2.
                    var effectiveFarewell = SanitizedFarewellState(snapshot);
                    if (effectiveFarewell.Kind == FarewellStateKind.None)
                    {
                        return true;
                    }

                    if (_lastObservedSubstantiveSpeechAt is { } substantiveAt && substantiveAt > context.StartedAt)
                    {
                        return true;
                    }

                    if (remoteAdaptiveDuration > SustainedAudioCancelSeconds)
                    {
                        return true;
                    }

                    if (context.FirstRemoteSpeechSinceStart is { } firstRemote &&
                        _lastObservedRemoteSpeechAt is { } latestRemote &&
                        (latestRemote - firstRemote).TotalSeconds > SustainedAudioCancelSeconds)
                    {
                        return true;
                    }

                    if (TrackedFamilyKey is not null && cameraTurnedOn)
                    {
                        return true;
                    }

                    return false;
                }

            case CallEndPath.DeepSilenceManual:
                // Any new speech or sustained adaptive RMS (>1.5s) cancels Path 3A.
                if (HasNewSpeech(context.StartedAt))
                {
                    return true;
                }

                if (remoteAdaptiveDuration > SustainedAudioCancelSeconds ||
                    localAdaptiveDuration > SustainedAudioCancelSeconds)
                {
                    return true;
                }

                return false;

            case CallEndPath.DeepSilenceTracked:
            case CallEndPath.DeepSilenceUnengaged:
                // Any new speech, sustained adaptive RMS (>1.5s), or camera turning on cancels Path 3B.
                if (HasNewSpeech(context.StartedAt))
                {
                    return true;
                }

                if (remoteAdaptiveDuration > SustainedAudioCancelSeconds ||
                    localAdaptiveDuration > SustainedAudioCancelSeconds)
                {
                    return true;
                }

                if (cameraTurnedOn)
                {
                    return true;
                }

                return false;

            default:
                throw new InvalidOperationException("Unknown CallEndPath case.");
        }
    }

    private readonly bool HasNewSpeech(DateTimeOffset boundary)
    {
        if (_lastObservedRemoteSpeechAt is { } remote && remote > boundary)
        {
            return true;
        }

        if (_lastObservedLocalSpeechAt is { } local && local > boundary)
        {
            return true;
        }

        if (_lastObservedSubstantiveSpeechAt is { } substantive && substantive > boundary)
        {
            return true;
        }

        return false;
    }

    private void UpdateEngagementAndActivity(DateTimeOffset now, CallEndSignalSnapshot snapshot)
    {
        if (snapshot.RemoteSegmentCount >= 1 || snapshot.TotalSegmentCount >= 2)
        {
            HasObservedCallEngagement = true;
        }

        if (snapshot.LastRemoteSpeechAt is { } remote)
        {
            _lastObservedRemoteSpeechAt = MaxDate(_lastObservedRemoteSpeechAt, remote);
        }

        if (snapshot.LastLocalSpeechAt is { } local)
        {
            _lastObservedLocalSpeechAt = MaxDate(_lastObservedLocalSpeechAt, local);
        }

        if (snapshot.LastSubstantiveSpeechAt is { } substantive)
        {
            _lastObservedSubstantiveSpeechAt = MaxDate(_lastObservedSubstantiveSpeechAt, substantive);
        }

        if (snapshot.FarewellState.DetectedAt is { } farewellAt)
        {
            _lastObservedFarewellAt = MaxDate(_lastObservedFarewellAt, farewellAt);
        }

        if (snapshot.RemoteAdaptiveAudioActive)
        {
            _remoteAdaptiveActiveSince ??= now;
            _lastAdaptiveAudioAt = MaxDate(_lastAdaptiveAudioAt, now);
        }
        else
        {
            _remoteAdaptiveActiveSince = null;
        }

        if (snapshot.LocalAdaptiveAudioActive)
        {
            _localAdaptiveActiveSince ??= now;
            _lastAdaptiveAudioAt = MaxDate(_lastAdaptiveAudioAt, now);
        }
        else
        {
            _localAdaptiveActiveSince = null;
        }
    }

    private void UpdateOtherFamilyTracking(DateTimeOffset now, CallEndSignalSnapshot snapshot)
    {
        if (snapshot.OtherActiveFamily is { } other &&
            !string.Equals(other.FamilyKey, TrackedFamilyKey, StringComparison.Ordinal))
        {
            if (string.Equals(_otherFamilyKey, other.FamilyKey, StringComparison.Ordinal))
            {
                _otherFamilySince ??= now;
            }
            else
            {
                _otherFamilyKey = other.FamilyKey;
                _otherFamilySince = now;
            }
        }
        else
        {
            _otherFamilyKey = null;
            _otherFamilySince = null;
        }
    }

    private bool ComputeIsTrackedOSAbsent(DateTimeOffset now, CallEndSignalSnapshot snapshot)
    {
        if (TrackedFamilyKey is null)
        {
            return false;
        }

        if (snapshot.TrackedAnyInput)
        {
            _duplexOutputDroppedWhileInputAbsent = false;
            return false;
        }

        if (!snapshot.TrackedAnyOutput)
        {
            if (!TrackedFamilyIsDedicated)
            {
                _duplexOutputDroppedWhileInputAbsent = true;
            }

            return true;
        }

        // Tracked app dropped input while output is still active (`!anyInput && anyOutput`).
        double remoteSilentSeconds;
        if (snapshot.RemoteAdaptiveAudioActive)
        {
            remoteSilentSeconds = 0;
        }
        else if (_lastObservedRemoteSpeechAt is { } lastRemote)
        {
            remoteSilentSeconds = Math.Max(0, (now - lastRemote).TotalSeconds);
        }
        else if (_inputAbsentSince is { } droppedAt)
        {
            remoteSilentSeconds = Math.Max(0, (now - droppedAt).TotalSeconds);
        }
        else
        {
            remoteSilentSeconds = 0;
        }

        if (TrackedFamilyIsDedicated)
        {
            return remoteSilentSeconds + 1e-6 >= DedicatedRemoteSilenceForInputOnlyDropSeconds;
        }

        // Duplex family (browsers, Slack, Discord, Signal, WhatsApp):
        // - Protect muted/listen-only WebRTC calls that stop the capture track while the other side
        //   is actively talking: require output to have dropped at least once while input was absent,
        //   OR a recent farewell, OR >= 12s of remote speech silence before treating input-only drop
        //   as OS-absent.
        // - Once output has dropped (e.g. user left Meet and then opened YouTube in Chrome), latch
        //   `duplexOutputDroppedWhileInputAbsent` until input returns so post-call media does not
        //   cancel call-end detection.
        if (_duplexOutputDroppedWhileInputAbsent)
        {
            return true;
        }

        var effectiveFarewell = SanitizedFarewellState(snapshot);
        var hasRecentFarewell =
            effectiveFarewell.DetectedAt is { } farewellAt &&
            (now - farewellAt).TotalSeconds <= FarewellRecencyForPath1Seconds;

        if (hasRecentFarewell || remoteSilentSeconds + 1e-6 >= DedicatedRemoteSilenceForInputOnlyDropSeconds)
        {
            _duplexOutputDroppedWhileInputAbsent = true;
            return true;
        }

        return false;
    }

    // Windows: `mutualSilence` is unused in the Swift body too; kept for 1:1 signature parity.
#pragma warning disable IDE0060 // Remove unused parameter
    private readonly CameraVetoResult EvaluateCameraVetoForOSPath(
        CallEndSignalSnapshot snapshot,
        double mutualSilence)
#pragma warning restore IDE0060
    {
        if (!_lastKnownCameraHot)
        {
            return new CameraVetoResult.Clear();
        }

        // Bounded camera veto: if both input & output are absent, cap veto at 30s of absence + mutual silence
        // so an always-on virtual camera (OBS/Camo) never blocks auto-end indefinitely.
        if (!snapshot.TrackedAnyInput && !snapshot.TrackedAnyOutput)
        {
            return new CameraVetoResult.Capped(CameraVetoCapSeconds);
        }

        return new CameraVetoResult.Blocked();
    }

    private readonly double Path1BDebounceSeconds(
        DateTimeOffset now,
        CallEndSignalSnapshot snapshot,
        bool nearCalEnd,
        bool hasUnilateralFarewell)
    {
        if (!TrackedFamilyIsDedicated &&
            snapshot.TrackedAnyOutput &&
            !hasUnilateralFarewell &&
            IsLiveRemoteSpeech(now, snapshot))
        {
            return Path1BDuplexLiveSpeechDebounceSeconds;
        }

        if (nearCalEnd || hasUnilateralFarewell)
        {
            return Path1BAcceleratedDebounceSeconds;
        }

        return Path1BBaseDebounceSeconds;
    }

    private readonly bool IsLiveRemoteSpeech(DateTimeOffset now, CallEndSignalSnapshot snapshot)
    {
        if (snapshot.RemoteAdaptiveAudioActive)
        {
            return true;
        }

        if (_lastObservedRemoteSpeechAt is { } lastRemote &&
            (now - lastRemote).TotalSeconds <= DuplexLiveRemoteSpeechRecencySeconds)
        {
            return true;
        }

        return false;
    }

    private readonly FarewellState SanitizedFarewellState(CallEndSignalSnapshot snapshot)
    {
        var state = snapshot.FarewellState;
        switch (state.Kind)
        {
            case FarewellStateKind.None:
                return FarewellState.None;

            case FarewellStateKind.Bilateral:
                return state;

            default:
                // Never let a `.localMic`-only farewell act as valid unilateral when `.remoteSystem`
                // continued speaking afterwards (e.g. "bye honey" in the room during an active call).
                if (state.Channel == AudioChannel.LocalMic &&
                    _lastObservedRemoteSpeechAt is { } lastRemote &&
                    state.DetectedAt is { } farewellAt &&
                    lastRemote > farewellAt)
                {
                    return FarewellState.None;
                }

                return state;
        }
    }

    private readonly double ComputeMutualSilence(
        DateTimeOffset now,
        CallEndSignalSnapshot snapshot,
        FarewellState effectiveFarewell)
    {
        if (snapshot.RemoteAdaptiveAudioActive || snapshot.LocalAdaptiveAudioActive)
        {
            return 0;
        }

        var latestActivity = MaxDate(
            LatestCommittedSpeechAt(),
            MaxDate(_lastAdaptiveAudioAt, effectiveFarewell.DetectedAt));

        if (latestActivity is { } latest)
        {
            return Math.Max(0, (now - latest).TotalSeconds);
        }

        return Math.Max(0, (now - SessionStartedAt).TotalSeconds);
    }

    private readonly DateTimeOffset? LatestCommittedSpeechAt() =>
        MaxDate(
            MaxDate(_lastObservedRemoteSpeechAt, _lastObservedLocalSpeechAt),
            MaxDate(_lastObservedSubstantiveSpeechAt, _lastObservedFarewellAt));

    private readonly DateTimeOffset ClampedEffectiveEndedAt(DateTimeOffset suspectEnteredAt)
    {
        var preSuspectActivity = _osAbsentSince is not null ? _lastActivityBeforeSuspect : null;
        var lastActivity = preSuspectActivity ?? LatestCommittedSpeechAt() ?? _lastActivityBeforeSuspect ?? _lastAdaptiveAudioAt;
        var baseline = Max(lastActivity ?? SessionStartedAt, SessionStartedAt);
        return Min(baseline, Max(suspectEnteredAt, SessionStartedAt));
    }

    private readonly DateTimeOffset SleepEffectiveEndedAt(DateTimeOffset sleepStartedAt)
    {
        var lastActivity = LatestCommittedSpeechAt() ?? _lastAdaptiveAudioAt;
        if (lastActivity is { } activity)
        {
            return Max(SessionStartedAt, Min(sleepStartedAt, activity));
        }

        return Max(SessionStartedAt, sleepStartedAt);
    }

    private readonly bool IsSilenceSnoozed(DateTimeOffset now)
    {
        if (_silenceSnoozedUntil is not { } until)
        {
            return false;
        }

        return now < until;
    }

    private readonly bool IsAnySnoozeActive(DateTimeOffset now) =>
        _osPathSnoozedUntilInputReturns || IsSilenceSnoozed(now);

    private static DateTimeOffset? MaxDate(DateTimeOffset? lhs, DateTimeOffset? rhs) => (lhs, rhs) switch
    {
        (null, null) => null,
        ({ } a, null) => a,
        (null, { } b) => b,
        ({ } a, { } b) => Max(a, b),
    };

    private static double Clamp(double value, (double Lower, double Upper) range) =>
        Math.Min(Math.Max(value, range.Lower), range.Upper);

    // Windows: Swift `max`/`min` on `Date`; DateTimeOffset compares by UTC instant.
    private static DateTimeOffset Max(DateTimeOffset a, DateTimeOffset b) => a >= b ? a : b;

    private static DateTimeOffset Min(DateTimeOffset a, DateTimeOffset b) => a <= b ? a : b;
}
