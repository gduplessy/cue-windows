// Ported from macos/Sources/CueCore/Audio/CallDetector.swift @ upstream 3c93cab
// Windows: the family table lives in AppFamilies.cs; NSWorkspace observers are the injected ISystemEvents; the
// currentAudioProcessSnapshots / isAnyInputAudioDeviceRunning / isAnyCameraRunning statics are not ported
// (platform queries belong to the inspector).

using System.Globalization;
using Cue.Core.Logging;
using Cue.Core.Models;

namespace Cue.Core.Audio;

/// <summary>
/// Operating mode for <see cref="CallDetector"/>.
/// Windows: the Swift enum with payloads is an abstract record with nested cases.
/// </summary>
public abstract record CallDetectorMode
{
    private CallDetectorMode()
    {
    }

    /// <summary>Watches for newly started calls while Cue is idle.</summary>
    public sealed record IdleDiscovery : CallDetectorMode;

    /// <summary>Keeps polling during a live Cue session to emit monitoring snapshots for auto-end detection.</summary>
    public sealed record ActiveMonitoring(string? TrackedFamilyKey) : CallDetectorMode;
}

/// <summary>Public metadata for a recognized conferencing/browser app family.</summary>
public sealed record AppFamilyInfo(string FamilyKey, string DisplayName, bool IsDedicated);

/// <summary>Per-poll audio + camera presence snapshot emitted while in active-monitoring mode.</summary>
public sealed record ActiveCallMonitoringSnapshot(
    string? TrackedFamilyKey,
    string? TrackedFamilyName,
    bool TrackedFamilyIsDedicated,
    bool TrackedAnyInput,
    bool TrackedAnyOutput,
    bool? CameraHot,
    DetectedCall? OtherActiveCall,
    bool IsCoreAudioError);

/// <summary>
/// Windows: stands in for Swift's <c>@MainActor</c>. One process-wide re-entrant lock serializes
/// <see cref="CallDetector"/> and <see cref="CallEndMonitor"/>, including their callbacks, so the two can call
/// into each other from any thread without lock-order inversion. Callbacks run while it is held: they must not
/// block on another thread (post to the UI thread, never synchronously send).
/// </summary>
internal static class CallMonitoringGate
{
    public static readonly Lock Instance = new();
}

/// <summary>
/// Monitors per-process audio activity + camera state to detect when the user joins or leaves a video or audio
/// call without triggering on dictation, transcription, or recording utilities.
/// </summary>
public sealed class CallDetector : IDisposable
{
    private const int RequiredConsecutivePolls = 2;
    private const double DismissalCooldownSeconds = 15 * 60;
    private const double PostWakeSettleSeconds = 2.0;

    private readonly record struct FamilyAggregate(
        bool AnyInput,
        bool AnyOutput,
        int? MainPid,
        int? InputPid,
        int FirstPid);

    private readonly IAudioProcessInspecting _inspector;
    private readonly double _pollIntervalSeconds;
    private readonly Func<DateTimeOffset> _nowProvider;
    private readonly ISystemEvents? _systemEvents;
    private readonly CueLogger? _log;
    // Windows: pid -> app id of the tracked family's processes registered with ISystemEvents.
    private readonly Dictionary<int, string> _watchedProcesses = [];

    private CancellationTokenSource? _pollCancellation;
    private ulong _lifecycleGeneration;
    private ulong _pollSnapshotGeneration;
    private bool _isPollInFlight;
    private bool _observersInstalled;
    private string? _activeCallKey;
    private string? _pendingCallKey;
    private int _pendingCallPolls;
    private int _consecutiveNoCallPolls;
    private int _consecutiveInspectionErrors;
    private bool _lastKnownCameraHot;
    private string? _lastDismissedKey;
    private DateTimeOffset? _lastDismissedAt;
    private DateTimeOffset? _wakeSettleUntil;
    private DateTimeOffset? _sleepStartedAt;

    public CallDetector(
        IAudioProcessInspecting inspector,
        double pollIntervalSeconds = 2.0,
        Func<DateTimeOffset>? nowProvider = null,
        ISystemEvents? systemEvents = null,
        CueLogger? log = null)
    {
        ArgumentNullException.ThrowIfNull(inspector);
        _inspector = inspector;
        _pollIntervalSeconds = Math.Max(0.05, pollIntervalSeconds);
        _nowProvider = nowProvider ?? (() => DateTimeOffset.UtcNow);
        _systemEvents = systemEvents;
        _log = log;
    }

