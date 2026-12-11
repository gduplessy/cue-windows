// Ported from macos/Sources/CueCore/Agents/Orchestrator/CallOrchestrator+Research.swift @ upstream 3c93cab
// Workstream 3: parallel deep research workers (warm primary plus atomic parallel overflow).
using Cue.Core.Agents.Claude;
using Cue.Core.Models;

namespace Cue.Core.Agents.Orchestrator;

public sealed partial class CallOrchestrator
{
    private const int MaxFailedUnsolicitedQueries = 200;
    private static readonly TimeSpan FailedUnsolicitedQueryCooldown = TimeSpan.FromMinutes(5);

    private sealed record ResearchDispatch(
        Guid WorkerID,
        ulong SessionGeneration,
        string Query,
        string Reason,
        string? TargetCardID,
        string? TopicKey,
        bool BypassDedupe,
        DateTimeOffset TriggeredByUtteranceAt,
        bool FromPreemptor,
        bool IsUserQuestion,
        AppSettings Settings,
        ClaudePersistentSession? WarmSession,
        IAgentBackend Backend);

    /// <summary>State the Swift closure's <c>defer</c> reads.</summary>
    private sealed class ResearchCleanup
    {
        public string? RegisteredTopicKey { get; set; }

        public Guid? UpdatingCardID { get; set; }
    }

    internal void DispatchResearchWorker(
        string query,
        string reason,
        string? targetCardID = null,
        string? topicKey = null,
        bool bypassDedupe = false,
        DateTimeOffset? triggeredByUtteranceAt = null,
        bool fromPreemptor = false,
        bool isUserQuestion = false)
    {
        // Windows: reject empty/whitespace queries so malformed tool calls never burn a worker turn.
        var trimmedQuery = SwiftText.TrimWhitespaceAndNewlines(query);
        if (trimmedQuery.Length == 0)
        {
            return;
        }
        if (State != CallSessionState.Active || PendingAutoEnd is not null)
        {
            return;
        }
        var currentSettings = _settingsStore.Settings;
        if (ActiveResearchTasks.Count >= currentSettings.MaxConcurrentWorkers)
        {
            return;
        }

        // Reserve the concurrency slot SYNCHRONOUSLY before any await to prevent bursts exceeding the cap
        var dispatch = new ResearchDispatch(
            Guid.NewGuid(),
            _sessionGeneration,
            trimmedQuery,
            reason,
            targetCardID,
            topicKey,
            bypassDedupe,
            triggeredByUtteranceAt ?? DateTimeOffset.UtcNow,
            fromPreemptor,
            isUserQuestion,
            currentSettings,
            currentSettings.BackendChoice == AgentBackendChoice.ClaudeOnly ? _warmResearchSession : null,
            MakeBackend(AgentRole.ResearchWorker, currentSettings));

        ActiveResearchTasks[dispatch.WorkerID] = StartUiTask(async task =>
        {
            var cleanup = new ResearchCleanup();
            try
            {
                await RunResearchWorkerAsync(dispatch, task, cleanup);
            }
            finally
            {
                if (cleanup.UpdatingCardID is { } updating)
                {
                    SetCardUpdating(updating, isUpdating: false);
                }
                if (cleanup.RegisteredTopicKey is { } key
                    && _inFlightTopicTasks.TryGetValue(key, out var registered)
                    && ReferenceEquals(registered, task))
                {
                    _inFlightTopicTasks.Remove(key);
                }
                ActiveResearchTasks.Remove(dispatch.WorkerID);
                StartUiTask(_ => _contextStore.MarkQueryFinished(dispatch.WorkerID));
            }
        });
    }

