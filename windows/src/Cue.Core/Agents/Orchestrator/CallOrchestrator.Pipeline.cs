// Ported from macos/Sources/CueCore/Agents/Orchestrator/CallOrchestrator+Pipeline.swift @ upstream 3c93cab
// Speech ingestion, the event-driven Tier-0/Tier-1 coach pipeline, and the preemptor loop.
using Cue.Core.Models;
using Cue.Core.Transcription;

namespace Cue.Core.Agents.Orchestrator;

public sealed partial class CallOrchestrator
{
    private readonly List<Task> _trailingCommits = [];

    // MARK: - Transcription Handling

    internal void HandleTranscriptionUpdate(TranscriptionUpdate update)
    {
        if (State != CallSessionState.Active || IsPendingAutoFinalize)
        {
            return;
        }

        if (!update.IsFinal)
        {
            if (update.Channel == AudioChannel.LocalMic)
            {
                VolatileLocalText = update.Text;
            }
            else
            {
                VolatileRemoteText = update.Text;
            }
            _callEndMonitor.RecordVolatileSpeech(update.Channel, update.Text, update.Timestamp);
            return;
        }

        if (update.Channel == AudioChannel.LocalMic)
        {
            VolatileLocalText = "";
        }
        else
        {
            VolatileRemoteText = "";
        }
        var seg = MakeSegment(update);

        if (PendingAutoEnd is not null)
        {
            StageTranscriptionSegmentDuringSoftPause(seg);
            return;
        }

        if (EvaluateAgainst(seg, Transcript, "") is not { } echoIDs)
        {
            return;
        }
        if (echoIDs.Count > 0)
        {
            _log.Info("transcript", $"Replaced {echoIDs.Count} mic echo(es) with clean remote: {Preview(seg.Text, 60)}");
            Transcript = [.. Transcript.Where(s => !echoIDs.Contains(s.Id))];
        }
        AppendBoundedLiveTranscript(seg);
        _callEndMonitor.RecordAcceptedFinalSegment(seg, echoIDs.Count);
        MaybeHydrateMemoryEntitiesMidCall(seg);
        StartUiTask(async _ =>
        {
            foreach (var echoID in echoIDs)
            {
                await _contextStore.RemoveSegment(echoID);
            }
            await _contextStore.AppendFinalSegment(seg);
            ScheduleEventDrivenPipeline(seg);
        });
    }

    private TranscriptSegment MakeSegment(TranscriptionUpdate update) => new(
        update.Channel,
        update.Text,
        speakerLabel: update.Channel == AudioChannel.LocalMic ? _settingsStore.Settings.UserDisplayName : "Remote",
        isFinal: true,
        timestamp: update.Timestamp);

    /// <summary>Runs the transcript cleaner; <c>null</c> means drop, otherwise the echo segment ids to remove.</summary>
    private IReadOnlyList<Guid>? EvaluateAgainst(TranscriptSegment seg, IReadOnlyList<TranscriptSegment> history, string phase)
    {
        switch (TranscriptCleaner.Evaluate(seg, history))
        {
            case TranscriptCleaningDecision.Drop drop:
                _log.Info("transcript", $"Dropped {seg.Channel.RawValue}{phase} ({drop.Reason}): {Preview(seg.Text, 60)}");
                _log.RecordMetric(
                    "transcript.drop",
                    fields: new Dictionary<string, string> { ["reason"] = drop.Reason, ["channel"] = seg.Channel.RawValue });
                return null;
            case TranscriptCleaningDecision.AcceptAndRemoveEcho echo:
                return [echo.EchoSegmentID];
            case TranscriptCleaningDecision.AcceptAndRemoveEchoes echoes:
                return [.. echoes.EchoSegmentIDs];
            default:
                return [];
        }
    }

    /// <summary>
    /// Windows: commits a final flushed by the engine while the session is finishing, so it reaches the export.
    /// No coach, research, or call-end triggers run.
    /// </summary>
    private void CommitTrailingFinal(TranscriptionUpdate update)
    {
        if (!update.IsFinal)
        {
            return;
        }
        var seg = MakeSegment(update);
        if (EvaluateAgainst(seg, Transcript, " at stop") is not { } echoIDs)
        {
            return;
        }
        Transcript = [.. Transcript.Where(s => !echoIDs.Contains(s.Id))];
        AppendBoundedLiveTranscript(seg);
        _trailingCommits.Add(CommitAsync());

        async Task CommitAsync()
        {
            foreach (var echoID in echoIDs)
            {
                await _contextStore.RemoveSegment(echoID);
            }
            await _contextStore.AppendFinalSegment(seg);
        }
    }

