// Ported from macos/Sources/CueCore/Agents/Orchestrator/CallOrchestrator+Memory.swift @ upstream 3c93cab
// Cross-call Markdown memory hydration, feedback signals, consolidation, and maintenance.
// Windows: MarkdownMemoryStore is synchronous and lock-based, so every call runs on the thread pool; the
// await resumes on the UI context, matching the suspension points of the Swift actor calls.
using Cue.Core.Memory;
using Cue.Core.Models;
using Cue.Core.Platform;

namespace Cue.Core.Agents.Orchestrator;

internal sealed record LastCallMemoryPayload
{
    public required Guid PayloadID { get; init; }

    public required Guid? ReportID { get; init; }

    public required string CallTitle { get; init; }

    public required DateTimeOffset CallDate { get; init; }

    public required string DossierSummary { get; init; }

    public required string CallSummary { get; init; }

    public required IReadOnlyList<string> KeyDecisions { get; init; }

    public required IReadOnlyList<string> ActionItems { get; init; }

    public required IReadOnlyList<string> ResearchFindings { get; init; }

    public required IReadOnlyList<string> ReferencedLinks { get; init; }

    public required IReadOnlyList<TranscriptSegment> Segments { get; init; }

    public required bool SingleChannelRoomAudio { get; init; }

    public required MemoryFeedbackSignals FeedbackSignals { get; init; }

    public required string MarkdownReportFilename { get; init; }

    public required IReadOnlyList<string> LoadedMemoryEntityKeys { get; init; }

    public bool DidApplyFeedback { get; init; }
}

public sealed partial class CallOrchestrator
{
    private UiTask? _memoryConsolidationTask;
    private Guid? _activeMemoryConsolidationToken;

    // MARK: - Public Memory Controls

    /// <summary>Reverts the most recent post-call memory update using the vault's 1-click undo snapshot.</summary>
    public async Task UndoLastMemoryUpdateAsync()
    {
        if (State != CallSessionState.Idle || IsUpdatingMemory)
        {
            return;
        }
        var targetReportID = LastReport?.Id;
        var expectedGeneration = _sessionGeneration;
        var currentSettings = _settingsStore.Settings;
        var store = MakeMemoryStore(currentSettings);
        try
        {
            await Task.Run(() => { store.UndoLastUpdate(); });
            if (_sessionGeneration != expectedGeneration || State != CallSessionState.Idle)
            {
                return;
            }
            if (targetReportID is { } reportID && LastReport is { } report && report.Id == reportID)
            {
                LastReport = report with
                {
                    MemoryUndone = true,
                    CanUndoMemory = false,
                    MemoryUpdated = false,
                    MemoryChanges = default,
                };
            }
            if (targetReportID is { } payloadReportID
                && _lastCallMemoryPayload is { } payload
                && payload.ReportID == payloadReportID)
            {
                _lastCallMemoryPayload = payload with { DidApplyFeedback = false };
            }
            LastMemoryStatusMessage = "Reverted last memory update";
        }
#pragma warning disable CA1031 // Surfaced in the HUD, as upstream.
        catch (Exception error)
#pragma warning restore CA1031
        {
            if (_sessionGeneration == expectedGeneration)
            {
                ErrorMessage = $"Failed to undo memory update: {StorageErrorFormatter.DescribeWriteFailure(currentSettings.MemoryDirectory, error)}";
            }
        }
    }

