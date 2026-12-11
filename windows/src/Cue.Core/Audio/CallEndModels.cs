// Ported from macos/Sources/CueCore/Audio/CallEndModels.swift @ upstream 3c93cab

namespace Cue.Core.Audio;

// MARK: - Supporting Public Types

/// <summary>
/// Provenance of a Cue listening session.
/// Windows: the Swift enum with payloads is an abstract record with nested cases
/// (<see cref="AutoDetected"/>, <see cref="Manual"/>) so <c>switch</c> pattern matching mirrors Swift.
/// </summary>
public abstract record SessionOrigin
{
    private SessionOrigin()
    {
    }

    public sealed record AutoDetected(string FamilyKey, string AppName, bool IsDedicated) : SessionOrigin;

    public sealed record Manual : SessionOrigin;
}

/// <summary>Reason a live call session is ending or was automatically finalized.</summary>
public abstract record CallEndReason
{
    private CallEndReason()
    {
    }

    public sealed record OsCallEnded(string AppName) : CallEndReason;

    public sealed record AppTerminated(string AppName) : CallEndReason;

    public sealed record FarewellSilence(string? AppName) : CallEndReason;

    public sealed record DeepSilence(string? AppName) : CallEndReason;

    public sealed record SystemSleep : CallEndReason;

    public sealed record SwitchedToNewCall(string PreviousApp, string NextApp) : CallEndReason;

    /// <summary>Concise caption shown on <c>HUDPostCallView</c> after an automatic save.</summary>
    public string BadgeLabel => this switch
    {
        OsCallEnded r => $"AUTO-SAVED \u00B7 {r.AppName} ended",
        AppTerminated r => $"AUTO-SAVED \u00B7 {r.AppName} closed",
        FarewellSilence r when !string.IsNullOrEmpty(r.AppName) => $"AUTO-SAVED \u00B7 {r.AppName} wrapped up",
        FarewellSilence => "AUTO-SAVED \u00B7 Call wrapped up",
        DeepSilence r when !string.IsNullOrEmpty(r.AppName) => $"AUTO-SAVED \u00B7 {r.AppName} quiet",
        DeepSilence => "AUTO-SAVED \u00B7 Call went quiet",
        // Windows: PC wording (replaces macOS wording upstream).
        SystemSleep => "AUTO-SAVED \u00B7 PC slept",
        SwitchedToNewCall r => $"AUTO-SAVED \u00B7 Switched from {r.PreviousApp}",
        _ => throw new InvalidOperationException("Unknown CallEndReason case."),
    };

    /// <summary>Headline shown during the reversible soft-pause countdown banner.</summary>
    public string CountdownTitle => this switch
    {
        OsCallEnded r => $"{r.AppName} call ended",
        AppTerminated r => $"{r.AppName} closed",
        FarewellSilence r when !string.IsNullOrEmpty(r.AppName) => $"{r.AppName} call wrapped up",
        FarewellSilence => "Call wrapped up",
        DeepSilence => "Call went quiet",
        // Windows: PC wording (replaces macOS wording upstream).
        SystemSleep => "PC went to sleep",
        SwitchedToNewCall r => $"Switching to {r.NextApp}",
        _ => throw new InvalidOperationException("Unknown CallEndReason case."),
    };
}

/// <summary>Active soft-pause countdown state displayed to the user before automatic finalization.</summary>
public sealed record PendingAutoEnd
{
    public PendingAutoEnd(
        CallEndReason reason,
        int secondsRemaining,
        int totalSeconds,
        DateTimeOffset effectiveEndedAt,
        string? sourceAppName = null,
        string? nextCallAppName = null)
    {
        Reason = reason;
        SecondsRemaining = secondsRemaining;
        TotalSeconds = totalSeconds;
        EffectiveEndedAt = effectiveEndedAt;
        SourceAppName = sourceAppName;
        NextCallAppName = nextCallAppName;
    }

    public CallEndReason Reason { get; }

    public int SecondsRemaining { get; }

    public int TotalSeconds { get; }

    public DateTimeOffset EffectiveEndedAt { get; }

    public string? SourceAppName { get; }

    public string? NextCallAppName { get; }
}

