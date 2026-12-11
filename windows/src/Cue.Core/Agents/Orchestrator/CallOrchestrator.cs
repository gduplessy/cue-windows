// Ported from macos/Sources/CueCore/Agents/Orchestrator/CallOrchestrator.swift @ upstream 3c93cab
using CommunityToolkit.Mvvm.ComponentModel;
using Cue.Core.Agents.Claude;
using Cue.Core.Audio;
using Cue.Core.Calendar;
using Cue.Core.Logging;
using Cue.Core.Models;
using Cue.Core.Transcription;

namespace Cue.Core.Agents.Orchestrator;

public enum CallSessionState
{
    Idle,
    Starting,
    Active,
    Finishing,
}

/// <summary>
/// Central multi-stream orchestrator tying together dual-channel audio capture, on-device transcription,
/// the shared per-call context store, and all 4 parallel agentic workstreams (Pre-Call Brief, Fast Coach,
/// Parallel Deep Research Workers, and Preemption Strategist).
/// </summary>
/// <remarks>
/// Windows: Swift's <c>@MainActor</c> becomes the constructor-supplied <see cref="SynchronizationContext"/>.
/// Call every public member on that context. Callbacks from audio, speech, and call-detection threads are
/// posted to it and never block their caller.
/// </remarks>
public sealed partial class CallOrchestrator : ObservableObject, IDisposable
{
    /// <summary>Memory bounds enforced on long-running sessions so rendering stays responsive over multi-hour calls.</summary>
    public const int MaxRetainedTips = 80;
    public const int MaxLiveTranscriptSegments = 500;
    public const int MaxRetainedWorkers = 40;

    /// <summary>Time window after a call stops during which the user can resume the same session.</summary>
    public const double ResumeTTLSeconds = 15 * 60;

    /// <summary>Minimum substantive transcript segments required before automatic post-call memory consolidation runs.</summary>
    public const int MinimumSubstantiveSegmentsForAutoMemory = 6;

    // Internal collaborators and task handles shared across the partial files.
    private readonly SettingsStore _settingsStore;
    private readonly ITranscriptionEngine _speechEngine;
    private readonly IDualAudioCapture _audioCapture;
    private readonly Func<AgentRole, AppSettings, IAgentBackend>? _backendFactory;
    private readonly IAgentRuntime _agentRuntime;
    private readonly IQuestionExtractor? _questionExtractor;
    private readonly ICalendarProvider _calendarProvider;
    private readonly CueLogger _log;
    private readonly Func<ToolAccessPolicy>? _toolAccessProvider;
    private readonly CallContextStore _contextStore = new();
    private readonly CallEndMonitor _callEndMonitor;
    private readonly Func<DateTimeOffset> _nowProvider;
    private readonly AudioLevelThrottle _micLevelThrottle = new(minInterval: 0.05);
    private readonly AudioLevelThrottle _remoteLevelThrottle = new(minInterval: 0.05);
    private readonly CancellationTokenSource _disposalCts = new();
    private readonly CancellationToken _disposalToken;

    private ClaudePersistentSession? _persistentCoachSession;
    private ClaudePersistentSession? _warmResearchSession;
    private UiTask? _prewarmTask;
    private UiTask? _coachLoopTask;
    private UiTask? _preemptLoopTask;
    private ulong _sessionGeneration;
    private readonly Dictionary<string, UiTask> _inFlightTopicTasks = new(StringComparer.Ordinal);
    private DateTimeOffset? _lastPipelineRunAt;
    private bool _isPipelineTurnActive;
    private bool _pendingDebounceIsUrgent;
    private bool _pendingRerunAfterCoach;
    private ulong _lastCoachProcessGeneration;
    private int _lastPreemptorSegmentCount;
    private DateTimeOffset? _lastCoachNudgeAt;
    private readonly Dictionary<Guid, (DateTimeOffset LastUpdatedAt, int UpdateCount)> _preemptorCardUpdateState = [];
    // Windows: suppress repeated unsolicited/preemptor retries after a worker returns found=false.
    private readonly List<(string RawQuery, HashSet<string> Tokens, DateTimeOffset FailedAt)> _failedUnsolicitedQueries = [];
    private string? _activeExportPath;
    private bool _lastAudioCaptureEnabled = true;
    private (DateTimeOffset EffectiveEndedAt, CallEndReason Reason)? _queuedAutoFinalize;
    private bool _drainingEngineFinals;

    // Session memory hydration and behavioral HUD feedback state.
    private IReadOnlyList<string> _sessionLearnedVocabulary = [];
    private readonly HashSet<string> _scannedMidCallMemoryTexts = new(StringComparer.Ordinal);
    private readonly List<string> _pinnedTipKinds = [];
    private readonly List<string> _pinnedTipTitles = [];
    private readonly List<string> _dismissedTipKinds = [];
    private readonly List<string> _dismissedTipTitles = [];
    private readonly List<string> _manualAskQueries = [];
    private readonly HashSet<Guid> _recordedPinnedTipIDs = [];
    private readonly HashSet<Guid> _recordedDismissedTipIDs = [];
    private int _totalTipsShown;
    private LastCallMemoryPayload? _lastCallMemoryPayload;

    public CallOrchestrator(
        SettingsStore settingsStore,
        ITranscriptionEngine speechEngine,
        IDualAudioCapture audioCapture,
        SynchronizationContext uiContext,
        CallEndMonitor? callEndMonitor = null,
        Func<DateTimeOffset>? nowProvider = null,
        Func<AgentRole, AppSettings, IAgentBackend>? backendFactory = null,
        IAgentRuntime? agentRuntime = null,
        IQuestionExtractor? questionExtractor = null,
        ICalendarProvider? calendarProvider = null,
        CueLogger? logger = null,
        Func<ToolAccessPolicy>? toolAccessProvider = null)
    {
        ArgumentNullException.ThrowIfNull(settingsStore);
        ArgumentNullException.ThrowIfNull(speechEngine);
        ArgumentNullException.ThrowIfNull(audioCapture);
        ArgumentNullException.ThrowIfNull(uiContext);
        _settingsStore = settingsStore;
        _speechEngine = speechEngine;
        _audioCapture = audioCapture;
        _ui = uiContext;
        if (ReferenceEquals(SynchronizationContext.Current, uiContext))
        {
            _uiThreadId = Environment.CurrentManagedThreadId;
        }
        uiContext.Post(_ => _uiThreadId = Environment.CurrentManagedThreadId, null);
        _backendFactory = backendFactory;
        _agentRuntime = agentRuntime ?? new UnavailableAgentRuntime();
        _questionExtractor = questionExtractor;
        _calendarProvider = calendarProvider ?? new NullCalendarProvider();
        _log = logger ?? CueLogger.Shared;
        _toolAccessProvider = toolAccessProvider;
        _nowProvider = nowProvider ?? (() => DateTimeOffset.UtcNow);
        _disposalToken = _disposalCts.Token;
        _callEndMonitor = callEndMonitor ?? new CallEndMonitor(nowProvider: _nowProvider, log: _log);
        WireCallEndMonitorCallbacks();
    }