    private async Task RunResearchWorkerAsync(ResearchDispatch d, UiTask task, ResearchCleanup cleanup)
    {
        bool Abandoned() => State != CallSessionState.Active || PendingAutoEnd is not null || task.IsCancelled;

        // Resolve any existing living topic card first so we can serialize updates per topic
        var existingCard = await _contextStore.ActiveCard(d.TargetCardID, d.TopicKey, d.Query);
        if (Abandoned())
        {
            return;
        }

        var serializedTopicKey = CallContextStore.NormalizeTopicKey(d.TopicKey ?? existingCard?.TopicKey ?? "");

        // Per-topic serialization: chain behind any in-flight update for the same topic so updates never overwrite each other
        if (serializedTopicKey.Length > 0)
        {
            while (_inFlightTopicTasks.TryGetValue(serializedTopicKey, out var priorTask) && !ReferenceEquals(priorTask, task))
            {
                await priorTask.Completion;
                if (Abandoned())
                {
                    return;
                }
            }
            _inFlightTopicTasks[serializedTopicKey] = task;
            cleanup.RegisteredTopicKey = serializedTopicKey;
            existingCard = await _contextStore.ActiveCard(d.TargetCardID, d.TopicKey ?? serializedTopicKey, d.Query);
            if (Abandoned())
            {
                return;
            }
        }

        // Preemptor per-card churn guard: prevent repeated anticipatory re-fetches on already-rich cards
        if (d.FromPreemptor && existingCard is { } guarded && IsPreemptorChurn(guarded))
        {
            _log.Info("research", $"Skipped Preemptor churn update on '{guarded.Title}' (rev={guarded.Revision})");
            return;
        }

        // Windows: skip unsolicited queries that already returned found=false (full session for Preemptor, 5-min cooldown otherwise).
        if (!d.BypassDedupe && !d.IsUserQuestion && HasRecentFailedUnsolicitedQuery(d.Query, d.FromPreemptor))
        {
            _log.Info("research", $"Skipped recently-failed unsolicited query: {d.Query}");
            return;
        }

        var isExplicitCardUpdate = existingCard is not null
            && (!string.IsNullOrWhiteSpace(d.TargetCardID) || !string.IsNullOrWhiteSpace(d.TopicKey));

        if (!d.BypassDedupe)
        {
            if (isExplicitCardUpdate)
            {
                // Allow fresh angles targeting an existing card while still deduping identical queries
                var normalizedRaw = SwiftText.TrimWhitespaceAndNewlines(d.Query);
                var candidateTokens = CallContextStore.SemanticTokens(d.Query);
                var priorQueries = await _contextStore.AllTrackedTopicQueries();
                var priorFindingQueries = (await _contextStore.AllFindings()).Select(f => f.Query);
                var isIdenticalQuery = priorQueries.Concat(priorFindingQueries).Any(prior =>
                    string.Equals(SwiftText.TrimWhitespaceAndNewlines(prior), normalizedRaw, StringComparison.OrdinalIgnoreCase)
                    || (candidateTokens.Count > 0 && CallContextStore.SemanticTokens(prior).SetEquals(candidateTokens)));
                if (isIdenticalQuery)
                {
                    _log.Info("research", $"Skipped identical update query for existing card: {d.Query}");
                    return;
                }
                _ = await _contextStore.RegisterResearchQueryIfNew(d.Query);
            }
            else
            {
                // If an overlapping query is still in flight, wait for it to settle before deduping
                // so a failing (found: false) worker never drops a better follow-up query.
                if (await _contextStore.OverlappingInFlightQueryID(d.Query) is { } inFlightID
                    && inFlightID != d.WorkerID
                    && ActiveResearchTasks.TryGetValue(inFlightID, out var inFlightTask)
                    && !ReferenceEquals(inFlightTask, task))
                {
                    _log.Info("research", $"Deferring overlapping query until in-flight worker settles: {d.Query}");
                    await inFlightTask.Completion;
                    if (Abandoned())
                    {
                        return;
                    }
                    existingCard = await _contextStore.ActiveCard(
                        d.TargetCardID,
                        d.TopicKey ?? (serializedTopicKey.Length == 0 ? null : serializedTopicKey),
                        d.Query);
                    if (Abandoned())
                    {
                        return;
                    }
                    if (!d.IsUserQuestion && HasRecentFailedUnsolicitedQuery(d.Query, d.FromPreemptor))
                    {
                        _log.Info("research", $"Skipped recently-failed unsolicited query: {d.Query}");
                        return;
                    }
                }
                if (!await _contextStore.RegisterResearchQueryIfNew(d.Query))
                {
                    _log.Info("research", $"Skipped overlapping research query: {d.Query}");
                    return;
                }
            }
        }

        if (Abandoned())
        {
            await AbandonWorkerAsync(d);
            return;
        }

        if (d.FromPreemptor && existingCard is { } existing)
        {
            if (IsPreemptorChurn(existing))
            {
                if (!d.BypassDedupe)
                {
                    await _contextStore.UnregisterResearchQuery(d.Query);
                }
                _log.Info("research", $"Skipped Preemptor churn update on '{existing.Title}' (rev={existing.Revision})");
                return;
            }
            var priorCount = _preemptorCardUpdateState.TryGetValue(existing.CardID, out var churn) ? churn.UpdateCount : 0;
            _preemptorCardUpdateState[existing.CardID] = (DateTimeOffset.UtcNow, priorCount + 1);
        }

        if (existingCard is { } updatingTarget)
        {
            cleanup.UpdatingCardID = updatingTarget.CardID;
            SetCardUpdating(updatingTarget.CardID, isUpdating: true);
        }

        await _contextStore.MarkQueryInFlight(d.WorkerID, d.Query);
        // Windows: show direct-answer status for manual Ask Cue questions.
        var initialWorkerStatus = existingCard is not null
            ? "Updating topic card…"
            : d.IsUserQuestion
                ? "Answering your question…"
                : "Searching skills & files…";
        AddWorker(new ResearchWorkerStatus(
            d.Query,
            initialWorkerStatus,
            d.Backend.Name,
            id: d.WorkerID));

        var digest = await _contextStore.RenderWorkerContextDigest(d.Query);
        var currentDossier = await _contextStore.CurrentDossier();
        var singleChannelRoomAudio = await _contextStore.IsSingleChannelMicOnly();
        var activeCardsDirectory = existingCard is null ? await _contextStore.RenderCompactCardDirectory() : "";
        if (Abandoned())
        {
            await AbandonWorkerAsync(d);
            return;
        }

        var activeVocabulary = ActiveVocabulary(_settingsStore.Settings, currentDossier);
        var prompt = PromptTemplates.ResearchWorkerPrompt(
            query: d.Query,
            reason: d.Reason,
            contextDigest: digest,
            vocabularyTerms: activeVocabulary,
            singleChannelRoomAudio: singleChannelRoomAudio,
            existingCard: existingCard,
            activeCardsDirectory: activeCardsDirectory,
            isUserQuestion: d.IsUserQuestion);
        var request = new AgentRunRequest(
            role: AgentRole.ResearchWorker,
            prompt: prompt,
            systemPrompt: PromptTemplates.ResearchWorkerSystem(d.Settings, activeVocabulary),
            allowTools: true,
            readOnly: true,
            allowWebSearch: d.Settings.AllowWebSearch,
            model: ModelForRole(AgentRole.ResearchWorker, d.Settings),
            effort: "low",
            workingDirectory: d.Settings.WorkingDirectory,
            timeoutSeconds: 50,
            maxTurns: 10,
            disableThinking: true,
            includeMCPServers: true,
            includeCloudMCPServers: false,
            includeUserSkills: true);

        var started = DateTimeOffset.UtcNow;
        void OnToolStatus(string status) => PostToUi(() => UpdateWorkerSourceHint(d.WorkerID, status));
        try
        {
            string rawResponseText;
            string workerMode;
            // Atomically try the warm persistent research worker; if null (busy/warming), overflow in parallel
            var warmText = d.WarmSession is { } warm
                ? await warm.TrySendTurnIfIdleAsync(prompt, "research.warm", 50, OnToolStatus, task.Token)
                : null;
            if (warmText is not null)
            {
                rawResponseText = warmText;
                workerMode = "tier2.warm";
                _log.Info("research", $"Warm worker completed in {ElapsedMilliseconds(started)}ms: {d.Query}");
            }
            else
            {
                workerMode = "tier2.parallel";
                _log.Info("research", $"Running parallel overflow worker ({d.Backend.Name}): {d.Query}");
                var response = await d.Backend.RunAsync(request, OnToolStatus, task.Token);
                rawResponseText = response.Text;
                _log.Info(
                    "research",
                    $"Parallel worker completed in {response.DurationMs}ms (tools={response.ToolActivity.Count}): {d.Query}");
            }

            var workerWallMs = ElapsedMilliseconds(started);
            if (State != CallSessionState.Active || task.IsCancelled)
            {
                return;
            }

            // Windows: tolerates text after the JSON object (see DecodeResearchReply)
            if (PromptTemplates.DecodeResearchReply(rawResponseText) is not { } parsed)
            {
                var preview = Preview(rawResponseText.Replace('\n', ' '), 180);
                _log.Warn("research", $"Worker JSON decode failed (allowing retry): {d.Query} | preview={preview}");
                await _contextStore.UnregisterResearchQuery(d.Query);
                await _contextStore.MarkQueryFinished(d.WorkerID);
                FinishWorker(d.WorkerID, WorkerState.Failed, "Could not parse research response");
                return;
            }

            if (!parsed.Found)
            {
                // Windows: manual Ask Cue questions never vanish silently if the model still returns found=false.
                if (d.IsUserQuestion)
                {
                    _log.Warn("research", $"Manual question worker returned found=false; surfacing fallback card: {d.Query}");
                    FinishWorker(d.WorkerID, WorkerState.Completed, "No answer found");
                    var fallbackCard = new TipCard(
                        TipKind.Research,
                        "No answer found",
                        [$"Nothing found for \"{Preview(d.Query, 80)}\" in the transcript or available tools."],
                        detail: "Try enabling Web Search or adding folders/MCP servers in Settings if this needs external context.",
                        sources: new[] { d.Backend.Name },
                        priority: TipPriority.High);
                    _ = UpsertTipCard(targetCardID: null, topicKey: null, fallbackCard);
                    await _contextStore.MarkQueryFinished(d.WorkerID);
                    return;
                }

                // Windows: remember failed unsolicited queries so Preemptor/background workers don't loop on found=false.
                if (!d.BypassDedupe)
                {
                    RecordFailedUnsolicitedQuery(d.Query);
                }
                _log.Warn(
                    "research",
                    d.FromPreemptor
                        ? $"Preemptor worker returned found=false (suppressing retries for this session): {d.Query}"
                        : $"Worker returned found=false (cooldown before retry): {d.Query}");
                // Remove the pill silently so a green checkmark only ever represents a card shown on the HUD
                RemoveWorker(d.WorkerID);
                await _contextStore.UnregisterResearchQuery(d.Query);
                await _contextStore.MarkQueryFinished(d.WorkerID);
                return;
            }

            FinishWorker(d.WorkerID, WorkerState.Completed, parsed.Title);
            var resolvedExistingCard = existingCard;
            if (resolvedExistingCard is null
                && parsed.UpdateCardID is { } rawID
                && SwiftText.TrimWhitespaceAndNewlines(rawID) is { Length: > 0 } updateID
                && updateID.ToLowerInvariant() is not ("null" or "none"))
            {
                resolvedExistingCard = await _contextStore.ActiveCard(updateID, null, null);
                if (State != CallSessionState.Active || task.IsCancelled)
                {
                    return;
                }
            }
            var isWorkerRedirectedUpdate = existingCard is null && resolvedExistingCard is not null;

            var resolvedLinks = PromptTemplates.ResolveLinks(parsed.Links, parsed.Sources);
            var e2eMs = ElapsedMilliseconds(d.TriggeredByUtteranceAt);
            _log.Info(
                "e2e",
                $"Research card '{parsed.Title}' shown in {e2eMs}ms from utterance (worker={workerWallMs}ms, mode={workerMode}, links={resolvedLinks.Count}, update={Flag(resolvedExistingCard is not null)})");
            _log.RecordMetric(
                workerMode,
                durationMs: workerWallMs,
                utteranceToCardMs: e2eMs,
                fields: new Dictionary<string, string>
                {
                    ["query"] = d.Query,
                    ["found"] = "true",
                    ["title"] = parsed.Title,
                    ["update"] = Flag(resolvedExistingCard is not null),
                });
            await _contextStore.AddFinding(new ResearchFinding(d.Query, parsed.ContextFact, parsed.Sources ?? default));
            if (State != CallSessionState.Active || task.IsCancelled)
            {
                return;
            }

            var candidateKey = CallContextStore.NormalizeTopicKey(
                parsed.TopicKey ?? d.TopicKey ?? resolvedExistingCard?.TopicKey ?? parsed.Title);
            var resolvedTopicKey = candidateKey.Length == 0 ? null : candidateKey;
            var card = new TipCard(
                TipKind.Research,
                parsed.Title,
                parsed.Bullets.Take(resolvedExistingCard is not null ? 5 : 3).ToArray(),
                detail: parsed.Detail,
                sources: parsed.Sources ?? new[] { d.Backend.Name },
                links: resolvedLinks,
                visual: parsed.Visual?.Value,
                priority: d.BypassDedupe ? TipPriority.High : TipPriority.Medium,
                topicKey: resolvedTopicKey);
            var savedTip = UpsertTipCard(
                resolvedExistingCard?.CardID,
                resolvedTopicKey,
                card,
                preserveExistingContent: isWorkerRedirectedUpdate);
            await _contextStore.RegisterOrUpdateActiveCard(savedTip);
            MergeReferencedLinks(savedTip.Links, d.SessionGeneration);
            await _contextStore.MarkQueryFinished(d.WorkerID);
        }
        catch (OperationCanceledException)
        {
            // Windows (plan 036): cancellation during call stop/teardown must not mark the worker as failed.
            RemoveWorker(d.WorkerID);
            if (!d.BypassDedupe && _sessionGeneration == d.SessionGeneration)
            {
                await _contextStore.UnregisterResearchQuery(d.Query);
            }
        }
#pragma warning disable CA1031 // Any failure, including AgentBackendError.TurnFailed, fails the worker; never card content.
        catch (Exception error)
#pragma warning restore CA1031
        {
            if (task.IsCancelled || _sessionGeneration != d.SessionGeneration)
            {
                RemoveWorker(d.WorkerID);
                return;
            }
            _log.Warn("research", $"Worker failed (allowing retry): {d.Query} | {error.Message}");
            await _contextStore.UnregisterResearchQuery(d.Query);
            await _contextStore.MarkQueryFinished(d.WorkerID);
            FinishWorker(d.WorkerID, WorkerState.Failed, error.Message);
        }
    }