/// <summary>Pure timing and eligibility metadata extracted from the active calendar meeting.</summary>
public sealed record CalendarMeetingTiming
{
    public CalendarMeetingTiming(
        DateTimeOffset startDate,
        DateTimeOffset endDate,
        bool isAllDay,
        bool hasExternalAttendees,
        bool hasVideoConferenceLink)
    {
        StartDate = startDate;
        EndDate = endDate;
        IsAllDay = isAllDay;
        HasExternalAttendees = hasExternalAttendees;
        HasVideoConferenceLink = hasVideoConferenceLink;
    }

    public DateTimeOffset StartDate { get; }

    public DateTimeOffset EndDate { get; }

    public bool IsAllDay { get; }

    public bool HasExternalAttendees { get; }

    public bool HasVideoConferenceLink { get; }
}

/// <summary>
/// Soft timeout multiplier derived from the active calendar meeting schedule.
/// Never acts as a hard cutoff.
/// </summary>
public static class CalendarEndPrior
{
    public const double MinimumEligibleDuration = 10 * 60;
    public const double MaximumEligibleDuration = 180 * 60;

    public static bool IsEligible(CalendarMeetingTiming timing)
    {
        ArgumentNullException.ThrowIfNull(timing);
        if (timing.IsAllDay)
        {
            return false;
        }

        var duration = (timing.EndDate - timing.StartDate).TotalSeconds;
        if (!(duration >= MinimumEligibleDuration && duration <= MaximumEligibleDuration))
        {
            return false;
        }

        return timing.HasExternalAttendees || timing.HasVideoConferenceLink;
    }

    public static double Multiplier(CalendarMeetingTiming? timing, DateTimeOffset now)
    {
        if (timing is null || !IsEligible(timing))
        {
            return 1.0;
        }

        var delta = (now - timing.EndDate).TotalSeconds;
        if (delta < -5 * 60)
        {
            return 1.25;
        }
        else if (delta <= 10 * 60)
        {
            return 0.75;
        }
        else
        {
            return 0.85;
        }
    }

    public static bool IsNearScheduledEnd(CalendarMeetingTiming? timing, DateTimeOffset now)
    {
        if (timing is null || !IsEligible(timing))
        {
            return false;
        }

        var delta = (now - timing.EndDate).TotalSeconds;
        return delta >= -5 * 60 && delta <= 10 * 60;
    }
}

/// <summary>
/// Lightweight rolling adaptive-floor RMS activity gate on normalized <c>[0, 1]</c> levels.
/// Tracks the minimum energy across ~5 seconds of 250ms buckets so steady ambient noise (fans,
/// HVAC, room tone) adapts into the floor while sustained bursts (<c>&gt;= 300ms</c>) well above the floor
/// act as a non-STT safety veto against premature silence detection.
/// Swift value type with <c>mutating</c> methods: keep it in a variable or non-readonly field.
/// Windows: buckets live in an immutable <see cref="EquatableArray{T}"/> rebuilt on change, so copies of the
/// struct never share mutable state (Swift array value semantics).
/// </summary>
public record struct AdaptiveRMSActivityGate
{
    private readonly record struct FloorBucket(DateTimeOffset Start, double MinLevel);

    public const double FloorWindowSeconds = 5.0;
    public const double BucketDurationSeconds = 0.25;
    public const double SustainedDurationSeconds = 0.30;
    public const double MinimumNoiseFloor = 0.005;
    public const double FloorMultiplier = 2.2;
    public const double MinimumAbsoluteMargin = 0.03;

    private Models.EquatableArray<FloorBucket> _buckets;
    private DateTimeOffset? _aboveFloorSince;

    public AdaptiveRMSActivityGate()
    {
    }

    public bool IsActive { get; private set; }

    /// <summary>Current estimated rolling noise floor in <c>[MinimumNoiseFloor, 1.0]</c>.</summary>
    public readonly double NoiseFloor
    {
        get
        {
            if (_buckets.IsEmpty)
            {
                return MinimumNoiseFloor;
            }

            var minBucket = _buckets.Min(b => b.MinLevel);
            return Math.Max(MinimumNoiseFloor, minBucket);
        }
    }