    internal CallContextStore ContextStore => _contextStore;

    internal ulong SessionGeneration => _sessionGeneration;

    internal UiTask? DebounceTask { get; private set; }

    internal UiTask? BriefingTask { get; private set; }

    internal UiTask? MidCallMemoryHydrationTask { get; private set; }

    internal Dictionary<Guid, UiTask> ActiveResearchTasks { get; } = [];

    internal List<TranscriptSegment> PendingGraceSegments { get; } = [];

    internal HashSet<Guid> PendingGraceEchoRemovals { get; } = [];

    internal bool ForceCoachContextReseed { get; set; }

    internal bool IsPendingAutoFinalize { get; private set; }

    // MARK: - Session Lifecycle

    public async Task StartSessionAsync(
        string callLabel = "Live Call",
        SessionOrigin? origin = null,
        bool enableAudioCapture = true)
    {
        ArgumentNullException.ThrowIfNull(callLabel);
        if (State != CallSessionState.Idle || _disposed)
        {
            return;
        }
        origin ??= new SessionOrigin.Manual();
        var startSettings = _settingsStore.Settings;
        _log.StartSessionTrace(callLabel, startSettings.BackendChoice.RawValue);
        var tier0 = startSettings.UseOnDeviceExtractor && _questionExtractor is { IsAvailable: true };
        _log.Info(
            "session",
            $"Starting session '{callLabel}' (origin={origin.FamilyKey ?? "manual"}, audio={Flag(enableAudioCapture)}, backend={startSettings.BackendChoice.RawValue}, fast={startSettings.ClaudeFastModel}, deep={startSettings.ClaudeDeepModel}, tier0={Flag(tier0)})");

        // Set session provenance BEFORE State = Starting so state observers see TrackedFamilyKey.
        SessionOrigin = origin;
        _lastAudioCaptureEnabled = enableAudioCapture;
        ActiveCalendarMeeting = null;
        _activeExportPath = null;
        ResumableMarkdownPath = null;
        ResumableEndedAt = null;
        PendingAutoEnd = null;
        PendingGraceSegments.Clear();
        PendingGraceEchoRemovals.Clear();
        ForceCoachContextReseed = false;
        IsPendingAutoFinalize = false;
        _queuedAutoFinalize = null;
        LastCallEndReason = null;
        LastEndedTrackedFamilyKey = null;

        State = CallSessionState.Starting;
        _sessionGeneration++;
        var startGeneration = _sessionGeneration;
        ErrorMessage = null;
        RemoteSilentWarning = false;
        LastReport = null;
        LastMemoryStatusMessage = null;
        _lastCallMemoryPayload = null;
        CancelActiveMemoryConsolidation();
        ResetSessionMemoryState();
        ActiveCallName = callLabel;
        var sessionStart = _nowProvider();
        StartedAt = sessionStart;
        Transcript = [];
        VolatileLocalText = "";
        VolatileRemoteText = "";
        Dossier = null;
        Tips = [];
        ReferencedLinks = [];
        PreemptedQuestions = [];
        Workers = [];
        await _contextStore.Reset();
        if (_sessionGeneration != startGeneration || State != CallSessionState.Starting)
        {
            return;
        }

        var currentSettings = _settingsStore.Settings;
        IReadOnlyList<string> initialVocabulary = currentSettings.ParsedVocabularyTerms();
        if (currentSettings.MemoryEnabled)
        {
            var hydration = await HydrateInitialMemoryOnCallStartAsync(callLabel, currentSettings, startGeneration);
            if (_sessionGeneration != startGeneration || State != CallSessionState.Starting)
            {
                return;
            }
            initialVocabulary = VocabularyHelper.Normalize(
                [.. initialVocabulary, .. hydration.LearnedVocabulary],
                VocabularyHelper.DefaultLimit);
        }
        await _speechEngine.UpdateVocabularyAsync(initialVocabulary);
        if (_sessionGeneration != startGeneration || State != CallSessionState.Starting)
        {
            return;
        }

        if (enableAudioCapture)
        {
            try
            {
                await StartAudioAndSpeechPipelineAsync();
            }
#pragma warning disable CA1031 // Swift catches every start error and surfaces it in the HUD.
            catch (Exception error)
#pragma warning restore CA1031
            {
                _log.Warn("session", $"Audio start failed: {error.Message}");
                await StopCaptureAndSpeechAsync();
                ErrorMessage = error.Message;
                State = CallSessionState.Idle;
                return;
            }
        }

        ConfigurePersistentSessions(currentSettings, initialVocabulary);

        LastExtractorSummary = null;
        _lastPipelineRunAt = null;
        _isPipelineTurnActive = false;
        _pendingDebounceIsUrgent = false;
        _pendingRerunAfterCoach = false;
        _lastCoachProcessGeneration = 0;
        _lastPreemptorSegmentCount = 0;
        _lastCoachNudgeAt = null;
        _preemptorCardUpdateState.Clear();
        _failedUnsolicitedQueries.Clear();
        State = CallSessionState.Active;

        _callEndMonitor.Start(origin: origin, startedAt: sessionStart, enabled: currentSettings.AutoEndCalls);
        LaunchPrewarmTask(currentSettings);

        LaunchPreCallBriefing(callLabel);
        StartCoachLoop();
        StartPreemptLoop();
    }