    private async Task DrainTrailingCommitsAsync()
    {
        while (_trailingCommits.Count > 0)
        {
            var pending = _trailingCommits.ToArray();
            _trailingCommits.Clear();
            await Task.WhenAll(pending);
        }
    }

    private void StageTranscriptionSegmentDuringSoftPause(TranscriptSegment seg)
    {
        IEnumerable<TranscriptSegment> committedHistory = PendingGraceEchoRemovals.Count == 0
            ? Transcript
            : Transcript.Where(s => !PendingGraceEchoRemovals.Contains(s.Id));
        TranscriptSegment[] evaluationHistory = [.. committedHistory, .. PendingGraceSegments];

        if (EvaluateAgainst(seg, evaluationHistory, " during soft-pause") is not { } echoIDs)
        {
            return;
        }
        if (echoIDs.Count > 0)
        {
            _log.Info("transcript", $"Staged clean remote replacing {echoIDs.Count} mic echo(es) during soft-pause: {Preview(seg.Text, 60)}");
        }
        foreach (var echoID in echoIDs)
        {
            RecordStagedEchoRemoval(echoID);
        }
        PendingGraceSegments.Add(seg);
        _callEndMonitor.RecordAcceptedFinalSegment(seg, echoIDs.Count);
    }

    private void RecordStagedEchoRemoval(Guid echoID)
    {
        var stagedIdx = PendingGraceSegments.FindIndex(s => s.Id == echoID);
        if (stagedIdx >= 0)
        {
            PendingGraceSegments.RemoveAt(stagedIdx);
        }
        else
        {
            PendingGraceEchoRemovals.Add(echoID);
        }
    }

    /// <summary>
    /// Cancels the pending auto-end, applies any deferred echo removals, and flushes all staged grace segments
    /// into the transcript and context store with zero lost words before resuming normal coach triggers.
    /// </summary>
    internal void CancelPendingAutoEndAndFlushGraceBuffer()
    {
        var wasPending = PendingAutoEnd is not null;
        HashSet<Guid> echoRemovals = [.. PendingGraceEchoRemovals];
        TranscriptSegment[] stagedSegments = [.. PendingGraceSegments];

        PendingAutoEnd = null;
        PendingGraceEchoRemovals.Clear();
        PendingGraceSegments.Clear();

        if (wasPending)
        {
            OnPendingAutoEndChanged?.Invoke(null);
        }

        if (State != CallSessionState.Active)
        {
            return;
        }

        if (echoRemovals.Count > 0)
        {
            Transcript = [.. Transcript.Where(s => !echoRemovals.Contains(s.Id))];
        }
        foreach (var seg in stagedSegments)
        {
            AppendBoundedLiveTranscript(seg);
        }

        if (echoRemovals.Count > 0 || stagedSegments.Length > 0)
        {
            StartUiTask(async _ =>
            {
                foreach (var echoID in echoRemovals)
                {
                    await _contextStore.RemoveSegment(echoID);
                }
                foreach (var seg in stagedSegments)
                {
                    await _contextStore.AppendFinalSegment(seg);
                }
                if (State != CallSessionState.Active || PendingAutoEnd is not null)
                {
                    return;
                }
                foreach (var seg in stagedSegments)
                {
                    ScheduleEventDrivenPipeline(seg);
                }
            });
        }
    }

    private void AppendBoundedLiveTranscript(TranscriptSegment segment)
    {
        TranscriptSegment[] appended = [.. Transcript, segment];
        Transcript = appended.Length > MaxLiveTranscriptSegments
            ? appended[^MaxLiveTranscriptSegments..]
            : appended;
    }

    // MARK: - Workstream 2: Event-Driven 3-Tier Extractor + Fast Reflex Coach