    public DetectedCall? DetectedCall { get; private set; }

    public bool IsMonitoring { get; private set; }

    public bool IsRunning => IsMonitoring;

    public CallDetectorMode Mode { get; private set; } = new CallDetectorMode.IdleDiscovery();

    public Action<DetectedCall>? OnCallDetected { get; set; }

    public Action? OnCallEnded { get; set; }

    public Action<ActiveCallMonitoringSnapshot>? OnMonitoringSnapshot { get; set; }

    public Action<string>? OnTrackedAppTerminated { get; set; }

    public Action<DateTimeOffset>? OnSystemWillSleep { get; set; }

    public Action<DateTimeOffset, double>? OnSystemDidWake { get; set; }

    private CueLogger Log => _log ?? CueLogger.Shared;

    /// <summary>
    /// Transitions between idle call-start discovery and active-session monitoring. Clears stale discovery state
    /// on transition. Pass <paramref name="preserveActiveCallKey"/> when returning to idle discovery while the
    /// call app may still be active, so the start banner does not immediately reappear for the same session.
    /// </summary>
    public void SetMode(CallDetectorMode newMode, string? preserveActiveCallKey = null)
    {
        ArgumentNullException.ThrowIfNull(newMode);
        lock (CallMonitoringGate.Instance)
        {
            if (newMode is CallDetectorMode.ActiveMonitoring active)
            {
                Mode = new CallDetectorMode.ActiveMonitoring(NormalizeTrackedFamilyKey(active.TrackedFamilyKey));
                _activeCallKey = null;
            }
            else
            {
                Mode = new CallDetectorMode.IdleDiscovery();
                _activeCallKey = NormalizeTrackedFamilyKey(preserveActiveCallKey);
            }

            _watchedProcesses.Clear();
            DetectedCall = null;
            ResetDebounceState();
        }
    }

    /// <summary>Binds (or clears) the tracked app family while in active-monitoring mode.</summary>
    public void BindTrackedFamily(string? familyKey)
    {
        lock (CallMonitoringGate.Instance)
        {
            if (Mode is not CallDetectorMode.ActiveMonitoring)
            {
                return;
            }

            Mode = new CallDetectorMode.ActiveMonitoring(NormalizeTrackedFamilyKey(familyKey));
            _watchedProcesses.Clear();
        }
    }

    /// <summary>Backward-compatible helper toggling between active monitoring and idle discovery.</summary>
    public void SetCueSessionActive(bool active)
    {
        lock (CallMonitoringGate.Instance)
        {
            if (active)
            {
                var inferredKey = _activeCallKey ?? DetectedCall?.BundleID;
                SetMode(new CallDetectorMode.ActiveMonitoring(inferredKey));
            }
            else
            {
                SetMode(new CallDetectorMode.IdleDiscovery());
            }
        }
    }

    public void DismissCurrentDetection()
    {
        lock (CallMonitoringGate.Instance)
        {
            _lastDismissedKey = _activeCallKey;
            _lastDismissedAt = _nowProvider();
            DetectedCall = null;
        }
    }

    public void ResetDebounceState()
    {
        lock (CallMonitoringGate.Instance)
        {
            _pendingCallKey = null;
            _pendingCallPolls = 0;
            _consecutiveNoCallPolls = 0;
            _consecutiveInspectionErrors = 0;
        }
    }

    public void Start()
    {
        lock (CallMonitoringGate.Instance)
        {
            if (IsMonitoring)
            {
                return;
            }

            IsMonitoring = true;
            unchecked
            {
                _lifecycleGeneration++;
            }

            InstallObservers();
            _pollCancellation = new CancellationTokenSource();
            var expectedGeneration = _lifecycleGeneration;
            var token = _pollCancellation.Token;
            _ = Task.Run(() => PollLoopAsync(expectedGeneration, token), CancellationToken.None);
        }
    }

    public void Stop()
    {
        lock (CallMonitoringGate.Instance)
        {
            unchecked
            {
                _lifecycleGeneration++;
            }

            IsMonitoring = false;
            _pollCancellation?.Cancel();
            _pollCancellation?.Dispose();
            _pollCancellation = null;
            RemoveObservers();
            _watchedProcesses.Clear();
            _wakeSettleUntil = null;
            _sleepStartedAt = null;
            _activeCallKey = null;
            DetectedCall = null;
            ResetDebounceState();
        }
    }

    public void Dispose() => Stop();