    public async Task StopSessionAndExportAsync(
        DateTimeOffset? effectiveEndedAt = null,
        CallEndReason? autoEndReason = null)
    {
        if (State is not (CallSessionState.Active or CallSessionState.Starting))
        {
            return;
        }
        _sessionGeneration++;
        var resolvedEffectiveEndedAt = effectiveEndedAt ?? _queuedAutoFinalize?.EffectiveEndedAt;
        var resolvedAutoEndReason = autoEndReason ?? _queuedAutoFinalize?.Reason;
        var endingTrackedFamilyKey = TrackedFamilyKey;
        IsPendingAutoFinalize = false;
        _queuedAutoFinalize = null;
        _callEndMonitor.Stop();
        DiscardPendingAutoEndState();
        State = CallSessionState.Finishing;

        // Stop capture and background streams.
        // Windows: capture stops first and the engine flushes its pending finals before StopAllAsync returns
        // (plan 020). Those finals are committed below; upstream drops anything arriving while finishing.
        _drainingEngineFinals = true;
        try
        {
            await StopCaptureAndSpeechAsync();
            await DrainUiQueueAsync();
        }
        finally
        {
            _drainingEngineFinals = false;
        }
        MicLevel = 0;
        RemoteLevel = 0;
        VolatileLocalText = "";
        VolatileRemoteText = "";

        _prewarmTask?.Cancel();
        _prewarmTask = null;
        DebounceTask?.Cancel();
        DebounceTask = null;
        _coachLoopTask?.Cancel();
        _coachLoopTask = null;
        _preemptLoopTask?.Cancel();
        _preemptLoopTask = null;
        BriefingTask?.Cancel();
        BriefingTask = null;
        MidCallMemoryHydrationTask?.Cancel();
        MidCallMemoryHydrationTask = null;
        foreach (var task in ActiveResearchTasks.Values)
        {
            task.Cancel();
        }
        ActiveResearchTasks.Clear();
        foreach (var task in _inFlightTopicTasks.Values)
        {
            task.Cancel();
        }
        _inFlightTopicTasks.Clear();
        _lastCoachNudgeAt = null;
        _preemptorCardUpdateState.Clear();
        _failedUnsolicitedQueries.Clear();

        if (_questionExtractor is not null)
        {
            await _questionExtractor.ResetAsync();
        }

        if (_persistentCoachSession is { } session)
        {
            await session.StopAsync();
            _persistentCoachSession = null;
        }
        if (_warmResearchSession is { } researchSession)
        {
            await researchSession.StopAsync();
            _warmResearchSession = null;
        }

        var end = resolvedEffectiveEndedAt ?? _nowProvider();
        var start = StartedAt ?? end;
        var clampedEnd = end > start ? end : start;
        var targetExportPath = _activeExportPath;
        _activeExportPath = null;

        // Windows (plan 036): ensure every trailing final flushed by StopCaptureAndSpeechAsync has landed
        // in _contextStore before pruning post-hangup segments.
        await DrainTrailingCommitsAsync();

        // When auto-end clamps the end back to hangup / sleep start, prune any segments committed during the
        // pre-countdown debounce window so they never appear in the exported transcript or post-call summary.
        if (resolvedEffectiveEndedAt is not null)
        {
            Transcript = [.. Transcript.Where(s => s.Timestamp <= clampedEnd)];
            var pruned = await _contextStore.PruneSegments(clampedEnd);
            if (pruned > 0)
            {
                _log.Info("session", $"Pruned {pruned} post-hangup transcript segment(s) timestamped after clamped end {clampedEnd:O}");
            }
        }

        var shouldAutoConsolidate = await GeneratePostCallSummaryAndExportAsync(
            start,
            clampedEnd,
            resolvedAutoEndReason,
            targetExportPath);

        LastCallEndReason = resolvedAutoEndReason;
        LastEndedTrackedFamilyKey = endingTrackedFamilyKey;
        _log.EndSessionTrace();
        State = CallSessionState.Idle;

        if (shouldAutoConsolidate)
        {
            LaunchAutoMemoryConsolidationIfNeeded();
        }
    }

    /// <summary>
    /// Resumes the most recently ended session in place (within the 15-minute TTL and before post-call sync):
    /// preserves transcript, dossier, tips, links, preempted questions, workers, start time, calendar context,
    /// and the context store, forces persistent-coach context re-seeding, and overwrites the prior Markdown
    /// file on stop.
    /// </summary>
    public async Task ResumeLastSessionAsync(bool? enableAudioCapture = null)
    {
        if (!CanResumeLastSession || _disposed)
        {
            if (ResumableEndedAt is { } expired && (_nowProvider() - expired).TotalSeconds > ResumeTTLSeconds)
            {
                ResumableMarkdownPath = null;
                ResumableEndedAt = null;
            }
            return;
        }

        var priorReport = LastReport;
        var resumePath = ResumableMarkdownPath;
        var priorEndedAt = ResumableEndedAt;
        var useAudioCapture = enableAudioCapture ?? _lastAudioCaptureEnabled;
        var currentSettings = _settingsStore.Settings;

        _log.StartSessionTrace($"{ActiveCallName} (resumed)", currentSettings.BackendChoice.RawValue);
        _log.Info(
            "session",
            $"Resuming session '{ActiveCallName}' (origin={SessionOrigin.FamilyKey ?? "manual"}, audio={Flag(useAudioCapture)}, overwritePath={resumePath ?? "none"})");

        PendingAutoEnd = null;
        PendingGraceSegments.Clear();
        PendingGraceEchoRemovals.Clear();
        IsPendingAutoFinalize = false;
        _queuedAutoFinalize = null;
        LastCallEndReason = null;
        LastEndedTrackedFamilyKey = null;
        LastReport = null;
        LastMemoryStatusMessage = null;
        _lastCallMemoryPayload = null;
        CancelActiveMemoryConsolidation();
        _activeExportPath = resumePath;
        ResumableMarkdownPath = null;
        ResumableEndedAt = null;
        ErrorMessage = null;
        RemoteSilentWarning = false;
        State = CallSessionState.Starting;
        _sessionGeneration++;

        IReadOnlyList<string> baseVocabulary = currentSettings.MergedVocabularyTerms(Dossier);
        var calendarVocabulary = ActiveCalendarMeeting?.VocabularyTerms ?? default;
        var mergedVocabulary = calendarVocabulary.Count == 0
            ? baseVocabulary
            : VocabularyHelper.Normalize([.. baseVocabulary, .. calendarVocabulary]);
        await _speechEngine.UpdateVocabularyAsync(mergedVocabulary);

        if (useAudioCapture)
        {
            try
            {
                await StartAudioAndSpeechPipelineAsync();
            }
#pragma warning disable CA1031 // Swift catches every start error and restores the resumable state.
            catch (Exception error)
#pragma warning restore CA1031
            {
                _log.Warn("session", $"Audio start failed: {error.Message}");
                await StopCaptureAndSpeechAsync();
                LastReport = priorReport;
                ResumableMarkdownPath = resumePath;
                ResumableEndedAt = priorEndedAt;
                _activeExportPath = null;
                ErrorMessage = error.Message;
                State = CallSessionState.Idle;
                return;
            }
        }

        // Reset persistent coach cursors AND force a fresh context re-seed on the first resumed coach turn
        // so prewarmed subprocesses still receive the full dossier, findings, links, and recent transcript tail.
        await _contextStore.ResetPersistentCoachCursors();
        ForceCoachContextReseed = true;

        var existingSegments = await _contextStore.AllSegments();
        var existingRemoteCount = existingSegments.Count(s => s.Channel == AudioChannel.RemoteSystem);
        var existingTotalCount = existingSegments.Count;

        ConfigurePersistentSessions(currentSettings, mergedVocabulary);

        _lastPipelineRunAt = null;
        _isPipelineTurnActive = false;
        _pendingDebounceIsUrgent = false;
        _pendingRerunAfterCoach = false;
        _lastCoachProcessGeneration = 0;
        _lastCoachNudgeAt = null;
        _preemptorCardUpdateState.Clear();
        _failedUnsolicitedQueries.Clear();
        State = CallSessionState.Active;

        _callEndMonitor.Start(
            origin: SessionOrigin,
            enabled: currentSettings.AutoEndCalls,
            startedAt: _nowProvider(),
            initialRemoteSegmentCount: existingRemoteCount,
            initialTotalSegmentCount: existingTotalCount,
            initialCalendarTiming: ActiveCalendarMeeting is { } meeting ? CalendarTiming(meeting) : null);
        LaunchPrewarmTask(currentSettings);

        if (Dossier is null)
        {
            LaunchPreCallBriefing(ActiveCallName);
        }
        StartCoachLoop();
        StartPreemptLoop();
    }