    private bool IsPreemptorChurn(CallContextStore.ActiveCardSummary card)
    {
        var seen = _preemptorCardUpdateState.TryGetValue(card.CardID, out var churn);
        var hitUpdateCap = seen && churn.UpdateCount >= 2;
        var inCooldown = seen && (DateTimeOffset.UtcNow - churn.LastUpdatedAt).TotalSeconds < 120;
        return hitUpdateCap || inCooldown || card.Revision >= 3;
    }

    private bool HasRecentFailedUnsolicitedQuery(string query, bool fromPreemptor)
    {
        var now = _nowProvider();
        lock (_failedUnsolicitedQueries)
        {
            if (_failedUnsolicitedQueries.Count == 0)
            {
                return false;
            }

            var candidateTokens = CallContextStore.SemanticTokens(query);
            var matched = false;
            var exactMatch = false;
            var matchedFailedAt = now;
            foreach (var (failedQuery, failedTokens, failedAt) in _failedUnsolicitedQueries)
            {
                if (!fromPreemptor && (now - failedAt) >= FailedUnsolicitedQueryCooldown)
                {
                    continue;
                }

                if (string.Equals(query, failedQuery, StringComparison.OrdinalIgnoreCase))
                {
                    matched = true;
                    exactMatch = true;
                    break;
                }

                if (!matched && IsFailedQueryOverlap(query, candidateTokens, failedQuery, failedTokens, fromPreemptor))
                {
                    matched = true;
                    matchedFailedAt = failedAt;
                }
            }

            if (matched && !exactMatch)
            {
                AddFailedUnsolicitedQueryLocked(
                    query,
                    new HashSet<string>(candidateTokens, StringComparer.Ordinal),
                    matchedFailedAt);
            }

            return matched;
        }
    }