    /// <summary>
    /// Runs deterministic compaction across the Markdown memory vault. Strictly guarded on idle and not already
    /// updating, so compaction never writes during a live call.
    /// </summary>
    public async Task<MemoryCompactionResult?> CompactMemoryNowAsync()
    {
        if (State != CallSessionState.Idle)
        {
            LastMemoryStatusMessage = "Finish the active call before compacting memory";
            return null;
        }
        if (IsUpdatingMemory || IsCompactingMemory)
        {
            return null;
        }
        IsCompactingMemory = true;
        var expectedGeneration = _sessionGeneration;
        var currentSettings = _settingsStore.Settings;
        try
        {
            var store = MakeMemoryStore(currentSettings);
            var result = await Task.Run(() => store.CompactDeterministic());
            if (_sessionGeneration != expectedGeneration)
            {
                return result;
            }
            if (result.FilesCompacted == 0 && result.StaleCommitmentsPruned == 0 && result.DuplicateFactsRemoved == 0)
            {
                LastMemoryStatusMessage = "Memory vault is already compact";
            }
            else
            {
                List<string> summaryParts = [];
                if (result.FilesCompacted > 0)
                {
                    summaryParts.Add($"{result.FilesCompacted} file{Plural(result.FilesCompacted)}");
                }
                if (result.StaleCommitmentsPruned > 0)
                {
                    summaryParts.Add($"{result.StaleCommitmentsPruned} stale commitment{Plural(result.StaleCommitmentsPruned)} pruned");
                }
                if (result.DuplicateFactsRemoved > 0)
                {
                    summaryParts.Add($"{result.DuplicateFactsRemoved} duplicate{Plural(result.DuplicateFactsRemoved)} removed");
                }
                if (result.BytesSaved > 0)
                {
                    summaryParts.Add($"{result.BytesSaved} B saved");
                }
                LastMemoryStatusMessage = "Compacted memory: " + string.Join(", ", summaryParts);
            }
            return result;
        }
#pragma warning disable CA1031 // Surfaced in the HUD, as upstream.
        catch (Exception error)
#pragma warning restore CA1031
        {
            if (_sessionGeneration == expectedGeneration)
            {
                ErrorMessage = $"Memory compaction failed: {StorageErrorFormatter.DescribeWriteFailure(currentSettings.MemoryDirectory, error)}";
            }
            return null;
        }
        finally
        {
            IsCompactingMemory = false;
        }
    }

    /// <summary>Loads current statistics for the configured Markdown memory vault.</summary>
    public async Task<MemoryVaultStats> LoadMemoryVaultStatsAsync()
    {
        var store = MakeMemoryStore(_settingsStore.Settings);
        return await Task.Run(() => store.VaultStats());
    }

    /// <summary>
    /// Manually runs post-call memory consolidation for the most recently ended call (useful when auto update is
    /// off or a short call skipped auto-consolidation).
    /// </summary>
    public async Task UpdateMemoryNowAsync()
    {
        if (State != CallSessionState.Idle)
        {
            return;
        }
        var currentSettings = _settingsStore.Settings;
        if (!currentSettings.MemoryEnabled)
        {
            LastMemoryStatusMessage = "Memory is disabled in Settings";
            return;
        }
        if (_lastCallMemoryPayload is not { } payload)
        {
            LastMemoryStatusMessage = "No recent call available to update memory";
            return;
        }
        if (StartConsolidationTask(payload, currentSettings) is { } task)
        {
            await task.Completion;
        }
    }

    /// <summary>
    /// Starts automatic post-call consolidation in the background once idle, so back-to-back calls and Clear are
    /// never blocked by the deep-model pass.
    /// </summary>
    private void LaunchAutoMemoryConsolidationIfNeeded()
    {
        if (State != CallSessionState.Idle || IsUpdatingMemory)
        {
            return;
        }
        var currentSettings = _settingsStore.Settings;
        if (!currentSettings.MemoryEnabled || !currentSettings.AutoUpdateMemory)
        {
            return;
        }
        if (_lastCallMemoryPayload is not { } payload || payload.Segments.Count < MinimumSubstantiveSegmentsForAutoMemory)
        {
            return;
        }
        StartConsolidationTask(payload, currentSettings);
    }

    /// <summary>Awaits any running background memory consolidation (primarily for deterministic testing).</summary>
    internal async Task WaitForMemoryConsolidationAsync()
    {
        if (_memoryConsolidationTask is { } task)
        {
            await task.Completion;
        }
    }

    // MARK: - Store Construction & Session Reset

    private static MarkdownMemoryStore MakeMemoryStore(AppSettings settings) =>
        MarkdownMemoryStore.Shared(settings.MemoryDirectory);

    private void CancelActiveMemoryConsolidation()
    {
        _memoryConsolidationTask?.Cancel();
        _memoryConsolidationTask = null;
        _activeMemoryConsolidationToken = null;
        IsUpdatingMemory = false;
    }