    // MARK: - Auto-End Detection Controls & Signal Forwarding

    /// <summary>
    /// Cancels an active soft-pause countdown, flushes staged grace segments with zero lost words,
    /// and snoozes the triggering auto-end path.
    /// </summary>
    public void KeepListening()
    {
        if (State != CallSessionState.Active || PendingAutoEnd is null)
        {
            return;
        }
        _callEndMonitor.UserKeepListening();
        // Ensure local soft-pause state is cleared even if invoked when the monitor was already idle.
        if (PendingAutoEnd is not null)
        {
            CancelPendingAutoEndAndFlushGraceBuffer();
        }
    }

    /// <summary>
    /// Immediately confirms and finalizes an active soft-pause countdown (discarding post-hangup grace noise
    /// and clamping the end time to the effective end).
    /// </summary>
    public async Task ConfirmAutoEndNowAsync()
    {
        if (State != CallSessionState.Active || IsPendingAutoFinalize)
        {
            return;
        }
        if (PendingAutoEnd is { } pending)
        {
            _callEndMonitor.Stop();
            DiscardPendingAutoEndState();
            await StopSessionAndExportAsync(pending.EffectiveEndedAt, pending.Reason);
        }
        else
        {
            await StopSessionAndExportAsync();
        }
    }

    /// <summary>Forwards per-process OS monitoring snapshots from <c>CallDetector</c> into <c>CallEndMonitor</c>.</summary>
    public void HandleCallMonitoringSnapshot(ActiveCallMonitoringSnapshot snapshot)
    {
        if (State == CallSessionState.Active)
        {
            _callEndMonitor.RecordMonitoringSnapshot(snapshot);
        }
    }

    /// <summary>Forwards instant main-app termination notifications from <c>CallDetector</c>.</summary>
    public void HandleTrackedAppTerminated(string familyKey)
    {
        if (State == CallSessionState.Active)
        {
            _callEndMonitor.RecordTrackedAppTerminated(familyKey);
        }
    }

    /// <summary>Forwards system sleep entry from <c>CallDetector</c>.</summary>
    public void HandleSystemWillSleep(DateTimeOffset? date = null)
    {
        if (State == CallSessionState.Active)
        {
            _callEndMonitor.RecordSystemWillSleep(date ?? DateTimeOffset.UtcNow);
        }
    }

    /// <summary>Forwards the system wake notification from <c>CallDetector</c>.</summary>
    public void HandleSystemDidWake(double sleepDuration, DateTimeOffset? date = null)
    {
        if (State == CallSessionState.Active)
        {
            _callEndMonitor.RecordSystemDidWake(sleepDuration, date ?? DateTimeOffset.UtcNow);
        }
    }

    /// <summary>Propagates live changes to <c>AppSettings.AutoEndCalls</c> into <c>CallEndMonitor</c>.</summary>
    public void HandleAutoEndSettingChanged(bool enabled) => _callEndMonitor.SetEnabled(enabled);

    // MARK: - Private Session Setup Helpers

    // Windows: monitor callbacks arrive either synchronously from a call made on the UI context (handled
    // inline, as upstream) or from the tick thread while it holds CallMonitoringGate (posted, never sent).
    private void WireCallEndMonitorCallbacks()
    {
        _callEndMonitor.OnPendingAutoEndChanged = pending =>
        {
            if (IsOnUiContext)
            {
                ApplyPendingAutoEnd(pending);
            }
            else
            {
                // Apply the monitor's current value: a posted countdown may be stale by the time it runs.
                PostToUi(() => ApplyPendingAutoEnd(_callEndMonitor.PendingAutoEnd));
            }
        };

        _callEndMonitor.OnAutoFinalize = (reason, effectiveEndedAt) =>
        {
            if (IsOnUiContext)
            {
                BeginAutoFinalize(reason, effectiveEndedAt);
            }
            else
            {
                var generation = _sessionGeneration;
                PostToUi(() =>
                {
                    if (generation == _sessionGeneration)
                    {
                        BeginAutoFinalize(reason, effectiveEndedAt);
                    }
                });
            }
        };

        _callEndMonitor.OnLateBoundFamily = familyKey =>
        {
            if (IsOnUiContext)
            {
                OnTrackedFamilyChanged?.Invoke(familyKey);
            }
            else
            {
                PostToUi(() => OnTrackedFamilyChanged?.Invoke(familyKey));
            }
        };
    }

    private void ApplyPendingAutoEnd(PendingAutoEnd? pending)
    {
        if (pending is not null)
        {
            var enteringSoftPause = PendingAutoEnd is null;
            PendingAutoEnd = pending;
            if (enteringSoftPause)
            {
                DebounceTask?.Cancel();
                DebounceTask = null;
                _pendingDebounceIsUrgent = false;
            }
            OnPendingAutoEndChanged?.Invoke(pending);
        }
        else
        {
            CancelPendingAutoEndAndFlushGraceBuffer();
        }
    }

    private void BeginAutoFinalize(CallEndReason reason, DateTimeOffset effectiveEndedAt)
    {
        if (State != CallSessionState.Active || IsPendingAutoFinalize)
        {
            return;
        }
        IsPendingAutoFinalize = true;
        _queuedAutoFinalize = (effectiveEndedAt, reason);
        DiscardPendingAutoEndState();
        StartUiTask(_ => StopSessionAndExportAsync(effectiveEndedAt, reason));
    }