    private void RecordFailedUnsolicitedQuery(string query)
    {
        var tokens = new HashSet<string>(CallContextStore.SemanticTokens(query), StringComparer.Ordinal);
        var now = _nowProvider();
        lock (_failedUnsolicitedQueries)
        {
            AddFailedUnsolicitedQueryLocked(query, tokens, now);
        }
    }

    private void ClearFailedUnsolicitedQueries()
    {
        lock (_failedUnsolicitedQueries)
        {
            _failedUnsolicitedQueries.Clear();
        }
    }

    private void AddFailedUnsolicitedQueryLocked(string query, HashSet<string> tokens, DateTimeOffset failedAt)
    {
        if (_failedUnsolicitedQueries.Count >= MaxFailedUnsolicitedQueries)
        {
            _failedUnsolicitedQueries.RemoveAt(0);
        }

        _failedUnsolicitedQueries.Add((query, tokens, failedAt));
    }

    private static bool IsFailedQueryOverlap(
        string candidateQuery,
        IReadOnlySet<string> candidateTokens,
        string failedQuery,
        HashSet<string> failedTokens,
        bool fromPreemptor)
    {
        if (string.Equals(candidateQuery, failedQuery, StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        if (candidateTokens.Count == 0 || failedTokens.Count == 0)
        {
            return false;
        }

        var intersection = 0;
        foreach (var token in candidateTokens)
        {
            if (failedTokens.Contains(token))
            {
                intersection++;
            }
        }

        if (intersection == 0)
        {
            return false;
        }

        var minCount = Math.Min(candidateTokens.Count, failedTokens.Count);
        if (minCount >= 2 && intersection == minCount)
        {
            return true;
        }

        var overlapThreshold = fromPreemptor ? 0.6 : 0.65;
        if (intersection >= 3 && (double)intersection / minCount >= overlapThreshold)
        {
            return true;
        }

        var union = candidateTokens.Count + failedTokens.Count - intersection;
        var jaccardThreshold = fromPreemptor ? 0.45 : 0.5;
        return (double)intersection / union >= jaccardThreshold;
    }

    private async Task AbandonWorkerAsync(ResearchDispatch d)
    {
        RemoveWorker(d.WorkerID);
        await _contextStore.MarkQueryFinished(d.WorkerID);
        if (!d.BypassDedupe)
        {
            await _contextStore.UnregisterResearchQuery(d.Query);
        }
    }

    private void RemoveWorker(Guid workerID)
    {
        if (Workers.Any(w => w.Id == workerID))
        {
            Workers = [.. Workers.Where(w => w.Id != workerID)];
        }
    }

    private void UpdateWorkerSourceHint(Guid workerID, string hint) =>
        UpdateWorker(workerID, w => w with { SourceHint = hint });

    private void FinishWorker(Guid workerID, WorkerState state, string summary) =>
        UpdateWorker(workerID, w => w with { State = state, FinishedAt = DateTimeOffset.UtcNow, Summary = summary });

    private void UpdateWorker(Guid workerID, Func<ResearchWorkerStatus, ResearchWorkerStatus> change)
    {
        if (Workers.Any(w => w.Id == workerID))
        {
            Workers = [.. Workers.Select(w => w.Id == workerID ? change(w) : w)];
        }
    }
}