    private void ResetSessionMemoryState()
    {
        MidCallMemoryHydrationTask?.Cancel();
        MidCallMemoryHydrationTask = null;
        _sessionLearnedVocabulary = [];
        _scannedMidCallMemoryTexts.Clear();
        _pinnedTipKinds.Clear();
        _pinnedTipTitles.Clear();
        _dismissedTipKinds.Clear();
        _dismissedTipTitles.Clear();
        _manualAskQueries.Clear();
        _recordedPinnedTipIDs.Clear();
        _recordedDismissedTipIDs.Clear();
        _totalTipsShown = 0;
    }

    // MARK: - T=0 & Mid-Call Read-Only Memory Hydration

    /// <summary>
    /// Loads hot memory, learned vocabulary, and any call-label-matched entity files at T=0 before live
    /// audio/briefing begins. Strictly read-only.
    /// </summary>
    private async Task<MemoryHydrationResult> HydrateInitialMemoryOnCallStartAsync(
        string callLabel,
        AppSettings settings,
        ulong expectedGeneration)
    {
        if (!settings.MemoryEnabled || _sessionGeneration != expectedGeneration)
        {
            return MemoryHydrationResult.Empty;
        }

        var store = MakeMemoryStore(settings);
        var hydration = await Task.Run(() => store.HydrateForCallStart(null, callLabel));
        if (_sessionGeneration != expectedGeneration)
        {
            return MemoryHydrationResult.Empty;
        }

        await _contextStore.SetMemoryContext(
            hydration.HotMemory,
            [.. hydration.MatchedEntities.Select(e => (e.Key, e.Content))]);
        if (_sessionGeneration != expectedGeneration)
        {
            return MemoryHydrationResult.Empty;
        }

        var combinedVocabulary = VocabularyHelper.Normalize(
            [.. hydration.LearnedVocabulary, .. hydration.MatchedEntities.SelectMany(e => e.VocabularyTerms)],
            VocabularyHelper.DefaultLimit);
        _sessionLearnedVocabulary = combinedVocabulary;
        return new MemoryHydrationResult(
            hydration.HotMemory,
            hydration.MatchedEntities,
            combinedVocabulary.ToArray(),
            hydration.RenderedDigest);
    }

    /// <summary>
    /// Non-blocking mid-call phonetic lazy entity hydration on accepted final utterances. Never writes to disk and
    /// never blocks speech ingestion or UI rendering.
    /// </summary>
    private void MaybeHydrateMemoryEntitiesMidCall(TranscriptSegment segment)
    {
        if (State != CallSessionState.Active)
        {
            return;
        }
        var currentSettings = _settingsStore.Settings;
        if (!currentSettings.MemoryEnabled)
        {
            return;
        }

        var text = SwiftText.TrimWhitespaceAndNewlines(segment.Text);
        if (text.Length == 0)
        {
            return;
        }

        // Lightweight filter so tiny 1-2 word filler utterances never touch the filesystem
        var entityCandidates = CallContextStore.ExtractEntityKeys(text);
        if (entityCandidates.Count == 0 && SwiftText.CharacterCount(text) < 12)
        {
            return;
        }

        var scanKey = text.ToLowerInvariant();
        if (!_scannedMidCallMemoryTexts.Add(scanKey))
        {
            return;
        }
        if (_scannedMidCallMemoryTexts.Count > 200)
        {
            _scannedMidCallMemoryTexts.Clear();
            _scannedMidCallMemoryTexts.Add(scanKey);
        }

        var expectedGeneration = _sessionGeneration;
        var previousTask = MidCallMemoryHydrationTask;
        var store = MakeMemoryStore(currentSettings);

        MidCallMemoryHydrationTask = StartUiTask(async task =>
        {
            bool Stale() => _sessionGeneration != expectedGeneration || State != CallSessionState.Active || task.IsCancelled;

            if (previousTask is not null)
            {
                await previousTask.Completion;
            }
            if (Stale())
            {
                return;
            }

            var loadedKeys = await _contextStore.LoadedMemoryEntityKeys();
            if (Stale() || loadedKeys.Count >= CallContextStore.MaxMemoryEntityBlocks)
            {
                return;
            }

            var matches = await Task.Run(() => store.MatchEntitiesInText(text, loadedKeys));
            if (Stale() || matches.Count == 0)
            {
                return;
            }

            List<string> addedKeys = [];
            foreach (var entity in matches)
            {
                if (Stale())
                {
                    return;
                }
                if (await _contextStore.AppendMemoryEntityIfNew(entity.Key, entity.Content))
                {
                    addedKeys.Add(entity.Key);
                }
            }
            if (addedKeys.Count > 0)
            {
                _log.Info("memory", $"Mid-call hydrated {addedKeys.Count} memory entity file(s): {string.Join(", ", addedKeys)}");
            }
        });
    }

