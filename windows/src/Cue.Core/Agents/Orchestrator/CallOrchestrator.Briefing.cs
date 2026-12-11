// Ported from macos/Sources/CueCore/Agents/Orchestrator/CallOrchestrator+Briefing.swift @ upstream 3c93cab
// Workstream 1: pre-call briefing and live vocabulary refresh.
using Cue.Core.Calendar;
using Cue.Core.Models;

namespace Cue.Core.Agents.Orchestrator;

public sealed partial class CallOrchestrator
{
    private void LaunchPreCallBriefing(string appName)
    {
        var currentSettings = _settingsStore.Settings;
        IReadOnlyList<string> initialVocabulary = currentSettings.ParsedVocabularyTerms();
        var expectedGeneration = _sessionGeneration;
        IsBriefingLoading = true;

        BriefingTask = StartUiTask(async task =>
        {
            try
            {
                await RunPreCallBriefingAsync(appName, currentSettings, initialVocabulary, expectedGeneration, task);
            }
            finally
            {
                if (_sessionGeneration == expectedGeneration)
                {
                    IsBriefingLoading = false;
                }
            }
        });
    }

    private async Task RunPreCallBriefingAsync(
        string appName,
        AppSettings currentSettings,
        IReadOnlyList<string> initialVocabulary,
        ulong expectedGeneration,
        UiTask task)
    {
        bool Stale() => _sessionGeneration != expectedGeneration || State != CallSessionState.Active || task.IsCancelled;

        var initialCalendarContext = "";
        var seededVocabulary = VocabularyHelper.Normalize(
            [.. initialVocabulary, .. _sessionLearnedVocabulary],
            VocabularyHelper.DefaultLimit);
        EquatableArray<string> calendarVocabulary = default;
        CalendarMeetingContext? calendarMeeting = null;

        if (currentSettings.UseAppleCalendar)
        {
            CalendarFetchResult result;
            try
            {
                result = await _calendarProvider.FetchCurrentMeetingAsync(DateTimeOffset.UtcNow, task.Token);
            }
#pragma warning disable CA1031 // Windows: a provider failure must not lose the CLI brief (upstream's call cannot throw).
            catch (Exception error) when (error is not OperationCanceledException)
#pragma warning restore CA1031
            {
                _log.Warn("brief", $"Calendar lookup failed: {error.Message}");
                result = new CalendarFetchResult(CalendarAccessStatus.Denied, null, 0);
            }
            if (Stale())
            {
                return;
            }

            calendarMeeting = result.Meeting;
            if (result.Meeting is { } meeting)
            {
                ActiveCalendarMeeting = meeting;
                _callEndMonitor.SetCalendarTiming(CalendarTiming(meeting));
                _log.Info(
                    "brief",
                    $"Calendar matched '{meeting.Title}' ({meeting.ExternalAttendees.Count} external attendees, calendar='{meeting.CalendarName}', candidates={result.CandidateCount})");
                if (SwiftText.TrimWhitespaceAndNewlines(meeting.Title).Length > 0)
                {
                    ActiveCallName = meeting.Title;
                }
                calendarVocabulary = meeting.VocabularyTerms;
                initialCalendarContext = meeting.FormattedPromptBlock();
            }
            else if (result.Status == CalendarAccessStatus.Authorized)
            {
                _log.Info(
                    "brief",
                    $"Calendar authorized but no active/upcoming meeting matched in [-30m, +20m] (candidates={result.CandidateCount}); falling back to CLI brief");
            }
            else
            {
                _log.Info("brief", $"Calendar skipped (status={result.Status.RawValue}); falling back to CLI brief");
            }
        }
        else
        {
            _log.Info("brief", "Calendar disabled in Settings; using CLI brief");
        }

        var memoryDigest = "";
        var matchedEntityCount = 0;
        var memoryVocabulary = _sessionLearnedVocabulary;
        if (currentSettings.MemoryEnabled)
        {
            var store = MakeMemoryStore(currentSettings);
            var hydration = await Task.Run(() => store.HydrateForCallStart(calendarMeeting, appName));
            if (Stale())
            {
                return;
            }

            var existingRenderedMemory = await _contextStore.RenderedMemoryContext();
            if (Stale())
            {
                return;
            }
            if (existingRenderedMemory.Length == 0)
            {
                await _contextStore.SetMemoryContext(
                    hydration.HotMemory,
                    [.. hydration.MatchedEntities.Select(e => (e.Key, e.Content))]);
            }
            else
            {
                foreach (var entity in hydration.MatchedEntities)
                {
                    if (Stale())
                    {
                        return;
                    }
                    await _contextStore.AppendMemoryEntityIfNew(entity.Key, entity.Content);
                }
            }
            if (Stale())
            {
                return;
            }

            memoryVocabulary = VocabularyHelper.Normalize(
                [.. hydration.LearnedVocabulary, .. hydration.MatchedEntities.SelectMany(e => e.VocabularyTerms)],
                VocabularyHelper.DefaultLimit);
            _sessionLearnedVocabulary = memoryVocabulary;
            memoryDigest = hydration.RenderedDigest;
            matchedEntityCount = hydration.MatchedEntities.Count;

            if (hydration.MatchedEntities.Count > 0)
            {
                _log.Info(
                    "memory",
                    $"Hydrated {hydration.MatchedEntities.Count} memory entity file(s) at briefing: {string.Join(", ", hydration.MatchedEntities.Select(e => e.Key))}");
            }
        }

        var mergedSeededVocabulary = VocabularyHelper.Normalize(
            [.. initialVocabulary, .. calendarVocabulary, .. memoryVocabulary],
            VocabularyHelper.DefaultLimit);
        if (calendarVocabulary.Count > 0 || !mergedSeededVocabulary.SequenceEqual(seededVocabulary, StringComparer.Ordinal))
        {
            seededVocabulary = mergedSeededVocabulary;
            await _speechEngine.UpdateVocabularyAsync(seededVocabulary);
            if (Stale())
            {
                return;
            }
        }

        // Windows: skip burning a CLI pre-call brief turn when there is no calendar event,
        // non-generic meeting title, matched memory entities, or opted-in local source to inspect.
        if (_toolAccessProvider is not null
            && calendarMeeting is null
            && matchedEntityCount == 0
            && IsGenericCallName(appName)
            && HasNoLocalToolSources(_toolAccessProvider()))
        {
            _log.Info("brief", "Skipping CLI pre-call brief (no calendar event, meeting title, matched memory entities, or configured local sources)");
            return;
        }

        var backend = MakeBackend(AgentRole.PreCallBrief, currentSettings);
        var request = new AgentRunRequest(
            role: AgentRole.PreCallBrief,
            prompt: PromptTemplates.PreCallBriefPrompt(
                appName: appName,
                initialContext: initialCalendarContext,
                vocabularyTerms: seededVocabulary,
                memoryContext: memoryDigest),
            systemPrompt: PromptTemplates.PreCallBriefSystem(currentSettings),
            allowTools: true,
            readOnly: true,
            allowWebSearch: currentSettings.AllowWebSearch,
            model: ModelForRole(AgentRole.PreCallBrief, currentSettings),
            effort: "low",
            workingDirectory: currentSettings.WorkingDirectory,
            timeoutSeconds: 45,
            maxTurns: 12,
            disableThinking: true,
            includeMCPServers: true,
            includeCloudMCPServers: false,
            includeUserSkills: true);

        try
        {
            var response = await backend.RunAsync(request, null, task.Token);
            if (Stale() || PromptTemplates.DecodeJSON<DossierOutput>(response.Text) is not { } parsed)
            {
                return;
            }

            var resolvedLinks = PromptTemplates.ResolveLinks(parsed.Links, null);
            var built = new CallDossier(
                parsed.MeetingTitle,
                parsed.Attendees ?? default,
                parsed.Summary ?? "",
                parsed.KeyFacts ?? default,
                parsed.OpenCommitments ?? default,
                parsed.LikelyTopics ?? default,
                resolvedLinks);

            // Guard against empty neutral dossiers returned when no calendar event matches
            var isEmptyNeutralDossier =
                string.IsNullOrWhiteSpace(built.MeetingTitle)
                && built.Attendees.All(string.IsNullOrWhiteSpace)
                && built.KeyFacts.All(string.IsNullOrWhiteSpace)
                && string.IsNullOrWhiteSpace(built.Summary);
            if (isEmptyNeutralDossier)
            {
                _log.Info("brief", "Pre-call brief returned empty neutral dossier; skipping HUD card");
                return;
            }

            await _contextStore.SetDossier(built);
            if (Stale())
            {
                return;
            }

            List<string> extraDossierMemoryVocab = [];
            if (currentSettings.MemoryEnabled)
            {
                var dossierQueryText = string.Join(
                    " ",
                    new[] { built.MeetingTitle }
                        .Concat(built.Attendees)
                        .Concat(built.LikelyTopics)
                        .Select(SwiftText.TrimWhitespaceAndNewlines)
                        .Where(s => s.Length > 0));
                if (dossierQueryText.Length > 0)
                {
                    var store = MakeMemoryStore(currentSettings);
                    var loadedKeys = await _contextStore.LoadedMemoryEntityKeys();
                    if (Stale())
                    {
                        return;
                    }
                    var matchedEntities = await Task.Run(() => store.MatchEntitiesInText(dossierQueryText, loadedKeys));
                    if (Stale())
                    {
                        return;
                    }
                    foreach (var entity in matchedEntities)
                    {
                        if (Stale())
                        {
                            return;
                        }
                        await _contextStore.AppendMemoryEntityIfNew(entity.Key, entity.Content);
                        extraDossierMemoryVocab.AddRange(entity.VocabularyTerms);
                    }
                    if (Stale())
                    {
                        return;
                    }
                    if (extraDossierMemoryVocab.Count > 0)
                    {
                        _sessionLearnedVocabulary = VocabularyHelper.Normalize(
                            [.. _sessionLearnedVocabulary, .. extraDossierMemoryVocab],
                            VocabularyHelper.DefaultLimit);
                    }
                }
            }

            var dossierVocabulary = _settingsStore.Settings.MergedVocabularyTerms(built);
            var mergedVocabulary = VocabularyHelper.Normalize(
                [.. dossierVocabulary, .. calendarVocabulary, .. _sessionLearnedVocabulary, .. extraDossierMemoryVocab],
                VocabularyHelper.DefaultLimit);
            await _speechEngine.UpdateVocabularyAsync(mergedVocabulary);
            if (Stale())
            {
                return;
            }

            Dossier = built;
            MergeReferencedLinks(resolvedLinks, expectedGeneration);
            if (built.MeetingTitle.Length > 0)
            {
                ActiveCallName = built.MeetingTitle;
            }
            if (built.Summary.Length > 0 || built.KeyFacts.Count > 0 || parsed.Visual?.Value is not null)
            {
                string[] bullets = [.. new[] { built.Summary }
                    .Concat(built.KeyFacts)
                    .Select(SwiftText.TrimWhitespaceAndNewlines)
                    .Where(s => s.Length > 0)
                    .Take(3)];
                InsertTip(new TipCard(
                    TipKind.Dossier,
                    built.MeetingTitle.Length == 0 ? "Call Brief" : built.MeetingTitle,
                    bullets,
                    detail: built.OpenCommitments.Count == 0
                        ? null
                        : "Open commitments:\n• " + string.Join("\n• ", built.OpenCommitments),
                    sources: new[] { $"Pre-Call Brief ({backend.Name})" },
                    links: resolvedLinks,
                    visual: parsed.Visual?.Value,
                    priority: TipPriority.Medium));
            }
        }
#pragma warning disable CA1031 // Non-fatal if calendar/notes have no match, as upstream.
        catch (Exception error) when (error is not OperationCanceledException)
#pragma warning restore CA1031
        {
            _log.Info("brief", $"Pre-call brief failed: {error.Message}");
        }
    }

    private static bool IsGenericCallName(string? appName)
    {
        var trimmed = SwiftText.TrimWhitespaceAndNewlines(appName ?? "");
        return trimmed.Length == 0 || string.Equals(trimmed, "Live Call", StringComparison.OrdinalIgnoreCase);
    }

    private static bool HasNoLocalToolSources(ToolAccessPolicy? policy)
    {
        var effective = policy ?? ToolAccessPolicy.Locked;
        return !effective.AllowShell
            && WindowsToolPolicy.ValidFolders(effective.Folders).Count == 0
            && WindowsToolPolicy.ValidMcpServers(effective.McpServers).Count == 0;
    }
}