    /// <summary>
    /// Schedules an event-driven pipeline pass with adaptive debounce: a fast trigger (~0.6-1.5s) when the remote
    /// side speaks or a question arrives, and a wider batch window (max(5, coach interval)) when only the local
    /// user is monologuing, so the coach evaluates complete thoughts instead of fragments.
    /// </summary>
    internal void ScheduleEventDrivenPipeline(TranscriptSegment segment)
    {
        if (State != CallSessionState.Active || PendingAutoEnd is not null)
        {
            return;
        }

        var isRemote = segment.Channel == AudioChannel.RemoteSystem;
        var hasQuestionMark = segment.Text.Contains('?', StringComparison.Ordinal);
        var isQuestion = HeuristicSpeechTrigger.ContainsLikelyQuestion([segment]);
        var isResearchSignal = HeuristicSpeechTrigger.ContainsResearchSignal([segment]);
        if (!hasQuestionMark && !isResearchSignal && HeuristicSpeechTrigger.IsBackchannelOnly(segment))
        {
            return;
        }
        var isFastTriggerChannel = isRemote || hasQuestionMark;
        var isUrgent = hasQuestionMark || (isRemote && (isQuestion || isResearchSignal));
        if (!(isUrgent || isQuestion || isResearchSignal || HeuristicSpeechTrigger.IsSubstantive([segment])))
        {
            return;
        }

        if (_isPipelineTurnActive)
        {
            _pendingRerunAfterCoach = true;
            return;
        }

        // Never downgrade an already-pending urgent question/research timer with a slower normal timer
        if (DebounceTask is not null && _pendingDebounceIsUrgent && !isUrgent)
        {
            return;
        }

        double delay;
        if (isFastTriggerChannel)
        {
            delay = hasQuestionMark || isQuestion ? 0.60 : (isResearchSignal ? 0.90 : 1.50);
            if (!isUrgent && _lastPipelineRunAt is { } lastRun)
            {
                delay = Math.Max(delay, 1.50 - (DateTimeOffset.UtcNow - lastRun).TotalSeconds);
            }
        }
        else
        {
            var wideBatchWindow = Math.Max(5.0, _settingsStore.Settings.CoachIntervalSeconds);
            delay = wideBatchWindow;
            if (_lastPipelineRunAt is { } lastRun)
            {
                delay = Math.Max(delay, wideBatchWindow - (DateTimeOffset.UtcNow - lastRun).TotalSeconds);
            }
        }

        DebounceTask?.Cancel();
        _pendingDebounceIsUrgent = isUrgent;
        DebounceTask = StartUiTask(async task =>
        {
            await Task.Delay(TimeSpan.FromSeconds(delay), task.Token);
            if (task.IsCancelled)
            {
                return;
            }
            DebounceTask = null;
            _pendingDebounceIsUrgent = false;
            await RunCoachTurnIfNeededAsync(task.Token);
        });
    }

    /// <summary>Low-frequency safety sweep (every 12s) in case continuous rapid speech kept resetting the debounce.</summary>
    private void StartCoachLoop()
    {
        _coachLoopTask?.Cancel();
        _coachLoopTask = StartUiTask(async task =>
        {
            while (!task.IsCancelled)
            {
                await Task.Delay(TimeSpan.FromSeconds(12), task.Token);
                await RunCoachTurnIfNeededAsync(task.Token);
            }
        });
    }

    internal async Task RunCoachTurnIfNeededAsync(CancellationToken cancellationToken = default)
    {
        // Single synchronous re-entrancy guard BEFORE any await prevents concurrent debounce + sweep collisions
        if (State != CallSessionState.Active || PendingAutoEnd is not null || _isPipelineTurnActive)
        {
            return;
        }
        _isPipelineTurnActive = true;
        try
        {
            await RunCoachTurnAsync(cancellationToken);
        }
        finally
        {
            _isPipelineTurnActive = false;
            IsExtractingIntents = false;
            IsCoachingTurnActive = false;
            _lastPipelineRunAt = DateTimeOffset.UtcNow;
            if (State == CallSessionState.Active && PendingAutoEnd is null && _pendingRerunAfterCoach)
            {
                _pendingRerunAfterCoach = false;
                StartUiTask(task => RunCoachTurnIfNeededAsync(task.Token));
            }
        }
    }