    private async Task StartAudioAndSpeechPipelineAsync()
    {
        _micLevelThrottle.Reset();
        _remoteLevelThrottle.Reset();

        var streams = await _audioCapture.StartAsync(
            captureMic: true,
            captureSystemAudio: true,
            onMicLevel: level => ForwardAudioLevel(_micLevelThrottle, AudioChannel.LocalMic, level),
            onRemoteLevel: level => ForwardAudioLevel(_remoteLevelThrottle, AudioChannel.RemoteSystem, level),
            onRemoteSilentWarning: silent => PostToUi(() =>
            {
                if (State == CallSessionState.Active)
                {
                    RemoteSilentWarning = silent;
                }
            }),
            onAudioRouteOrConfigChanged: () => PostToUi(() =>
            {
                if (State == CallSessionState.Active)
                {
                    _callEndMonitor.RecordRouteOrConfigChange();
                }
            }));

        if (streams.Mic is { } micStream)
        {
            await _speechEngine.StartChannelAsync(AudioChannel.LocalMic, micStream, ForwardTranscriptionUpdate);
        }
        if (streams.Remote is { } remoteStream)
        {
            await _speechEngine.StartChannelAsync(AudioChannel.RemoteSystem, remoteStream, ForwardTranscriptionUpdate);
        }
    }

    private void ForwardAudioLevel(AudioLevelThrottle throttle, AudioChannel channel, float level)
    {
        if (throttle.Ingest(level) is not { } throttled)
        {
            return;
        }
        PostToUi(() =>
        {
            if (State != CallSessionState.Active)
            {
                return;
            }
            if (channel == AudioChannel.LocalMic)
            {
                MicLevel = throttled;
            }
            else
            {
                RemoteLevel = throttled;
            }
            _callEndMonitor.RecordAudioLevel(channel, throttled);
        });
    }

    private void ForwardTranscriptionUpdate(TranscriptionUpdate update) => PostToUi(() =>
    {
        if (_drainingEngineFinals && State == CallSessionState.Finishing)
        {
            CommitTrailingFinal(update);
        }
        else
        {
            HandleTranscriptionUpdate(update);
        }
    });

    private async Task StopCaptureAndSpeechAsync()
    {
        try
        {
            _audioCapture.Stop();
            await _speechEngine.StopAllAsync();
        }
#pragma warning disable CA1031 // Teardown must not strand the session; upstream's equivalents cannot throw.
        catch (Exception error)
#pragma warning restore CA1031
        {
            _log.Warn("session", $"Audio/speech teardown failed: {error.Message}");
        }
    }

    private void ConfigurePersistentSessions(AppSettings settings, IReadOnlyList<string> vocabulary)
    {
        _persistentCoachSession = _backendFactory is null && settings.BackendChoice != AgentBackendChoice.CodexOnly
            ? _agentRuntime.CreatePersistentSession(new PersistentSessionSpec(
                CliPathOverride: settings.ClaudeCLIPath,
                SystemPrompt: PromptTemplates.FastCoachSystem(settings),
                Model: settings.ClaudeFastModel.Length == 0 ? "claude-haiku-4-5" : settings.ClaudeFastModel,
                Effort: "low",
                AllowTools: false,
                ReadOnly: true,
                AllowWebSearch: false,
                MaxTurnsBeforeRecycle: 55,
                WorkingDirectory: settings.WorkingDirectory,
                MaxTurnsPerRequest: 1,
                DisableThinking: true,
                IncludeMCPServers: false,
                IncludeCloudMCPServers: false,
                IncludeUserSkills: false))
            : null;

        _warmResearchSession = _backendFactory is null && settings.BackendChoice == AgentBackendChoice.ClaudeOnly
            ? _agentRuntime.CreatePersistentSession(new PersistentSessionSpec(
                CliPathOverride: settings.ClaudeCLIPath,
                SystemPrompt: PromptTemplates.ResearchWorkerSystem(settings, vocabulary),
                Model: settings.ClaudeDeepModel.Length == 0 ? "sonnet" : settings.ClaudeDeepModel,
                Effort: "low",
                AllowTools: true,
                ReadOnly: true,
                AllowWebSearch: settings.AllowWebSearch,
                MaxTurnsBeforeRecycle: 6,
                WorkingDirectory: settings.WorkingDirectory,
                MaxTurnsPerRequest: 10,
                DisableThinking: true,
                IncludeMCPServers: true,
                IncludeCloudMCPServers: false,
                IncludeUserSkills: true))
            : null;
    }

    private void LaunchPrewarmTask(AppSettings settings)
    {
        var extractor = settings.UseOnDeviceExtractor ? _questionExtractor : null;
        var coachSession = _persistentCoachSession;
        var researchSession = _warmResearchSession;
        _prewarmTask?.Cancel();
        _prewarmTask = StartUiTask(async _ =>
        {
            if (extractor is not null)
            {
                await extractor.PrewarmAsync();
            }
            await Task.WhenAll(
                coachSession?.PrewarmAsync() ?? Task.CompletedTask,
                researchSession?.PrewarmAsync() ?? Task.CompletedTask);
        });
    }

    internal void DiscardPendingAutoEndState()
    {
        var wasPending = PendingAutoEnd is not null;
        PendingAutoEnd = null;
        PendingGraceSegments.Clear();
        PendingGraceEchoRemovals.Clear();
        if (wasPending)
        {
            OnPendingAutoEndChanged?.Invoke(null);
        }
    }

    internal static CalendarMeetingTiming CalendarTiming(CalendarMeetingContext meeting) => new(
        meeting.StartDate,
        meeting.EndDate,
        meeting.IsAllDay,
        hasExternalAttendees: meeting.ExternalAttendees.Count > 0,
        meeting.HasVideoConferenceLink);

    /// <summary>
    /// Clears the HUD safely in any non-finishing state: when idle, a full <see cref="ClearSession"/>; during a
    /// call, only cards, brief, docs, and likely-next questions (capture and transcript are untouched).
    /// </summary>
    public void ClearUI()
    {
        switch (State)
        {
            case CallSessionState.Idle:
                ClearSession();
                break;
            case CallSessionState.Starting:
            case CallSessionState.Active:
                ErrorMessage = null;
                Dossier = null;
                Guid[] clearedIDs = [.. Tips.Select(t => t.Id)];
                Tips = [];
                ReferencedLinks = [];
                PreemptedQuestions = [];
                LastExtractorSummary = null;
                if (clearedIDs.Length > 0)
                {
                    StartUiTask(async _ =>
                    {
                        foreach (var id in clearedIDs)
                        {
                            await _contextStore.RemoveActiveCard(id);
                        }
                    });
                }
                break;
            case CallSessionState.Finishing:
            default:
                break;
        }
    }