    /// <summary>Executes a single non-overlapping inspection poll and updates detector state.</summary>
    public async Task PollOnceAsync()
    {
        ulong expectedGeneration;
        ulong expectedSnapshotGeneration;
        lock (CallMonitoringGate.Instance)
        {
            if (_isPollInFlight)
            {
                return;
            }

            if (Mode is CallDetectorMode.IdleDiscovery && _wakeSettleUntil is { } settleUntil)
            {
                if (_nowProvider() < settleUntil)
                {
                    return;
                }

                _wakeSettleUntil = null;
            }

            _isPollInFlight = true;
            expectedGeneration = _lifecycleGeneration;
            expectedSnapshotGeneration = _pollSnapshotGeneration;
        }

        try
        {
            var rawSnapshot = await _inspector.CaptureSnapshotAsync().ConfigureAwait(false);
            List<int>? pidsToWatch = null;
            lock (CallMonitoringGate.Instance)
            {
                if (_lifecycleGeneration != expectedGeneration || _pollSnapshotGeneration != expectedSnapshotGeneration)
                {
                    return;
                }

                if (rawSnapshot.CameraHot is { } cameraHot)
                {
                    _lastKnownCameraHot = cameraHot;
                }

                if (Mode is CallDetectorMode.ActiveMonitoring active)
                {
                    pidsToWatch = ProcessActiveMonitoringPoll(active.TrackedFamilyKey, rawSnapshot);
                }
                else
                {
                    ProcessIdleDiscoveryPoll(rawSnapshot);
                }
            }

            if (pidsToWatch is not null && _systemEvents is not null)
            {
                foreach (var pid in pidsToWatch)
                {
                    _systemEvents.WatchProcess(pid);
                }
            }
        }
        finally
        {
            lock (CallMonitoringGate.Instance)
            {
                _isPollInFlight = false;
            }
        }
    }

    internal void HandleSystemSleep()
    {
        lock (CallMonitoringGate.Instance)
        {
            var now = _nowProvider();
            _sleepStartedAt = now;
            ResetDebounceState();
            Log.Info("call-detector", "System entering sleep; cleared pending call-detection debounce state");
            OnSystemWillSleep?.Invoke(now);
        }
    }

    /// <param name="reportedSleepDuration">Windows: the OS-side duration, used only if the sleep was not seen.</param>
    internal void HandleSystemWake(double reportedSleepDuration = 0)
    {
        lock (CallMonitoringGate.Instance)
        {
            var now = _nowProvider();
            var sleepDuration = _sleepStartedAt is { } started
                ? Math.Max(0, (now - started).TotalSeconds)
                : Math.Max(0, reportedSleepDuration);
            _sleepStartedAt = null;
            ResetDebounceState();
            _wakeSettleUntil = now.AddSeconds(PostWakeSettleSeconds);
            Log.Info(
                "call-detector",
                string.Create(CultureInfo.InvariantCulture, $"System woke from sleep (duration={sleepDuration:F1}s); reset stale call-detection debounce counters"));
            OnSystemDidWake?.Invoke(now, sleepDuration);
        }
    }

    internal void HandleApplicationTerminated(string appId)
    {
        ArgumentNullException.ThrowIfNull(appId);
        lock (CallMonitoringGate.Instance)
        {
            if (Mode is not CallDetectorMode.ActiveMonitoring { TrackedFamilyKey: { } trackedFamilyKey })
            {
                return;
            }

            var normalized = appId.Trim().ToLowerInvariant();
            if (normalized.Length == 0)
            {
                return;
            }

            // Ignore sub-process/helper exits (e.g. Chrome renderer helpers, Zoom CptHost) and browser PWA
            // wrappers so only main application termination fires instant quit detection.
            if (AppFamilies.HelperSubstrings.Any(marker => normalized.Contains(marker, StringComparison.Ordinal)))
            {
                return;
            }

            var trackedLower = trackedFamilyKey.ToLowerInvariant();
            // Windows: the family's main exe also counts (the exe name never equals the family key).
            var matchesTracked = normalized == trackedLower
                || (trackedLower == "com.microsoft.teams" && normalized == "com.microsoft.teams2")
                || AppFamilies.All.Any(family => family.Id == trackedFamilyKey && family.MainAppId == normalized);
            if (!matchesTracked)
            {
                return;
            }

            // Invalidate any in-flight poll started prior to app quit without stopping the poll loop, so it cannot
            // deliver a stale `TrackedAnyInput == true` snapshot.
            unchecked
            {
                _pollSnapshotGeneration++;
            }

            _watchedProcesses.Clear();
            Log.Info("call-detector", $"Tracked conferencing app terminated: {appId} (family={trackedFamilyKey})");
            OnTrackedAppTerminated?.Invoke(trackedFamilyKey);
        }
    }