    private async Task RunCoachTurnAsync(CancellationToken cancellationToken)
    {
        var expectedGeneration = _sessionGeneration;
        var previousCursor = await _contextStore.CurrentCoachedSegmentCount();
        var (delta, tail) = await _contextStore.ConsumeTranscriptDeltaForCoach();
        if (State != CallSessionState.Active || cancellationToken.IsCancellationRequested || delta.Count == 0)
        {
            return;
        }
        if (PendingAutoEnd is not null)
        {
            await _contextStore.RollbackTranscriptCursor(previousCursor);
            return;
        }

        // Drop pure filler ("yeah", "okay", "uh-huh") before touching any LLM
        if (!HeuristicSpeechTrigger.IsSubstantive(delta))
        {
            _log.Info("extractor", $"Skipped filler-only delta ({delta.Count} segments)");
            return;
        }

        var newestUtteranceTime = delta[delta.Count - 1].Timestamp;
        var currentSettings = _settingsStore.Settings;
        IReadOnlyList<string> quickFocusForTier1 = [];

        // TIER 0: on-device extraction of questions and research topics. Windows: skipped when no extractor is injected.
        if (currentSettings.UseOnDeviceExtractor && _questionExtractor is { IsAvailable: true } extractor)
        {
            IsExtractingIntents = true;
            var compactHeader = await _contextStore.RenderCompactCallHeader();
            var currentDossier = await _contextStore.CurrentDossier();
            var extraction = await extractor.ExtractAsync(
                tail,
                delta,
                compactHeader,
                existingTopics: [],
                ActiveVocabulary(currentSettings, currentDossier),
                currentSettings.UserDisplayName,
                cancellationToken);
            IsExtractingIntents = false;

            // Re-check session state after async extraction so shutdown/soft-pause never leaks workers or cold turns
            if (State != CallSessionState.Active || cancellationToken.IsCancellationRequested)
            {
                return;
            }
            if (PendingAutoEnd is not null)
            {
                await _contextStore.RollbackTranscriptCursor(previousCursor);
                return;
            }

            if (extraction is not null)
            {
                ExtractedIntent[] researchIntents = [.. extraction.Intents.Where(i => i.NeedsResearch)];
                ExtractedIntent[] quickIntents = [.. extraction.Intents.Where(i => !i.NeedsResearch)];
                LastExtractorSummary = $"Tier 0: {extraction.Intents.Count} topics ({extraction.DurationMs}ms)";

                // Fan out all atomic research intents IMMEDIATELY in parallel
                foreach (var intent in researchIntents)
                {
                    DispatchResearchWorker(
                        intent.Query,
                        intent.Reason.Length == 0 ? "Extracted from live speech" : intent.Reason,
                        triggeredByUtteranceAt: newestUtteranceTime);
                }

                // Only pass non-research quick intents to Tier 1 so it won't redundantly re-dispatch research
                quickFocusForTier1 = [.. quickIntents.Select(i => i.Query)];

                // Skip Tier 1 when filler OR when background research alone covers the turn
                if (!extraction.ShouldTriggerCoach && quickIntents.Length == 0)
                {
                    return;
                }
            }
        }

        if (State != CallSessionState.Active || cancellationToken.IsCancellationRequested)
        {
            return;
        }
        if (PendingAutoEnd is not null)
        {
            await _contextStore.RollbackTranscriptCursor(previousCursor);
            return;
        }

        // TIER 1: warm persistent fast coach / answerer
        IsCoachingTurnActive = true;
        var turnStart = DateTimeOffset.UtcNow;
        try
        {
            var singleChannelRoomAudio = await _contextStore.IsSingleChannelMicOnly();
            var activeCardsIndex = await _contextStore.RenderActiveCardsIndex();
            if (State != CallSessionState.Active || cancellationToken.IsCancellationRequested)
            {
                return;
            }
            if (PendingAutoEnd is not null)
            {
                await _contextStore.RollbackTranscriptCursor(previousCursor);
                return;
            }

            string rawText;
            if (_persistentCoachSession is { } persistent && currentSettings.BackendChoice != AgentBackendChoice.CodexOnly)
            {
                var genBefore = persistent.CurrentGeneration();
                var needsFreshFromProcess = persistent.NeedsFreshContext();
                var prepared = await PreparePersistentCoachContextUpdateAsync(needsFreshFromProcess, genBefore, tail);
                var prompt = PromptTemplates.FastCoachDeltaTurnPrompt(
                    newContextUpdates: prepared.NewContextUpdates,
                    newDelta: delta,
                    extractedFocus: quickFocusForTier1,
                    singleChannelRoomAudio: singleChannelRoomAudio,
                    activeCardsIndex: activeCardsIndex);
                rawText = await persistent.SendTurnAsync(prompt, timeoutSeconds: 25, cancellationToken: cancellationToken);
                ForceCoachContextReseed = false;
                var genAfter = persistent.CurrentGeneration();
                _lastCoachProcessGeneration = genAfter;
                // Commit the context delta cursor when this turn delivered context to the active process generation
                if (prepared.NeedsFresh || genAfter == genBefore || genBefore == 0)
                {
                    await _contextStore.CommitPersistentCoachCursor(prepared.CursorSnapshot);
                }
                else
                {
                    await _contextStore.ResetPersistentCoachCursors();
                }
            }
            else
            {
                var digest = await _contextStore.RenderContextDigest(maxRecentLines: 20);
                var prompt = PromptTemplates.FastCoachTurnPrompt(
                    contextDigest: digest,
                    recentTail: tail,
                    newDelta: delta,
                    singleChannelRoomAudio: singleChannelRoomAudio,
                    activeCardsIndex: activeCardsIndex);
                var backend = MakeBackend(AgentRole.FastCoach, currentSettings);
                var request = new AgentRunRequest(
                    role: AgentRole.FastCoach,
                    prompt: prompt,
                    systemPrompt: PromptTemplates.FastCoachSystem(currentSettings),
                    allowTools: false,
                    readOnly: true,
                    allowWebSearch: false,
                    model: ModelForRole(AgentRole.FastCoach, currentSettings),
                    effort: "low",
                    workingDirectory: currentSettings.WorkingDirectory,
                    timeoutSeconds: 25,
                    maxTurns: 1,
                    disableThinking: true,
                    includeMCPServers: false,
                    includeCloudMCPServers: false,
                    includeUserSkills: false);
                rawText = (await backend.RunAsync(request, null, cancellationToken)).Text;
                ForceCoachContextReseed = false;
            }

            if (State != CallSessionState.Active || cancellationToken.IsCancellationRequested)
            {
                return;
            }

            var elapsedMs = ElapsedMilliseconds(turnStart);
            if (PromptTemplates.DecodeJSON<CoachTurnOutput>(rawText) is not { } parsed)
            {
                _log.Warn("coach", $"Failed to decode coach JSON response ({elapsedMs}ms)");
                return;
            }
            _log.Info(
                "coach",
                $"Turn complete in {elapsedMs}ms: should_speak={Flag(parsed.ShouldSpeak)}, research_requests={parsed.ResearchRequests?.Count ?? 0}");
            int? e2eMs = parsed.ShouldSpeak ? ElapsedMilliseconds(newestUtteranceTime) : null;
            _log.RecordMetric(
                "tier1.coach",
                durationMs: elapsedMs,
                utteranceToCardMs: e2eMs,
                fields: new Dictionary<string, string> { ["should_speak"] = Flag(parsed.ShouldSpeak) });

            if (parsed.ShouldSpeak && parsed.Tip is { } payload)
            {
                var resolvedLinks = PromptTemplates.ResolveLinks(payload.Links, payload.Sources);
                var normalizedKey = CallContextStore.NormalizeTopicKey(payload.Title);
                var card = new TipCard(
                    TipKind.FromRawValue(payload.Kind) ?? TipKind.Nudge,
                    payload.Title,
                    payload.Bullets.Take(3).ToArray(),
                    detail: payload.Detail,
                    sources: payload.Sources ?? default,
                    links: resolvedLinks,
                    visual: payload.Visual?.Value,
                    priority: ParsePriority(payload.Priority),
                    topicKey: normalizedKey.Length == 0 ? null : normalizedKey);

                var isNudgeThrottled = false;
                if (card.Kind == TipKind.Nudge
                    && _lastCoachNudgeAt is { } last
                    && (DateTimeOffset.UtcNow - last).TotalSeconds < 45)
                {
                    var remaining = (int)Math.Ceiling(45 - (DateTimeOffset.UtcNow - last).TotalSeconds);
                    _log.Info("coach", $"Throttled rapid coach nudge '{card.Title}' ({remaining}s cooldown remaining)");
                    isNudgeThrottled = true;
                }

                if (!isNudgeThrottled && await _contextStore.ShouldAcceptTip(card))
                {
                    if (card.Kind == TipKind.Nudge)
                    {
                        _lastCoachNudgeAt = DateTimeOffset.UtcNow;
                    }
                    InsertTip(card);
                    await _contextStore.RegisterOrUpdateActiveCard(card);
                    MergeReferencedLinks(resolvedLinks, expectedGeneration);
                    if (e2eMs is { } shown)
                    {
                        _log.Info("e2e", $"Coach card '{card.Title}' shown in {shown}ms from utterance");
                    }
                }
            }

            if (PendingAutoEnd is null && parsed.ResearchRequests is { } requests)
            {
                foreach (var research in requests.Take(2))
                {
                    DispatchResearchWorker(
                        research.Query,
                        research.Reason ?? "Mentioned in conversation",
                        targetCardID: research.TargetCardID,
                        topicKey: research.TopicKey,
                        triggeredByUtteranceAt: newestUtteranceTime);
                }
            }
        }
#pragma warning disable CA1031 // Any turn failure, including AgentBackendError.TurnFailed, rolls back; never card content.
        catch (Exception error) when (error is not OperationCanceledException)
#pragma warning restore CA1031
        {
            // Roll back the transcript cursor on transient error so speech isn't silently lost
            if (State == CallSessionState.Active)
            {
                await _contextStore.RollbackTranscriptCursor(previousCursor);
            }
            _log.Warn("coach", $"Turn error: {error.Message}");
        }
    }