    // MARK: - Live HUD Behavioral Feedback Signal Tracking

    private void RecordPinnedTip(TipCard tip)
    {
        if (!_recordedPinnedTipIDs.Add(tip.Id))
        {
            return;
        }
        _pinnedTipKinds.Add(tip.Kind.RawValue);
        var title = SwiftText.TrimWhitespaceAndNewlines(tip.Title);
        if (title.Length > 0)
        {
            _pinnedTipTitles.Add(title);
        }
    }

    private void RecordDismissedTip(TipCard tip)
    {
        if (!_recordedDismissedTipIDs.Add(tip.Id))
        {
            return;
        }
        _dismissedTipKinds.Add(tip.Kind.RawValue);
        var title = SwiftText.TrimWhitespaceAndNewlines(tip.Title);
        if (title.Length > 0)
        {
            _dismissedTipTitles.Add(title);
        }
    }

    private void RecordManualAskQuery(string query)
    {
        var trimmed = SwiftText.TrimWhitespaceAndNewlines(query);
        if (trimmed.Length > 0 && _manualAskQueries.Count < 50)
        {
            _manualAskQueries.Add(trimmed);
        }
    }

    /// <summary>Assembles behavioral feedback signals strictly from explicit UI gestures (never spoken transcript).</summary>
    internal MemoryFeedbackSignals CurrentFeedbackSignals() => new(
        pinnedKinds: _pinnedTipKinds.ToArray(),
        dismissedKinds: _dismissedTipKinds.ToArray(),
        pinnedTitles: _pinnedTipTitles.ToArray(),
        dismissedTitles: _dismissedTipTitles.ToArray(),
        manualQuestions: _manualAskQueries.ToArray(),
        totalTipsShown: _totalTipsShown);

    // MARK: - Post-Call Consolidation Payload & Execution

    private static LastCallMemoryPayload MakeLastCallMemoryPayload(
        Guid? reportID,
        string callTitle,
        DateTimeOffset callDate,
        CallDossier? dossier,
        string summary,
        IReadOnlyList<string> decisions,
        IReadOnlyList<string> actionItems,
        IReadOnlyList<ResearchFinding> findings,
        IReadOnlyList<CardLink> links,
        IReadOnlyList<TranscriptSegment> segments,
        bool singleChannelRoomAudio,
        MemoryFeedbackSignals feedbackSignals,
        string? markdownPath,
        IReadOnlyList<string> loadedMemoryEntityKeys)
    {
        List<string> dossierParts = [];
        if (dossier is { } brief)
        {
            var title = SwiftText.TrimWhitespaceAndNewlines(brief.MeetingTitle);
            if (title.Length > 0)
            {
                dossierParts.Add($"Meeting: {title}");
            }
            if (brief.Attendees.Count > 0)
            {
                dossierParts.Add($"Attendees: {string.Join(", ", brief.Attendees)}");
            }
            var summaryText = SwiftText.TrimWhitespaceAndNewlines(brief.Summary);
            if (summaryText.Length > 0)
            {
                dossierParts.Add($"Summary: {summaryText}");
            }
            if (brief.KeyFacts.Count > 0)
            {
                dossierParts.Add($"Key facts: {string.Join(" | ", brief.KeyFacts)}");
            }
            if (brief.OpenCommitments.Count > 0)
            {
                dossierParts.Add($"Open commitments: {string.Join(" | ", brief.OpenCommitments)}");
            }
        }

        return new LastCallMemoryPayload
        {
            PayloadID = Guid.NewGuid(),
            ReportID = reportID,
            CallTitle = callTitle,
            CallDate = callDate,
            DossierSummary = string.Join("\n", dossierParts),
            CallSummary = summary,
            KeyDecisions = decisions,
            ActionItems = actionItems,
            ResearchFindings = [.. findings.Select(f =>
            {
                var sources = f.Sources.Count == 0 ? "" : $" [sources: {string.Join(", ", f.Sources)}]";
                return $"{f.Query}: {f.FactSummary}{sources}";
            })],
            ReferencedLinks = [.. links.Select(l => $"{l.Label}: {l.UrlString}")],
            Segments = segments,
            SingleChannelRoomAudio = singleChannelRoomAudio,
            FeedbackSignals = feedbackSignals,
            MarkdownReportFilename = markdownPath is null ? "" : Path.GetFileName(markdownPath),
            LoadedMemoryEntityKeys = loadedMemoryEntityKeys,
        };
    }