    /// <summary>Clears idle session state (cards, transcript preview, dossier, and last post-call report).</summary>
    public void ClearSession()
    {
        if (State != CallSessionState.Idle)
        {
            return;
        }
        _sessionGeneration++;
        CancelActiveMemoryConsolidation();
        foreach (var task in _inFlightTopicTasks.Values)
        {
            task.Cancel();
        }
        _inFlightTopicTasks.Clear();
        ActiveCallName = "Live Call";
        SessionOrigin = new SessionOrigin.Manual();
        ActiveCalendarMeeting = null;
        _activeExportPath = null;
        ResumableMarkdownPath = null;
        ResumableEndedAt = null;
        PendingAutoEnd = null;
        PendingGraceSegments.Clear();
        PendingGraceEchoRemovals.Clear();
        ForceCoachContextReseed = false;
        IsPendingAutoFinalize = false;
        _queuedAutoFinalize = null;
        LastCallEndReason = null;
        LastEndedTrackedFamilyKey = null;
        StartedAt = null;
        ErrorMessage = null;
        RemoteSilentWarning = false;
        Transcript = [];
        VolatileLocalText = "";
        VolatileRemoteText = "";
        Dossier = null;
        Tips = [];
        ReferencedLinks = [];
        PreemptedQuestions = [];
        Workers = [];
        LastExtractorSummary = null;
        LastReport = null;
        LastMemoryStatusMessage = null;
        _lastCallMemoryPayload = null;
        ResetSessionMemoryState();
        _lastPreemptorSegmentCount = 0;
        _lastCoachNudgeAt = null;
        _preemptorCardUpdateState.Clear();
        _failedUnsolicitedQueries.Clear();
        StartUiTask(_ => _contextStore.Reset());
    }

    // MARK: - Manual Controls & UI Actions

    /// <summary>Injects a manual transcript utterance (exercises the full agent pipeline without a call).</summary>
    public void InjectSimulatedUtterance(AudioChannel channel, string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        var trimmed = SwiftText.TrimWhitespaceAndNewlines(text);
        if (trimmed.Length == 0)
        {
            return;
        }
        HandleTranscriptionUpdate(new TranscriptionUpdate(channel, trimmed, IsFinal: true, _nowProvider()));
    }

    /// <summary>Manually dispatches a high-priority research worker from the HUD "Ask Cue" bar.</summary>
    public void AskManualQuestion(string query)
    {
        ArgumentNullException.ThrowIfNull(query);
        var trimmed = SwiftText.TrimWhitespaceAndNewlines(query);
        if (trimmed.Length == 0)
        {
            return;
        }
        if (PendingAutoEnd is not null)
        {
            KeepListening();
        }
        RecordManualAskQuery(trimmed);
        // Windows: manual Ask Cue questions bypass the background anti-spam silence gate.
        DispatchResearchWorker(trimmed, "Directly asked by user during call", bypassDedupe: true, isUserQuestion: true);
    }

    public void TogglePin(Guid tipID)
    {
        if (IndexOfTip(tipID) is { } idx)
        {
            var toggled = Tips[idx] with { IsPinned = !Tips[idx].IsPinned };
            ReplaceTip(idx, toggled);
            if (toggled.IsPinned)
            {
                RecordPinnedTip(toggled);
            }
        }
    }

    public void DismissTip(Guid tipID)
    {
        if (IndexOfTip(tipID) is { } idx)
        {
            var wasAlreadyDismissed = Tips[idx].IsDismissed;
            var dismissed = Tips[idx] with { IsDismissed = true };
            ReplaceTip(idx, dismissed);
            if (!wasAlreadyDismissed)
            {
                RecordDismissedTip(dismissed);
            }
        }
        StartUiTask(_ => _contextStore.RemoveActiveCard(tipID));
    }

    public void ToggleChecklistItem(Guid cardID, Guid itemID)
    {
        if (IndexOfTip(cardID) is not { } cardIdx || Tips[cardIdx].Visual is not CardVisual.Checklist checklist)
        {
            return;
        }
        ChecklistItem[] items = [.. checklist.Items];
        var itemIdx = Array.FindIndex(items, i => i.Id == itemID);
        if (itemIdx < 0)
        {
            return;
        }
        items[itemIdx] = items[itemIdx] with { IsChecked = !items[itemIdx].IsChecked };
        ReplaceTip(cardIdx, Tips[cardIdx] with { Visual = new CardVisual.Checklist(items) });
    }

    /// <summary>Populates sample rich visual cards and clickable Google Doc/Sheet chips for quick UI previewing.</summary>
    public void InjectDemoRichCards()
    {
        var sheetLink = new CardLink(
            "Q4 Financial Model",
            "https://docs.google.com/spreadsheets/d/1example-sheet-id/edit",
            LinkKind.GoogleSheet);
        var docLink = new CardLink(
            "Q4 Launch Plan",
            "https://docs.google.com/document/d/1example-doc-id/edit",
            LinkKind.GoogleDoc);
        var slidesLink = new CardLink(
            "Product Roadmap Deck",
            "https://docs.google.com/presentation/d/1example-slides-id/edit",
            LinkKind.GoogleSlides);

        var metricsCard = new TipCard(
            TipKind.Research,
            "Q4 Growth & Pricing Snapshot",
            [
                "Enterprise tier accounts for 62% of net new ARR.",
                "Target gross margin remains above 74% across regions.",
            ],
            detail: "Pulled from the latest quarterly forecast spreadsheet; assumes phased enterprise rollout across North America and EU.",
            links: new[] { sheetLink, slidesLink },
            visual: new CardVisual.Metrics(new MetricItem[]
            {
                new("ARR", "$2.4M", "+34% YoY", "green"),
                new("Runway", "24 mo", "Current burn", "cyan"),
                new("ACV", "$18k", "Enterprise", "blue"),
            }),
            priority: TipPriority.High);

        var chartCard = new TipCard(
            TipKind.Research,
            "Planned Q4 Budget Split ($M)",
            ["Most budget is focused on core engineering and customer rollout."],
            links: new[] { sheetLink },
            visual: new CardVisual.Chart(new ChartVisual(
                [
                    new ChartPoint("Engineering", 2.1, "cyan"),
                    new ChartPoint("Go-to-Market", 1.2, "green"),
                    new ChartPoint("Support", 0.7, "purple"),
                    new ChartPoint("Operations", 0.4, "orange"),
                ],
                ChartStyle.HorizontalBar,
                unit: "$M",
                caption: "Illustrative quarterly allocation")),
            priority: TipPriority.Medium);

        var checklistCard = new TipCard(
            TipKind.Nudge,
            "Hit These 3 Points Before Wrapping",
            [],
            links: new[] { docLink },
            visual: new CardVisual.Checklist(new ChecklistItem[]
            {
                new("Confirm next week's design review date"),
                new("Align on Q4 milestone success criteria"),
                new("Share link to updated onboarding doc"),
            }),
            priority: TipPriority.Medium);

        foreach (var card in (TipCard[])[chartCard, checklistCard, metricsCard])
        {
            InsertTip(card);
        }
        MergeReferencedLinks([sheetLink, docLink, slidesLink]);
    }