    /// <summary>
    /// Computes whether the persistent fast coach subprocess needs a full context re-seed (including after resume,
    /// where prewarm may already have started the subprocess before turn 1) and prepares the delta context block
    /// plus cursor snapshot.
    /// </summary>
    internal async Task<(bool NeedsFresh, string NewContextUpdates, CallContextStore.PersistentCoachCursorSnapshot CursorSnapshot)> PreparePersistentCoachContextUpdateAsync(
        bool needsFreshFromProcess,
        ulong genBefore,
        IReadOnlyList<TranscriptSegment> tail)
    {
        var forcedReseed = ForceCoachContextReseed;
        var needsFresh = forcedReseed
            || needsFreshFromProcess
            || (genBefore != _lastCoachProcessGeneration && _lastCoachProcessGeneration != 0);
        if (needsFresh)
        {
            // Persistent subprocess is freshly recycled, restarted, or resumed: re-seed full context cleanly
            await _contextStore.ResetPersistentCoachCursors();
            if (_lastCoachProcessGeneration != 0 || forcedReseed)
            {
                _log.Info(
                    "coach",
                    $"Seeding fresh context into persistent coach session (genBefore={genBefore}, forcedReseed={Flag(forcedReseed)})");
            }
        }
        var (newContextUpdates, cursorSnapshot) = await _contextStore.PeekDeltaContextForPersistentCoach();
        if (needsFresh && tail.Count > 0)
        {
            var tailSection = $"## Recent Transcript\n{string.Join("\n", tail.Select(s => s.FormattedLine))}";
            newContextUpdates = newContextUpdates.Length == 0 ? tailSection : $"{newContextUpdates}\n\n{tailSection}";
        }
        return (needsFresh, newContextUpdates, cursorSnapshot);
    }