    // MARK: - Pure Evaluation Helpers

    /// <summary>Resolves canonical family metadata for an app id (or helper app id).</summary>
    public static AppFamilyInfo? FamilyInfo(string bundleID)
    {
        ArgumentNullException.ThrowIfNull(bundleID);
        var normalized = bundleID.Trim().ToLowerInvariant();
        if (normalized.Length == 0)
        {
            return null;
        }

        return AppFamilies.Match(normalized) is { } family
            ? new AppFamilyInfo(family.Id, family.DisplayName, family.IsDedicated)
            : null;
    }

    /// <summary>
    /// Evaluates per-process audio activity and camera state to identify an active call, aggregating input/output
    /// across processes of the same app family.
    /// </summary>
    public static DetectedCall? EvaluateActiveCall(
        IReadOnlyList<AudioProcessSnapshot> processes,
        bool cameraHot,
        string ownBundleID = AppFamilies.OwnAppId)
    {
        var aggregates = AggregateFamilies(processes, ownBundleID);
        return SelectActiveCall(aggregates, cameraHot, excludingFamilyKey: null);
    }

    /// <summary>Evaluates audio activity and camera state for an actively monitored session.</summary>
    public static ActiveCallMonitoringSnapshot EvaluateMonitoringSnapshot(
        IReadOnlyList<AudioProcessSnapshot>? processes,
        bool? cameraHot,
        string? trackedFamilyKey,
        bool fallbackCameraHot = false,
        string ownBundleID = AppFamilies.OwnAppId)
    {
        var normalizedTrackedKey = NormalizeTrackedFamilyKey(trackedFamilyKey);
        var trackedInfo = normalizedTrackedKey is null ? null : FamilyInfo(normalizedTrackedKey);
        var resolvedKey = trackedInfo?.FamilyKey ?? normalizedTrackedKey;

        if (processes is null)
        {
            return new ActiveCallMonitoringSnapshot(
                resolvedKey,
                trackedInfo?.DisplayName,
                trackedInfo?.IsDedicated ?? false,
                TrackedAnyInput: false,
                TrackedAnyOutput: false,
                cameraHot,
                OtherActiveCall: null,
                IsCoreAudioError: true);
        }

        var aggregates = AggregateFamilies(processes, ownBundleID);
        FamilyAggregate tracked = default;
        if (resolvedKey is not null)
        {
            aggregates.TryGetValue(resolvedKey, out tracked);
        }

        var otherActiveCall = SelectActiveCall(aggregates, cameraHot ?? fallbackCameraHot, resolvedKey);
        return new ActiveCallMonitoringSnapshot(
            resolvedKey,
            trackedInfo?.DisplayName,
            trackedInfo?.IsDedicated ?? false,
            tracked.AnyInput,
            tracked.AnyOutput,
            cameraHot,
            otherActiveCall,
            IsCoreAudioError: false);
    }

    private static Dictionary<string, FamilyAggregate> AggregateFamilies(
        IReadOnlyList<AudioProcessSnapshot> processes,
        string ownBundleID)
    {
        ArgumentNullException.ThrowIfNull(processes);
        ArgumentNullException.ThrowIfNull(ownBundleID);
        var normalizedOwn = ownBundleID.Trim().ToLowerInvariant();
        var aggregates = new Dictionary<string, FamilyAggregate>(StringComparer.Ordinal);

        foreach (var process in processes)
        {
            if (process.Pid <= 0)
            {
                continue;
            }

            var normalizedBundle = process.AppId.Trim().ToLowerInvariant();
            if (normalizedBundle.Length == 0)
            {
                continue;
            }

            // Ignore our own app (and any sub-bundle helpers)
            if (normalizedOwn.Length > 0
                && (normalizedBundle == normalizedOwn
                    || normalizedBundle.StartsWith(normalizedOwn + ".", StringComparison.Ordinal)))
            {
                continue;
            }

            // Signal Desktop's bundle ID (`org.whispersystems.signal-desktop`) contains "whisper" from Open Whisper
            // Systems; match it before applying the dictation utility blocklist.
            var isSignalDesktop = normalizedBundle.StartsWith("org.whispersystems.signal", StringComparison.Ordinal);
            if (!isSignalDesktop
                && AppFamilies.IgnoredUtilitySubstrings.Any(s => normalizedBundle.Contains(s, StringComparison.Ordinal)))
            {
                continue;
            }

            if (AppFamilies.Match(normalizedBundle) is not { } family)
            {
                continue;
            }

            // Windows: also matches the family's main exe, otherwise MainPid would never be set.
            var isMainAppProcess = family.IsMainApp(normalizedBundle);
            if (aggregates.TryGetValue(family.Id, out var existing))
            {
                aggregates[family.Id] = existing with
                {
                    AnyInput = existing.AnyInput || process.IsRunningInput,
                    InputPid = existing.InputPid ?? (process.IsRunningInput ? process.Pid : null),
                    AnyOutput = existing.AnyOutput || process.IsRunningOutput,
                    MainPid = existing.MainPid ?? (isMainAppProcess ? process.Pid : null),
                };
            }
            else
            {
                aggregates[family.Id] = new FamilyAggregate(
                    process.IsRunningInput,
                    process.IsRunningOutput,
                    isMainAppProcess ? process.Pid : null,
                    process.IsRunningInput ? process.Pid : null,
                    process.Pid);
            }
        }

        return aggregates;
    }