    // MARK: - Shared Internal Helpers

    /// <summary>
    /// Inserts or updates a Living Topic Card in place:
    /// 1. Matches by <paramref name="targetCardID"/>, else exact normalized topic key, else exact normalized title
    ///    against non-dismissed research cards.
    /// 2. When matched, preserves id and pin, increments the revision, refreshes the update time, clears
    ///    <c>IsUpdating</c>, merges deduplicated links and sources, adopts or merges bullets/detail/visual, and
    ///    bubbles the card to the top of unpinned cards (right below any pinned cards).
    /// 3. When new, inserts at the top (below pinned cards) and enforces <see cref="MaxRetainedTips"/>.
    /// </summary>
    public TipCard UpsertTipCard(Guid? targetCardID, string? topicKey, TipCard newTip, bool preserveExistingContent = false)
    {
        var normalizedRequestedKey = CallContextStore.NormalizeTopicKey(topicKey ?? newTip.TopicKey ?? "");

        var matchedIndex = -1;
        var tips = Tips.ToList();

        // 1. Explicit target card match
        if (targetCardID is { } target)
        {
            matchedIndex = tips.FindIndex(t => t.Id == target && !t.IsDismissed);
        }

        // 2. Exact normalized topic key match
        if (matchedIndex < 0 && normalizedRequestedKey.Length > 0)
        {
            matchedIndex = tips.FindIndex(existing =>
            {
                if (existing.IsDismissed)
                {
                    return false;
                }
                var existingKey = CallContextStore.NormalizeTopicKey(existing.TopicKey ?? "");
                return existingKey.Length > 0 && existingKey == normalizedRequestedKey;
            });
        }

        // 3. Exact normalized title match against non-dismissed research cards
        if (matchedIndex < 0 && newTip.Kind != TipKind.Dossier)
        {
            var normalizedNewTitle = CallContextStore.NormalizeTopicKey(newTip.Title);
            if (normalizedNewTitle.Length > 0)
            {
                matchedIndex = tips.FindIndex(existing =>
                {
                    if (existing.IsDismissed || existing.Kind != TipKind.Research)
                    {
                        return false;
                    }
                    var normalizedExistingTitle = CallContextStore.NormalizeTopicKey(existing.Title);
                    return normalizedExistingTitle.Length > 0 && normalizedExistingTitle == normalizedNewTitle;
                });
            }
        }

        if (matchedIndex >= 0)
        {
            var existing = tips[matchedIndex];
            var isReactiveCollisionMerge = targetCardID is null || preserveExistingContent;

            var existingNormalizedKey = CallContextStore.NormalizeTopicKey(existing.TopicKey ?? "");
            var titleNormalizedKey = CallContextStore.NormalizeTopicKey(newTip.Title);
            var mergedKey = FirstNonEmpty(normalizedRequestedKey, existingNormalizedKey, titleNormalizedKey);

            // Merge and deduplicate links by canonical normalized URL
            var seenLinkKeys = new HashSet<string>(StringComparer.Ordinal);
            CardLink[] mergedLinks = [.. existing.Links.Concat(newTip.Links).Where(l => seenLinkKeys.Add(l.CanonicalKey))];

            // Merge and deduplicate sources case-insensitively
            var mergedSources = DedupeTrimmedLines(existing.Sources.Concat(newTip.Sources), int.MaxValue);

            var trimmedNewTitle = SwiftText.TrimWhitespaceAndNewlines(newTip.Title);
            var resolvedTitle = trimmedNewTitle.Length == 0 ? existing.Title : newTip.Title;

            EquatableArray<string> resolvedBullets;
            if (isReactiveCollisionMerge)
            {
                resolvedBullets = DedupeTrimmedLines(existing.Bullets.Concat(newTip.Bullets), 5);
            }
            else
            {
                string[] cleanedNewBullets = [.. newTip.Bullets.Select(SwiftText.TrimWhitespaceAndNewlines).Where(b => b.Length > 0)];
                resolvedBullets = cleanedNewBullets.Length == 0 ? existing.Bullets : cleanedNewBullets.Take(5).ToArray();
            }

            var existingDetail = existing.Detail is { } oldDetail ? SwiftText.TrimWhitespaceAndNewlines(oldDetail) : null;
            var newDetail = newTip.Detail is { } freshDetail ? SwiftText.TrimWhitespaceAndNewlines(freshDetail) : null;
            string? resolvedDetail;
            if (isReactiveCollisionMerge
                && !string.IsNullOrEmpty(existingDetail)
                && !string.IsNullOrEmpty(newDetail)
                && !string.Equals(existingDetail.ToLowerInvariant(), newDetail.ToLowerInvariant(), StringComparison.Ordinal))
            {
                resolvedDetail = $"{existingDetail}\n\n{newDetail}";
            }
            else if (!string.IsNullOrEmpty(newDetail))
            {
                resolvedDetail = newDetail;
            }
            else
            {
                resolvedDetail = existing.Detail;
            }

            var updated = new TipCard(
                existing.Kind,
                resolvedTitle,
                resolvedBullets,
                detail: resolvedDetail,
                sources: mergedSources,
                links: mergedLinks,
                visual: newTip.Visual ?? existing.Visual,
                priority: existing.Priority > newTip.Priority ? existing.Priority : newTip.Priority,
                createdAt: existing.CreatedAt,
                isPinned: existing.IsPinned,
                isDismissed: false,
                topicKey: mergedKey,
                revision: existing.Revision + 1,
                updatedAt: DateTimeOffset.UtcNow,
                isUpdating: false,
                id: existing.Id);

            tips.RemoveAt(matchedIndex);
            InsertBelowPinned(tips, updated);
            Tips = Pruned(tips);
            return updated;
        }

        // Insert a new card at the top of unpinned cards (or the very top if pinned)
        var fallbackTitleKey = CallContextStore.NormalizeTopicKey(newTip.Title);
        var inserted = newTip with
        {
            TopicKey = FirstNonEmpty(normalizedRequestedKey, fallbackTitleKey),
            IsUpdating = false,
        };

        InsertBelowPinned(tips, inserted);
        _totalTipsShown++;
        Tips = Pruned(tips);
        return inserted;
    }

    internal void SetCardUpdating(Guid cardID, bool isUpdating)
    {
        if (IndexOfTip(cardID) is { } idx)
        {
            ReplaceTip(idx, Tips[idx] with { IsUpdating = isUpdating });
        }
    }

    /// <summary>
    /// Inserts a new tip card at the front and enforces <see cref="MaxRetainedTips"/> by evicting the oldest
    /// dismissed tips first, then the oldest unpinned tips, preserving pinned and latest cards.
    /// </summary>
    internal void InsertTip(TipCard card)
    {
        _totalTipsShown++;
        Tips = Pruned([card, .. Tips]);
    }