    /// <summary>Current energy threshold required to count as active speech/sound above ambient noise.</summary>
    public readonly double ActiveThreshold
    {
        get
        {
            var floor = NoiseFloor;
            return Math.Max(floor * FloorMultiplier, floor + MinimumAbsoluteMargin);
        }
    }

    /// <summary>
    /// Ingests a normalized RMS level in <c>[0, 1]</c> at <paramref name="timestamp"/> and returns whether sustained
    /// above-floor activity is currently detected.
    /// </summary>
    public bool Ingest(float level, DateTimeOffset timestamp)
    {
        var clamped = float.IsFinite(level) ? Math.Max(0.0, Math.Min(1.0, (double)level)) : 0.0;

        // Drop buckets older than the 5-second rolling noise-floor window.
        var cutoff = timestamp.AddSeconds(-FloorWindowSeconds);
        var buckets = _buckets.Where(b => !(b.Start < cutoff)).ToList();

        if (buckets.Count > 0 && (timestamp - buckets[^1].Start).TotalSeconds < BucketDurationSeconds)
        {
            var last = buckets[^1];
            buckets[^1] = last with { MinLevel = Math.Min(last.MinLevel, clamped) };
        }
        else
        {
            buckets.Add(new FloorBucket(timestamp, clamped));
        }

        _buckets = buckets;

        var threshold = ActiveThreshold;
        if (clamped >= threshold)
        {
            if (_aboveFloorSince is { } started)
            {
                IsActive = (timestamp - started).TotalSeconds + 1e-6 >= SustainedDurationSeconds;
            }
            else
            {
                _aboveFloorSince = timestamp;
                IsActive = false;
            }
        }
        else
        {
            _aboveFloorSince = null;
            IsActive = false;
        }

        return IsActive;
    }

    public void Reset()
    {
        _buckets = default;
        _aboveFloorSince = null;
        IsActive = false;
    }
}

/// <summary>Another active call app family observed alongside the currently tracked session.</summary>
public sealed record OtherActiveCallFamily
{
    public OtherActiveCallFamily(string familyKey, string appName, bool isDedicated)
    {
        FamilyKey = familyKey;
        AppName = appName;
        IsDedicated = isDedicated;
    }

    public string FamilyKey { get; }

    public string AppName { get; }

    public bool IsDedicated { get; }
}

/// <summary>Snapshot of OS audio, camera, speech, farewell, and calendar signals fed into <see cref="CallEndStateMachine"/>.</summary>
public record struct CallEndSignalSnapshot
{
    public CallEndSignalSnapshot(
        string? trackedFamilyKey = null,
        string? trackedFamilyName = null,
        bool trackedFamilyIsDedicated = false,
        bool trackedAnyInput = false,
        bool trackedAnyOutput = false,
        bool? cameraHot = null,
        bool isCoreAudioError = false,
        OtherActiveCallFamily? otherActiveFamily = null,
        DateTimeOffset? lastRemoteSpeechAt = null,
        DateTimeOffset? lastLocalSpeechAt = null,
        DateTimeOffset? lastSubstantiveSpeechAt = null,
        bool remoteAdaptiveAudioActive = false,
        bool localAdaptiveAudioActive = false,
        int remoteSegmentCount = 0,
        int totalSegmentCount = 0,
        FarewellState farewellState = default,
        CalendarMeetingTiming? calendarTiming = null)
    {
        TrackedFamilyKey = trackedFamilyKey;
        TrackedFamilyName = trackedFamilyName;
        TrackedFamilyIsDedicated = trackedFamilyIsDedicated;
        TrackedAnyInput = trackedAnyInput;
        TrackedAnyOutput = trackedAnyOutput;
        CameraHot = cameraHot;
        IsCoreAudioError = isCoreAudioError;
        OtherActiveFamily = otherActiveFamily;
        LastRemoteSpeechAt = lastRemoteSpeechAt;
        LastLocalSpeechAt = lastLocalSpeechAt;
        LastSubstantiveSpeechAt = lastSubstantiveSpeechAt;
        RemoteAdaptiveAudioActive = remoteAdaptiveAudioActive;
        LocalAdaptiveAudioActive = localAdaptiveAudioActive;
        RemoteSegmentCount = remoteSegmentCount;
        TotalSegmentCount = totalSegmentCount;
        FarewellState = farewellState;
        CalendarTiming = calendarTiming;
    }