    private static DetectedCall? SelectActiveCall(
        Dictionary<string, FamilyAggregate> aggregates,
        bool cameraHot,
        string? excludingFamilyKey)
    {
        // Highest-priority qualifying family in deterministic order
        // (dedicated conferencing apps first, then messaging apps, then browsers).
        foreach (var family in AppFamilies.All)
        {
            if (family.Id == excludingFamilyKey || !aggregates.TryGetValue(family.Id, out var aggregate))
            {
                continue;
            }

            var isActiveCall = family.IsDedicated
                ? aggregate.AnyInput
                : aggregate.AnyInput && (aggregate.AnyOutput || cameraHot);
            if (!isActiveCall)
            {
                continue;
            }

            return new DetectedCall(
                appName: family.DisplayName,
                bundleID: family.Id,
                pid: aggregate.MainPid ?? aggregate.InputPid ?? aggregate.FirstPid,
                cameraActive: cameraHot,
                micActive: aggregate.AnyInput);
        }

        return null;
    }

    private static string? NormalizeTrackedFamilyKey(string? raw)
    {
        var trimmed = raw?.Trim();
        if (string.IsNullOrEmpty(trimmed))
        {
            return null;
        }

        return FamilyInfo(trimmed)?.FamilyKey ?? trimmed;
    }