    /// <summary>
    /// Runs pure-reasoning post-call consolidation (no tools, read-only), applies the resulting patch plus UI
    /// feedback atomically to the vault, updates the report (only if its id still matches), and triggers
    /// deterministic compaction when due. Cancelled immediately if a new call starts or the session is cleared.
    /// </summary>
    private UiTask? StartConsolidationTask(LastCallMemoryPayload payload, AppSettings currentSettings)
    {
        if (!currentSettings.MemoryEnabled || State != CallSessionState.Idle || IsUpdatingMemory)
        {
            return null;
        }

        var token = Guid.NewGuid();
        var expectedGeneration = _sessionGeneration;
        _activeMemoryConsolidationToken = token;
        IsUpdatingMemory = true;

        _memoryConsolidationTask = StartUiTask(async task =>
        {
            try
            {
                await RunConsolidationAsync(payload, currentSettings, token, expectedGeneration, task);
            }
            finally
            {
                if (_activeMemoryConsolidationToken == token)
                {
                    _activeMemoryConsolidationToken = null;
                    _memoryConsolidationTask = null;
                    IsUpdatingMemory = false;
                }
            }
        });
        return _memoryConsolidationTask;
    }

    private async Task RunConsolidationAsync(
        LastCallMemoryPayload payload,
        AppSettings currentSettings,
        Guid token,
        ulong expectedGeneration,
        UiTask task)
    {
        bool IsStillAuthorizedToWrite() =>
            !task.IsCancelled
            && State == CallSessionState.Idle
            && _activeMemoryConsolidationToken == token
            && _sessionGeneration == expectedGeneration
            && _lastCallMemoryPayload?.PayloadID == payload.PayloadID
            && _lastCallMemoryPayload?.ReportID == payload.ReportID;

        var store = MakeMemoryStore(currentSettings);
        var existingIndex = await Task.Run(() => store.RenderExistingMemoryIndexForConsolidation(payload.LoadedMemoryEntityKeys));
        if (!IsStillAuthorizedToWrite())
        {
            return;
        }

        var backend = MakeBackend(AgentRole.MemoryConsolidation, currentSettings);
        var request = new AgentRunRequest(
            role: AgentRole.MemoryConsolidation,
            prompt: PromptTemplates.MemoryConsolidationPrompt(
                callTitle: payload.CallTitle,
                existingMemoryDigest: existingIndex,
                dossierSummary: payload.DossierSummary,
                callSummary: payload.CallSummary,
                keyDecisions: payload.KeyDecisions,
                actionItems: payload.ActionItems,
                researchFindings: payload.ResearchFindings,
                referencedLinks: payload.ReferencedLinks,
                fullTranscript: string.Join("\n", payload.Segments.Select(s => s.FormattedLine)),
                singleChannelRoomAudio: payload.SingleChannelRoomAudio),
            systemPrompt: PromptTemplates.MemoryConsolidationSystem(currentSettings),
            allowTools: false,
            readOnly: true,
            allowWebSearch: false,
            model: ModelForRole(AgentRole.MemoryConsolidation, currentSettings),
            effort: "low",
            workingDirectory: currentSettings.WorkingDirectory,
            timeoutSeconds: 90,
            maxTurns: 1,
            disableThinking: true,
            includeMCPServers: false,
            includeCloudMCPServers: false,
            includeUserSkills: false);

        MemoryPatch? decodedPatch = null;
        string? failureMessage = null;
        try
        {
            var response = await backend.RunAsync(request, null, task.Token);
            if (!IsStillAuthorizedToWrite())
            {
                return;
            }
            decodedPatch = PromptTemplates.DecodeJSON<MemoryPatch>(response.Text);
            if (decodedPatch is null)
            {
                _log.Warn("memory", "Memory consolidation returned non-JSON or undecodable output");
                failureMessage = "Memory update failed: could not parse response";
            }
        }
#pragma warning disable CA1031 // Gesture feedback is still applied below, as upstream.
        catch (Exception error)
#pragma warning restore CA1031
        {
            if (!IsStillAuthorizedToWrite())
            {
                return;
            }
            _log.Warn("memory", $"Memory consolidation agent failed: {error.Message}");
            failureMessage = $"Memory update failed: {error.Message}";
        }

        if (!IsStillAuthorizedToWrite())
        {
            return;
        }

        var signals = payload.FeedbackSignals;
        var shouldApplyFeedback = !payload.DidApplyFeedback && signals.HasSignals;
        var hasGestureFeedback = !payload.DidApplyFeedback
            && (signals.PinnedKinds.Count > 0 || signals.DismissedKinds.Count > 0 || signals.ManualQuestions.Count > 0);

        MemoryPatch patchToApply;
        if (decodedPatch is not null)
        {
            patchToApply = decodedPatch;
        }
        else if (hasGestureFeedback)
        {
            patchToApply = new MemoryPatch();
        }
        else
        {
            LastMemoryStatusMessage = failureMessage ?? "Memory update failed";
            return;
        }

        if (patchToApply.IsEmpty && !shouldApplyFeedback)
        {
            LastMemoryStatusMessage = "No new durable memory changes";
            return;
        }

        try
        {
            var result = await Task.Run(() => store.ApplyPatch(
                patchToApply,
                callTitle: payload.CallTitle,
                callDate: payload.CallDate,
                feedback: shouldApplyFeedback ? payload.FeedbackSignals : null,
                userDisplayName: currentSettings.UserDisplayName,
                userContext: currentSettings.UserContext,
                compactionIntervalCalls: currentSettings.MemoryCompactionIntervalCalls));

            if (!IsStillAuthorizedToWrite())
            {
                return;
            }

            if (shouldApplyFeedback
                && _lastCallMemoryPayload is { } currentPayload
                && currentPayload.PayloadID == payload.PayloadID)
            {
                _lastCallMemoryPayload = currentPayload with { DidApplyFeedback = true };
            }

            if (payload.ReportID is { } targetID && LastReport is { } report && report.Id == targetID)
            {
                LastReport = report with
                {
                    MemoryUpdated = result.ChangedFiles.Count > 0 && failureMessage is null,
                    MemoryChanges = result.SummaryItems,
                    CanUndoMemory = result.DidCreateUndoSnapshot,
                    MemoryUndone = false,
                };
            }

            if (failureMessage is not null)
            {
                LastMemoryStatusMessage = failureMessage;
            }
            else if (result.SummaryItems.Count > 0)
            {
                LastMemoryStatusMessage = string.Join(" • ", result.SummaryItems);
            }
            else if (result.ChangedFiles.Count > 0)
            {
                LastMemoryStatusMessage = $"Updated {result.ChangedFiles.Count} memory file{Plural(result.ChangedFiles.Count)}";
            }
            else
            {
                LastMemoryStatusMessage = "No new durable memory changes";
            }

            if (result.ShouldRunCompaction && IsStillAuthorizedToWrite())
            {
                try
                {
                    var compaction = await Task.Run(() => store.CompactDeterministic());
                    if (compaction.FilesCompacted > 0)
                    {
                        _log.Info(
                            "memory",
                            $"Auto-compacted memory vault ({compaction.FilesCompacted} files, {compaction.StaleCommitmentsPruned} stale commitments pruned)");
                    }
                }
#pragma warning disable CA1031 // Swift `try?`.
                catch (Exception error)
#pragma warning restore CA1031
                {
                    _log.Warn("memory", $"Auto-compaction failed: {error.Message}");
                }
            }
        }
#pragma warning disable CA1031 // Surfaced as a status message, as upstream.
        catch (Exception error)
#pragma warning restore CA1031
        {
            if (!IsStillAuthorizedToWrite())
            {
                return;
            }
            _log.Warn("memory", $"Failed to apply memory patch: {error.Message}");
            LastMemoryStatusMessage = $"Memory update failed: {StorageErrorFormatter.DescribeWriteFailure(currentSettings.MemoryDirectory, error)}";
        }
    }

    private static string Plural(int count) => count == 1 ? "" : "s";
}