    public string? TrackedFamilyKey { get; set; }

    public string? TrackedFamilyName { get; set; }

    public bool TrackedFamilyIsDedicated { get; set; }

    public bool TrackedAnyInput { get; set; }

    public bool TrackedAnyOutput { get; set; }

    public bool? CameraHot { get; set; }

    public bool IsCoreAudioError { get; set; }

    public OtherActiveCallFamily? OtherActiveFamily { get; set; }

    public DateTimeOffset? LastRemoteSpeechAt { get; set; }

    public DateTimeOffset? LastLocalSpeechAt { get; set; }

    public DateTimeOffset? LastSubstantiveSpeechAt { get; set; }

    public bool RemoteAdaptiveAudioActive { get; set; }

    public bool LocalAdaptiveAudioActive { get; set; }

    public int RemoteSegmentCount { get; set; }

    public int TotalSegmentCount { get; set; }

    public FarewellState FarewellState { get; set; }

    public CalendarMeetingTiming? CalendarTiming { get; set; }
}

/// <summary>Asynchronous lifecycle or user interaction events delivered to <see cref="CallEndStateMachine"/>.</summary>
public abstract record CallEndEvent
{
    private CallEndEvent()
    {
    }

    public sealed record RouteOrAudioConfigChanged : CallEndEvent;

    public sealed record TrackedAppTerminated(string AppName) : CallEndEvent;

    public sealed record SystemWillSleep : CallEndEvent;

    public sealed record SystemDidWake(double SleepDuration, bool TrackedOSAbsentOnWake) : CallEndEvent;

    public sealed record UserKeepListening : CallEndEvent;

    public sealed record UserEndNow : CallEndEvent;

    public sealed record LateBindFamily(string FamilyKey, string AppName, bool IsDedicated) : CallEndEvent;
}

/// <summary>Action emitted by <see cref="CallEndStateMachine"/> after evaluating a signal snapshot or event.</summary>
public abstract record CallEndTransition
{
    private CallEndTransition()
    {
    }

    public sealed record None : CallEndTransition;

    public sealed record EnterPendingAutoEnd(PendingAutoEnd Pending) : CallEndTransition;

    public sealed record UpdatePendingAutoEnd(PendingAutoEnd Pending) : CallEndTransition;

    public sealed record CancelPendingAutoEnd : CallEndTransition;

    public sealed record FinalizeCall(CallEndReason Reason, DateTimeOffset EffectiveEndedAt) : CallEndTransition;
}

/// <summary>Classification of the detection path driving suspect/confirming states.</summary>
public enum CallEndPath
{
    CrossAppSwitch,
    AppTerminated,
    SystemSleep,
    OsFarewell,
    OsStandard,
    FarewellBilateral,
    FarewellUnilateral,
    DeepSilenceManual,
    DeepSilenceTracked,
    DeepSilenceUnengaged,
}

public static class CallEndPathExtensions
{
    extension(CallEndPath path)
    {
        internal bool IsOSDriven => path switch
        {
            CallEndPath.CrossAppSwitch or CallEndPath.AppTerminated or CallEndPath.SystemSleep
                or CallEndPath.OsFarewell or CallEndPath.OsStandard => true,
            _ => false,
        };
    }
}

/// <summary>Observable high-level phase of <see cref="CallEndStateMachine"/>.</summary>
public abstract record CallEndPhase
{
    private CallEndPhase()
    {
    }

    public sealed record GraceHold(DateTimeOffset Until) : CallEndPhase;

    public sealed record Monitoring : CallEndPhase;

    public sealed record SuspectEnding(CallEndPath Path, DateTimeOffset Since) : CallEndPhase;

    public sealed record ConfirmingEnd(CallEndPath Path, DateTimeOffset StartedAt, int TotalSeconds) : CallEndPhase;

    public sealed record Snoozed : CallEndPhase;

    public sealed record Ended : CallEndPhase;
}