    private async Task PollLoopAsync(ulong expectedGeneration, CancellationToken token)
    {
        var interval = TimeSpan.FromSeconds(_pollIntervalSeconds);
        while (IsCurrent(expectedGeneration, token))
        {
            try
            {
                await PollOnceAsync().ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                // Windows: a faulted poll (inspector or callback) must not silently end detection.
                Log.Error("call-detector", $"Poll failed: {ex.GetType().Name}: {ex.Message}");
            }

            if (!IsCurrent(expectedGeneration, token))
            {
                break;
            }

            try
            {
                await Task.Delay(interval, token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                break;
            }
        }
    }

    private bool IsCurrent(ulong expectedGeneration, CancellationToken token)
    {
        lock (CallMonitoringGate.Instance)
        {
            return !token.IsCancellationRequested && IsMonitoring && _lifecycleGeneration == expectedGeneration;
        }
    }

    private void ProcessIdleDiscoveryPoll(AudioInspectionSnapshot snapshot)
    {
        if (_wakeSettleUntil is { } settleUntil)
        {
            if (_nowProvider() < settleUntil)
            {
                return;
            }

            _wakeSettleUntil = null;
        }

        if (snapshot.Processes is not { } processes)
        {
            _consecutiveInspectionErrors++;
            if (_consecutiveInspectionErrors == 1 || _consecutiveInspectionErrors % 15 == 0)
            {
                Log.Warn("call-detector", $"Transient audio session inspection error (#{_consecutiveInspectionErrors}); holding previous call state");
            }

            return;
        }

        _consecutiveInspectionErrors = 0;

        var effectiveCameraHot = snapshot.CameraHot ?? _lastKnownCameraHot;
        if (EvaluateActiveCall(processes, effectiveCameraHot) is not { } candidate)
        {
            _pendingCallKey = null;
            _pendingCallPolls = 0;
            if (_activeCallKey is not null)
            {
                _consecutiveNoCallPolls++;
                if (_consecutiveNoCallPolls >= RequiredConsecutivePolls)
                {
                    _activeCallKey = null;
                    DetectedCall = null;
                    _consecutiveNoCallPolls = 0;
                    OnCallEnded?.Invoke();
                }
            }

            return;
        }

        _consecutiveNoCallPolls = 0;
        var familyKey = candidate.BundleID;

        if (familyKey == _activeCallKey)
        {
            _pendingCallKey = null;
            _pendingCallPolls = 0;
            return;
        }

        if (familyKey == _pendingCallKey)
        {
            _pendingCallPolls++;
        }
        else
        {
            _pendingCallKey = familyKey;
            _pendingCallPolls = 1;
        }

        if (_pendingCallPolls < RequiredConsecutivePolls)
        {
            return;
        }

        if (familyKey == _lastDismissedKey
            && _lastDismissedAt is { } dismissedAt
            && (_nowProvider() - dismissedAt).TotalSeconds < DismissalCooldownSeconds)
        {
            return;
        }

        _activeCallKey = familyKey;
        _pendingCallKey = null;
        _pendingCallPolls = 0;
        DetectedCall = candidate;
        OnCallDetected?.Invoke(candidate);
    }

    private List<int>? ProcessActiveMonitoringPoll(string? trackedFamilyKey, AudioInspectionSnapshot snapshot)
    {
        List<int>? pidsToWatch = null;
        if (snapshot.Processes is null)
        {
            _consecutiveInspectionErrors++;
            if (_consecutiveInspectionErrors == 1 || _consecutiveInspectionErrors % 15 == 0)
            {
                Log.Warn("call-detector", $"Transient audio session inspection error (#{_consecutiveInspectionErrors}) during active monitoring");
            }
        }
        else
        {
            _consecutiveInspectionErrors = 0;
            pidsToWatch = WatchTrackedProcesses(trackedFamilyKey, snapshot.Processes);
        }

        var monitoringSnapshot = EvaluateMonitoringSnapshot(
            snapshot.Processes,
            snapshot.CameraHot,
            trackedFamilyKey,
            fallbackCameraHot: _lastKnownCameraHot);
        OnMonitoringSnapshot?.Invoke(monitoringSnapshot);
        return _observersInstalled && _watchedProcesses.Count > 0 ? pidsToWatch : null;
    }

    // Windows: there is no global "application terminated" notification, so the tracked family's processes are
    // registered for exit watching as they appear. Returns newly tracked PIDs so the caller invokes WatchProcess
    // (Toolhelp32 snapshot + OpenProcess) outside CallMonitoringGate.
    private List<int>? WatchTrackedProcesses(string? trackedFamilyKey, IReadOnlyList<AudioProcessSnapshot> processes)
    {
        if (_systemEvents is null || !_observersInstalled || trackedFamilyKey is null)
        {
            return null;
        }

        List<int>? newlyTracked = null;
        foreach (var process in processes)
        {
            if (process.Pid > 0
                && FamilyInfo(process.AppId)?.FamilyKey == trackedFamilyKey
                && _watchedProcesses.TryAdd(process.Pid, process.AppId))
            {
                newlyTracked ??= [];
                newlyTracked.Add(process.Pid);
            }
        }

        return newlyTracked;
    }

    private void InstallObservers()
    {
        if (_systemEvents is null || _observersInstalled)
        {
            return;
        }

        _systemEvents.WillSleep += OnWillSleepEvent;
        _systemEvents.DidWake += OnDidWakeEvent;
        _systemEvents.ProcessExited += OnProcessExitedEvent;
        _observersInstalled = true;
    }

    private void RemoveObservers()
    {
        if (_systemEvents is null || !_observersInstalled)
        {
            return;
        }

        _systemEvents.WillSleep -= OnWillSleepEvent;
        _systemEvents.DidWake -= OnDidWakeEvent;
        _systemEvents.ProcessExited -= OnProcessExitedEvent;
        _observersInstalled = false;
    }

    private void OnWillSleepEvent(DateTimeOffset at) => HandleSystemSleep();

    private void OnDidWakeEvent(DateTimeOffset at, double sleepDuration) => HandleSystemWake(sleepDuration);

    private void OnProcessExitedEvent(int pid)
    {
        lock (CallMonitoringGate.Instance)
        {
            if (_watchedProcesses.Remove(pid, out var appId))
            {
                HandleApplicationTerminated(appId);
            }
        }
    }
}