    // MARK: - Workstream 4: Preemption Strategist

    private void StartPreemptLoop()
    {
        _preemptLoopTask?.Cancel();
        _preemptLoopTask = StartUiTask(async task =>
        {
            // First preemption pass runs quickly at T+20s so anticipated questions appear early
            await Task.Delay(TimeSpan.FromSeconds(20), task.Token);
            while (!task.IsCancelled)
            {
                await RunPreemptorTurnAsync(task.Token);
                var interval = _settingsStore.Settings.PreemptIntervalSeconds;
                await Task.Delay(TimeSpan.FromSeconds(Math.Max(20, interval)), task.Token);
            }
        });
    }

    internal async Task RunPreemptorTurnAsync(CancellationToken cancellationToken = default)
    {
        if (State != CallSessionState.Active || PendingAutoEnd is not null || IsPreempting)
        {
            return;
        }
        var segCount = await _contextStore.SubstantiveSegmentCount();
        if (State != CallSessionState.Active || PendingAutoEnd is not null)
        {
            return;
        }
        var isFirstRunEligible = PreemptedQuestions.Count == 0 && segCount >= 1 && segCount > _lastPreemptorSegmentCount;
        if (!isFirstRunEligible && segCount - _lastPreemptorSegmentCount < 3)
        {
            return;
        }

        IsPreempting = true;
        try
        {
            var previousSegmentCount = _lastPreemptorSegmentCount;
            _lastPreemptorSegmentCount = segCount;

            var currentSettings = _settingsStore.Settings;
            var digest = await _contextStore.RenderPreemptorContextDigest();
            var singleChannelRoomAudio = await _contextStore.IsSingleChannelMicOnly();
            var activeCardsIndex = await _contextStore.RenderActiveCardsIndex();
            var currentDossier = await _contextStore.CurrentDossier();
            if (State != CallSessionState.Active || PendingAutoEnd is not null)
            {
                _lastPreemptorSegmentCount = previousSegmentCount;
                return;
            }
            var backend = MakeBackend(AgentRole.Preemptor, currentSettings);

            var request = new AgentRunRequest(
                role: AgentRole.Preemptor,
                prompt: PromptTemplates.PreemptorPrompt(
                    contextDigest: digest,
                    singleChannelRoomAudio: singleChannelRoomAudio,
                    activeCardsIndex: activeCardsIndex,
                    vocabularyTerms: ActiveVocabulary(currentSettings, currentDossier)),
                systemPrompt: PromptTemplates.PreemptorSystem(currentSettings),
                allowTools: false,
                readOnly: true,
                allowWebSearch: false,
                model: ModelForRole(AgentRole.Preemptor, currentSettings),
                effort: "low",
                workingDirectory: currentSettings.WorkingDirectory,
                timeoutSeconds: 30,
                maxTurns: 1,
                disableThinking: true,
                includeMCPServers: false,
                includeCloudMCPServers: false,
                includeUserSkills: false);

            try
            {
                var response = await backend.RunAsync(request, null, cancellationToken);
                if (State != CallSessionState.Active || cancellationToken.IsCancellationRequested)
                {
                    return;
                }
                if (PromptTemplates.DecodeJSON<PreemptorOutput>(response.Text) is not { } parsed)
                {
                    return;
                }

                PreemptedQuestion[] mapped = [.. parsed.Questions.Select(q =>
                    new PreemptedQuestion(q.Question, q.PreparedAnswer, q.SupportingFacts ?? default))];
                PreemptedQuestion[] answered = [.. PreemptedQuestionFilter.FilterAnswered(mapped).Take(2)];
                if (answered.Length > 0)
                {
                    PreemptedQuestions = answered;
                }

                if (parsed.PrefetchQueries is { Count: > 0 } prefetches)
                {
                    var prefetch = prefetches[0];
                    DispatchResearchWorker(
                        prefetch.Query,
                        $"Pre-fetching for anticipated question: {prefetch.Reason ?? ""}",
                        targetCardID: prefetch.TargetCardID,
                        topicKey: prefetch.TopicKey,
                        fromPreemptor: true);
                }
            }
#pragma warning disable CA1031 // Non-fatal, as upstream.
            catch (Exception error) when (error is not OperationCanceledException)
#pragma warning restore CA1031
            {
                _log.Info("preempt", $"Preemptor turn failed: {error.Message}");
            }
        }
        finally
        {
            IsPreempting = false;
        }
    }

    private EquatableArray<string> ActiveVocabulary(AppSettings settings, CallDossier? dossier) =>
        VocabularyHelper.Normalize(
            [.. settings.MergedVocabularyTerms(dossier), .. _sessionLearnedVocabulary],
            VocabularyHelper.DefaultLimit);

    private static int ElapsedMilliseconds(DateTimeOffset since) => (int)(DateTimeOffset.UtcNow - since).TotalMilliseconds;

    /// <summary>Swift <c>text.prefix(n)</c> for log lines; never splits a surrogate pair.</summary>
    private static string Preview(string text, int length)
    {
        if (text.Length <= length)
        {
            return text;
        }
        return text[..(char.IsHighSurrogate(text[length - 1]) ? length - 1 : length)];
    }
}