    private static List<TipCard> Pruned(List<TipCard> tips)
    {
        while (tips.Count > MaxRetainedTips && tips.FindLastIndex(t => t.IsDismissed) is var dismissed and >= 0)
        {
            tips.RemoveAt(dismissed);
        }
        while (tips.Count > MaxRetainedTips && tips.FindLastIndex(t => !t.IsPinned) is var unpinned and >= 0)
        {
            tips.RemoveAt(unpinned);
        }
        if (tips.Count > MaxRetainedTips)
        {
            tips.RemoveRange(MaxRetainedTips, tips.Count - MaxRetainedTips);
        }
        return tips;
    }

    private void AddWorker(ResearchWorkerStatus status)
    {
        List<ResearchWorkerStatus> workers = [status, .. Workers];
        while (workers.Count > MaxRetainedWorkers && workers.FindLastIndex(w => w.State != WorkerState.Running) is var finished and >= 0)
        {
            workers.RemoveAt(finished);
        }
        if (workers.Count > MaxRetainedWorkers)
        {
            workers.RemoveRange(MaxRetainedWorkers, workers.Count - MaxRetainedWorkers);
        }
        Workers = workers;
    }

    internal void MergeReferencedLinks(EquatableArray<CardLink> links, ulong? expectedGeneration = null)
    {
        if (links.Count == 0)
        {
            return;
        }
        var targetGeneration = expectedGeneration ?? _sessionGeneration;
        if (targetGeneration != _sessionGeneration)
        {
            return;
        }
        StartUiTask(async _ =>
        {
            if (_sessionGeneration != targetGeneration)
            {
                return;
            }
            var added = await _contextStore.RegisterLinks(links);
            if (added.Count == 0 || _sessionGeneration != targetGeneration)
            {
                return;
            }
            var seen = new HashSet<string>(ReferencedLinks.Select(l => l.CanonicalKey), StringComparer.Ordinal);
            var merged = ReferencedLinks.ToList();
            foreach (var link in added)
            {
                if (!seen.Add(link.CanonicalKey))
                {
                    continue;
                }
                if (merged.Count >= CallContextStore.MaxReferencedLinks)
                {
                    break;
                }
                merged.Add(link);
            }
            if (merged.Count != ReferencedLinks.Count)
            {
                ReferencedLinks = merged;
            }
        });
    }

    private IAgentBackend MakeBackend(AgentRole role, AppSettings settings)
    {
        if (_backendFactory is not null)
        {
            return _backendFactory(role, settings);
        }
        var useCodex = settings.BackendChoice == AgentBackendChoice.CodexOnly
            || (settings.BackendChoice == AgentBackendChoice.HybridClaudeCodex
                && role is AgentRole.ResearchWorker or AgentRole.PostCallSync);
        return useCodex
            ? _agentRuntime.CreateCodexBackend(settings.CodexCLIPath)
            : _agentRuntime.CreateClaudeBackend(settings.ClaudeCLIPath);
    }

    private static string? ModelForRole(AgentRole role, AppSettings settings)
    {
        string? Codex() => settings.CodexModel.Length == 0 ? null : settings.CodexModel;
        string? Fast() => settings.ClaudeFastModel.Length == 0 ? "claude-haiku-4-5" : settings.ClaudeFastModel;
        string? Deep() => settings.ClaudeDeepModel.Length == 0 ? null : settings.ClaudeDeepModel;

        var isFastRole = role is AgentRole.FastCoach or AgentRole.PreCallBrief or AgentRole.Preemptor;
        return settings.BackendChoice switch
        {
            AgentBackendChoice.CodexOnly => Codex(),
            AgentBackendChoice.HybridClaudeCodex when role is AgentRole.ResearchWorker or AgentRole.PostCallSync => Codex(),
            _ => isFastRole ? Fast() : Deep(),
        };
    }

    private static TipPriority ParsePriority(string? value) => value?.ToLowerInvariant() switch
    {
        "high" => TipPriority.High,
        "low" => TipPriority.Low,
        _ => TipPriority.Medium,
    };

    private int? IndexOfTip(Guid id)
    {
        for (var i = 0; i < Tips.Count; i++)
        {
            if (Tips[i].Id == id)
            {
                return i;
            }
        }
        return null;
    }

    private void ReplaceTip(int index, TipCard card)
    {
        TipCard[] copy = [.. Tips];
        copy[index] = card;
        Tips = copy;
    }

    private static void InsertBelowPinned(List<TipCard> tips, TipCard card)
    {
        var index = card.IsPinned ? 0 : tips.FindIndex(t => !t.IsPinned);
        tips.Insert(index < 0 ? tips.Count : index, card);
    }

    private static string? FirstNonEmpty(params string[] candidates) => candidates.FirstOrDefault(c => c.Length > 0);

    private static string[] DedupeTrimmedLines(IEnumerable<string> lines, int limit)
    {
        var seen = new HashSet<string>(StringComparer.Ordinal);
        return [.. lines
            .Select(SwiftText.TrimWhitespaceAndNewlines)
            .Where(line => line.Length > 0 && seen.Add(line.ToLowerInvariant()))
            .Take(limit)];
    }

    private static string Flag(bool value) => value ? "true" : "false";

    /// <summary>
    /// Windows: stops timers and background work when the app exits. It does not export; end the session first.
    /// </summary>
    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }
        _disposed = true;
        try
        {
            _disposalCts.Cancel();
        }
        catch (ObjectDisposedException)
        {
        }
        _disposalCts.Dispose();
        _callEndMonitor.Stop();
        if (State is CallSessionState.Active or CallSessionState.Starting)
        {
            _audioCapture.Stop();
            // Windows (plan 036): non-blocking stop avoids deadlocking a single-threaded WPF UI dispatcher during shutdown.
            _ = StopSpeechOnDisposeAsync();
        }
        foreach (var task in new[] { _prewarmTask, DebounceTask, _coachLoopTask, _preemptLoopTask, BriefingTask, MidCallMemoryHydrationTask, _memoryConsolidationTask })
        {
            task?.Cancel();
        }
        foreach (var task in ActiveResearchTasks.Values)
        {
            task.Cancel();
        }
        _ = _persistentCoachSession?.StopAsync();
        _ = _warmResearchSession?.StopAsync();
    }

    private async Task StopSpeechOnDisposeAsync()
    {
        try
        {
            await _speechEngine.StopAllAsync().ConfigureAwait(false);
        }
#pragma warning disable CA1031 // Best-effort non-blocking teardown on Dispose; must not raise an unobserved task exception.
        catch (Exception error)
#pragma warning restore CA1031
        {
            _log.Warn("session", $"Speech teardown on dispose failed: {error.Message}");
        }
    }
}
