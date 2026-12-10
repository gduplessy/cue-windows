// Ported from macos/Tests/CueCoreTests/MemoryOrchestratorTests.swift @ upstream 3c93cab
using Cue.Core.Agents;
using Cue.Core.Agents.Orchestrator;
using Cue.Core.Memory;
using Cue.Core.Models;

#pragma warning disable CA1861 // Expected-value arrays read inline, matching the Swift assertions.

namespace Cue.Core.Tests;

public class MemoryOrchestratorTests
{
    // MARK: - Helpers

    private static OrchestratorSandbox MemorySandbox(Action<SandboxSettings>? configure = null)
    {
        var sandbox = new OrchestratorSandbox();
        var options = new SandboxSettings();
        configure?.Invoke(options);
        sandbox.Configure(s =>
        {
            s.BackendChoice = AgentBackendChoice.ClaudeOnly;
            s.UseAppleCalendar = false;
            s.UseOnDeviceExtractor = false;
            s.AllowWebSearch = false;
            s.MemoryEnabled = options.MemoryEnabled;
            s.AutoUpdateMemory = options.AutoUpdateMemory;
            s.CustomVocabulary = options.CustomVocabulary;
            s.MemoryCompactionIntervalCalls = options.CompactionInterval ?? s.MemoryCompactionIntervalCalls;
            s.UserDisplayName = "Alex";
            s.UserContext = "Founder at Northwind Health building B2B clinical analytics.";
            return s;
        });
        return sandbox;
    }

    private sealed class SandboxSettings
    {
        public bool MemoryEnabled { get; set; } = true;

        public bool AutoUpdateMemory { get; set; } = true;

        public string CustomVocabulary { get; set; } = "";

        public int? CompactionInterval { get; set; }
    }

    private static Task StartAsync(CallOrchestrator orchestrator, string label) =>
        orchestrator.StartSessionAsync(label, enableAudioCapture: false);

    private static async Task StartAndBriefAsync(CallOrchestrator orchestrator, string label)
    {
        await StartAsync(orchestrator, label);
        await Completion(orchestrator.BriefingTask);
    }

    private static Task Completion(UiTask? task) => task?.Completion ?? Task.CompletedTask;

    private static async Task WaitForSegmentCount(CallOrchestrator orchestrator, int expected)
    {
        for (var i = 0; i < 100; i++)
        {
            if ((await orchestrator.ContextStore.AllSegments()).Count >= expected)
            {
                return;
            }
            await Task.Delay(5);
        }
    }

    private static async Task SayAsync(CallOrchestrator orchestrator, params (AudioChannel Channel, string Text)[] lines)
    {
        foreach (var (channel, text) in lines)
        {
            orchestrator.InjectSimulatedUtterance(channel, text);
        }
        await WaitForSegmentCount(orchestrator, lines.Length);
    }

    private static (AudioChannel, string) Them(string text) => (AudioChannel.RemoteSystem, text);

    private static (AudioChannel, string) You(string text) => (AudioChannel.LocalMic, text);

    private static string Summary(string title, string summary) =>
        $$"""{"title":"{{title}}","summary":"{{summary}}","key_decisions":[],"action_items":[]}""";

    private static string Lf(string text) => text.Replace("\r\n", "\n", StringComparison.Ordinal);

    // MARK: - Tests

    [Fact(DisplayName = "T=0 startSession hydrates learned vocabulary and hot memory, injects <CUE_MEMORY> into briefing, and matches dossier entities")]
    public Task T0HydrationBriefingAndDossierMatching() => SingleThreadContext.Run(async ui =>
    {
        using var sandbox = MemorySandbox(o => o.CustomVocabulary = "CustomTerm, SOC 2");
        sandbox.WriteVaultFile("MEMORY.md", """
            # Cue Memory — Alex

            ## User & Company Snapshot
            - Northwind Health sells clinical analytics to regional health systems.

            ## Coaching Preferences
            - Keep answers under 2 bullets.

            ## Your Notes
            Private reminder: ask about HIPAA BAA timeline.
            """);
        sandbox.WriteVaultFile("vocabulary.md", """
            # Learned Vocabulary

            - Northwind Health
            - SOC 2
            - Priya Nair
            """);
        sandbox.WriteVaultFile("orgs/acme-corp.md", """
            ---
            name: Acme Corp
            domains:
              - acmecorp.com
            aliases:
              - Acme
            last_call: 2026-04-01
            call_count: 2
            ---

            # Acme Corp

            ## Snapshot
            - Regional hospital operator evaluating enterprise analytics.

            ## Key Facts
            - [2026-04-01] Annual budget cycle closes in June.

            ## Open Commitments
            - [ ] [2026-04-01] Alex: Send enterprise security deck.

            ## Your Notes
            """);

        var speech = new FakeTranscriptionEngine();
        var backend = new RecordingMockBackend(request => request.Role switch
        {
            AgentRole.PreCallBrief => """
                {
                  "meeting_title": "Acme Corp Enterprise Review",
                  "attendees": ["Jordan Lee (VP IT, Acme Corp)"],
                  "summary": "Reviewing enterprise rollout and security milestones.",
                  "key_facts": ["Evaluating Q2 pilot"],
                  "open_commitments": ["Send enterprise security deck"],
                  "likely_topics": ["SOC 2 compliance"],
                  "links": []
                }
                """,
            _ => "{}",
        });
        var orchestrator = sandbox.Make(ui, speech, backend);

        await StartAsync(orchestrator, "General Sync");

        // 1. T=0 vocabulary merges user custom terms first, followed by learned vocabulary without duplicates
        Assert.Equal(["CustomTerm", "SOC 2", "Northwind Health", "Priya Nair"], speech.VocabularyUpdates[0]);

        // 2. T=0 hot memory is already seeded in CallContextStore even before briefing finishes
        var hotDigest = await orchestrator.ContextStore.RenderedMemoryContext();
        Assert.Contains("Northwind Health sells clinical analytics", hotDigest, StringComparison.Ordinal);

        // 3. Await pre-call briefing completion
        await Completion(orchestrator.BriefingTask);

        // Pre-call brief prompt received <CUE_MEMORY>
        var brief = Assert.Single(backend.RequestsFor(AgentRole.PreCallBrief));
        Assert.Contains("<CUE_MEMORY>", brief.Prompt, StringComparison.Ordinal);
        Assert.Contains("Northwind Health sells clinical analytics", brief.Prompt, StringComparison.Ordinal);

        // 4. Dossier entity matching lazily loaded orgs/acme-corp into CallContextStore and updated vocabulary
        Assert.Contains("orgs/acme-corp", await orchestrator.ContextStore.LoadedMemoryEntityKeys());
        var updatedDigest = await orchestrator.ContextStore.RenderedMemoryContext();
        Assert.Contains("Annual budget cycle closes in June", updatedDigest, StringComparison.Ordinal);

        var last = speech.VocabularyUpdates[^1];
        Assert.Contains("Acme Corp", last);
        Assert.Contains("Northwind Health", last);
        Assert.Equal("CustomTerm", last[0]);

        await orchestrator.StopSessionAndExportAsync();
        Assert.Equal(CallSessionState.Idle, orchestrator.State);
    });

    [Fact(DisplayName = "Mid-call phonetic lazy hydration loads misspelled entity Prya -> people/priya-nair without duplicating")]
    public Task MidCallPhoneticLazyHydration() => SingleThreadContext.Run(async ui =>
    {
        using var sandbox = MemorySandbox();
        sandbox.WriteVaultFile("people/priya-nair.md", """
            ---
            name: Priya Nair
            org: Acme Health
            emails:
              - priya@acmehealth.io
            aliases:
              - Priya
            last_call: 2026-04-02
            call_count: 3
            ---

            # Priya Nair

            ## Snapshot
            - VP Product at Acme Health.

            ## Key Facts
            - [2026-04-02] Prefers concise metric tables over prose.

            ## Your Notes
            """);
        var orchestrator = sandbox.Make(ui, backend: new RecordingMockBackend(_ => "{}"));

        await StartAndBriefAsync(orchestrator, "Weekly Check-in");

        // Not matched by generic call label
        Assert.Empty(await orchestrator.ContextStore.LoadedMemoryEntityKeys());

        // Tiny filler utterance is skipped without loading entities
        orchestrator.InjectSimulatedUtterance(AudioChannel.RemoteSystem, "Yeah");
        await Completion(orchestrator.MidCallMemoryHydrationTask);
        Assert.Empty(await orchestrator.ContextStore.LoadedMemoryEntityKeys());

        // Consume initial coach delta cursor (empty memory so far)
        var beforeDelta = await orchestrator.ContextStore.ConsumeDeltaContextForPersistentCoach();
        Assert.DoesNotContain("Priya Nair", beforeDelta, StringComparison.Ordinal);

        // Misspelled proper noun ("Prya") triggers phonetic lazy hydration
        orchestrator.InjectSimulatedUtterance(AudioChannel.RemoteSystem, "Did Prya send the updated SOC 2 packet yesterday?");
        await Completion(orchestrator.MidCallMemoryHydrationTask);

        Assert.Equal(["people/priya-nair"], await orchestrator.ContextStore.LoadedMemoryEntityKeys());

        // Persistent coach delta cursor immediately exposes the newly hydrated entity block
        var deltaAfterMatch = await orchestrator.ContextStore.ConsumeDeltaContextForPersistentCoach();
        Assert.Contains("<CUE_MEMORY>", deltaAfterMatch, StringComparison.Ordinal);
        Assert.Contains("Priya Nair", deltaAfterMatch, StringComparison.Ordinal);
        Assert.Contains("Prefers concise metric tables", deltaAfterMatch, StringComparison.Ordinal);

        // Second mention does NOT duplicate or re-bump revision
        orchestrator.InjectSimulatedUtterance(AudioChannel.LocalMic, "Let me double check what Prya wrote in her email.");
        await Completion(orchestrator.MidCallMemoryHydrationTask);

        Assert.Equal(["people/priya-nair"], await orchestrator.ContextStore.LoadedMemoryEntityKeys());
        Assert.Empty(await orchestrator.ContextStore.ConsumeDeltaContextForPersistentCoach());

        await orchestrator.StopSessionAndExportAsync();
    });

    [Fact(DisplayName = "HUD feedback gestures build accurate MemoryFeedbackSignals and update Coaching Preferences after call")]
    public Task HudFeedbackSignalsUpdateCoachingPreferences() => SingleThreadContext.Run(async ui =>
    {
        using var sandbox = MemorySandbox();
        var backend = new RecordingMockBackend(request => request.Role switch
        {
            AgentRole.PostCallSummary => """
                {
                  "title": "Q2 Pipeline Review",
                  "summary": "Reviewed enterprise deals and renewal timing.",
                  "key_decisions": ["Prioritize Acme renewal"],
                  "action_items": ["Alex: send pricing sheet"]
                }
                """,
            // Empty patch: Coaching Preferences should still update deterministically from HUD gestures.
            AgentRole.MemoryConsolidation => "{}",
            AgentRole.ResearchWorker => """{"found": false}""",
            _ => "{}",
        });
        var orchestrator = sandbox.Make(ui, backend: backend);

        await StartAndBriefAsync(orchestrator, "Q2 Pipeline Review");

        var research1 = new TipCard(TipKind.Research, "Acme ARR Benchmark", ["$180k ACV"]);
        var research2 = new TipCard(TipKind.Research, "SOC 2 Renewal Window", ["Expires Aug 15"]);
        var nudge1 = new TipCard(TipKind.Nudge, "Ask about timeline", ["Confirm Q2 deadline"]);
        var nudge2 = new TipCard(TipKind.Nudge, "Mention case study", ["Reference Mercy Health"]);

        orchestrator.InsertTip(research1);
        orchestrator.InsertTip(research2);
        orchestrator.InsertTip(nudge1);
        orchestrator.InsertTip(nudge2);

        // Pin both research cards (toggle unpin + repin on research1 to verify no double-counting)
        orchestrator.TogglePin(research1.Id);
        orchestrator.TogglePin(research1.Id);
        orchestrator.TogglePin(research1.Id);
        orchestrator.TogglePin(research2.Id);

        // Dismiss both nudges (calling dismiss twice on nudge1 should not double-count)
        orchestrator.DismissTip(nudge1.Id);
        orchestrator.DismissTip(nudge1.Id);
        orchestrator.DismissTip(nudge2.Id);

        // Two manual Ask Cue queries
        orchestrator.AskManualQuestion("What is Acme's current ACV?");
        orchestrator.AskManualQuestion("Check Q2 security audit status");

        var signals = orchestrator.CurrentFeedbackSignals();
        Assert.Equal(["research", "research"], signals.PinnedKinds);
        Assert.Equal(["Acme ARR Benchmark", "SOC 2 Renewal Window"], signals.PinnedTitles);
        Assert.Equal(["nudge", "nudge"], signals.DismissedKinds);
        Assert.Equal(["Ask about timeline", "Mention case study"], signals.DismissedTitles);
        Assert.Equal(["What is Acme's current ACV?", "Check Q2 security audit status"], signals.ManualQuestions);
        Assert.Equal(4, signals.TotalTipsShown);

        // Inject >= 6 substantive segments so auto-memory runs on call end
        await SayAsync(
            orchestrator,
            Them("Can we review the Q2 enterprise pipeline and renewal dates?"),
            You("Yes, Acme Corp is up for renewal in June at 180k ACV."),
            Them("What about the security review and SOC 2 compliance status?"),
            You("Our SOC 2 Type II audit report is ready to share today."),
            Them("Great, please send over the updated pricing sheet after this call."),
            You("Will do, I will send both the pricing sheet and security deck this afternoon."));

        await orchestrator.StopSessionAndExportAsync();
        await orchestrator.WaitForMemoryConsolidationAsync();

        Assert.True(orchestrator.LastReport?.MemoryUpdated);
        Assert.True(orchestrator.LastReport?.CanUndoMemory);

        var memory = sandbox.ReadVaultFile("MEMORY.md") ?? "";
        Assert.Contains("## Coaching Preferences", memory, StringComparison.Ordinal);
        Assert.Contains("Values Research (`research`) cards", memory, StringComparison.Ordinal);
        Assert.Contains("Frequently dismisses Tip (`nudge`) cards", memory, StringComparison.Ordinal);
        Assert.Contains("Frequently triggers manual look-ups", memory, StringComparison.Ordinal);
        // Verify raw tip titles never leak into Coaching Preferences
        Assert.DoesNotContain("Acme ARR Benchmark", memory, StringComparison.Ordinal);
    });

    [Fact(DisplayName = "Post-call auto-memory skips short calls, enforces readOnly/no-tools on substantive calls, preserves Your Notes, and supports 1-click Undo")]
    public Task PostCallAutoMemoryThresholdGuardrailsAndUndo() => SingleThreadContext.Run(async ui =>
    {
        using var sandbox = MemorySandbox();
        var initialMemory = Lf("""
            # Cue Memory — Alex

            ## User & Company Snapshot
            - [2026-03-01] Northwind Health has 12 active enterprise customers.

            ## Your Notes
            DO NOT TOUCH: Keep board memo details confidential until Q3.
            - Custom checklist item [x]
            """);
        sandbox.WriteVaultFile("MEMORY.md", initialMemory);

        var backend = new RecordingMockBackend(request => request.Role switch
        {
            AgentRole.PostCallSummary => """
                {
                  "title": "Elena Vance Series A Chat",
                  "summary": "Discussed Series A traction and enterprise customer growth.",
                  "key_decisions": ["Share Q2 metrics deck by Friday"],
                  "action_items": ["Alex: email metrics deck to Elena Vance"]
                }
                """,
            AgentRole.MemoryConsolidation => """
                {
                  "user_snapshot_updates": [
                    {
                      "fact": "Northwind Health reached 18 active enterprise customers.",
                      "supersedes": "12 active enterprise customers",
                      "source_speaker": "you"
                    },
                    {
                      "fact": "Northwind Health is pivoting to consumer fitness.",
                      "supersedes": null,
                      "source_speaker": "remote"
                    }
                  ],
                  "entities": [
                    {
                      "kind": "person",
                      "name": "Elena Vance",
                      "org": "Vance Capital",
                      "emails": ["elena@vancecap.com"],
                      "aliases": ["Elena"],
                      "call_dynamic": "Collaborative Series A diligence",
                      "snapshot": ["General Partner at Vance Capital"],
                      "facts": [
                        {
                          "fact": "Leads $8M-$15M healthcare SaaS Series A rounds.",
                          "supersedes": null,
                          "source_speaker": "remote"
                        }
                      ],
                      "commitments": [
                        {
                          "owner": "Alex",
                          "text": "Email Q2 metrics deck by Friday",
                          "status": "open"
                        }
                      ]
                    }
                  ],
                  "new_vocabulary": ["Elena Vance", "Vance Capital"]
                }
                """,
            _ => "{}",
        });
        var orchestrator = sandbox.Make(ui, backend: backend);

        // Part A: a short call (< 6 segments) skips automatic memory consolidation
        await StartAndBriefAsync(orchestrator, "Quick Ping");
        await SayAsync(
            orchestrator,
            Them("Hey Alex, quick audio check before our meeting."),
            You("Loud and clear, talk in five minutes."));
        await orchestrator.StopSessionAndExportAsync();

        Assert.Empty(backend.RequestsFor(AgentRole.MemoryConsolidation));
        Assert.False(orchestrator.LastReport?.MemoryUpdated);
        Assert.False(orchestrator.LastReport?.CanUndoMemory);

        // Part B: a substantive call (>= 6 segments) runs read-only pure-reasoning consolidation
        await StartAndBriefAsync(orchestrator, "Elena Vance Chat");
        await SayAsync(
            orchestrator,
            Them("Thanks for taking the time Alex, I am Elena Vance from Vance Capital."),
            You("Great to meet you Elena. We now have 18 active enterprise customers at Northwind Health."),
            Them("We typically lead 8 to 15 million dollar Series A rounds in healthcare SaaS."),
            You("That aligns well with our Q3 fundraising timeline and current expansion."),
            Them("Could you send over your Q2 metrics deck before Friday?"),
            You("Absolutely, I will email the Q2 metrics deck to elena@vancecap.com tomorrow."));

        // Live read-only safety: no entity files created while call is active
        Assert.Null(sandbox.ReadVaultFile("people/elena-vance.md"));

        await orchestrator.StopSessionAndExportAsync();
        Assert.Equal(CallSessionState.Idle, orchestrator.State);
        await orchestrator.WaitForMemoryConsolidationAsync();

        // Verify strict pure-reasoning guardrails on the consolidation request
        var request = Assert.Single(backend.RequestsFor(AgentRole.MemoryConsolidation));
        Assert.True(request.ReadOnly);
        Assert.False(request.AllowTools);
        Assert.False(request.AllowWebSearch);
        Assert.Equal(1, request.MaxTurns);
        Assert.True(request.DisableThinking);
        Assert.False(request.IncludeMCPServers);
        Assert.False(request.IncludeCloudMCPServers);
        Assert.False(request.IncludeUserSkills);

        // Verify PostCallReport metadata
        Assert.False(orchestrator.IsUpdatingMemory);
        Assert.True(orchestrator.LastReport?.MemoryUpdated);
        Assert.True(orchestrator.LastReport?.CanUndoMemory);
        Assert.False(orchestrator.LastReport?.MemoryUndone);
        Assert.NotEmpty(orchestrator.LastReport!.Value.MemoryChanges);

        // Trusted fact applied, remote snapshot claim blocked, Your Notes preserved verbatim
        var updatedMemory = sandbox.ReadVaultFile("MEMORY.md") ?? "";
        Assert.Contains("18 active enterprise customers", updatedMemory, StringComparison.Ordinal);
        Assert.DoesNotContain("12 active enterprise customers", updatedMemory, StringComparison.Ordinal);
        Assert.DoesNotContain("pivoting to consumer fitness", updatedMemory, StringComparison.Ordinal);
        Assert.Contains("DO NOT TOUCH: Keep board memo details confidential until Q3.", updatedMemory, StringComparison.Ordinal);
        Assert.Contains("- Custom checklist item [x]", updatedMemory, StringComparison.Ordinal);

        var elena = sandbox.ReadVaultFile("people/elena-vance.md") ?? "";
        Assert.Contains("Elena Vance", elena, StringComparison.Ordinal);
        Assert.Contains("Vance Capital", elena, StringComparison.Ordinal);
        Assert.Contains("Email Q2 metrics deck by Friday", elena, StringComparison.Ordinal);

        Assert.Contains("Vance Capital", sandbox.ReadVaultFile("vocabulary.md") ?? "", StringComparison.Ordinal);

        var statsBeforeUndo = await orchestrator.LoadMemoryVaultStatsAsync();
        Assert.Equal(1, statsBeforeUndo.PeopleCount);
        Assert.Equal(1, statsBeforeUndo.TotalCallsRecorded);
        Assert.True(statsBeforeUndo.CanUndoLastUpdate);

        // Part C: 1-click Undo restores the exact prior state and updates PostCallReport
        await orchestrator.UndoLastMemoryUpdateAsync();

        Assert.True(orchestrator.LastReport?.MemoryUndone);
        Assert.False(orchestrator.LastReport?.CanUndoMemory);
        Assert.False(orchestrator.LastReport?.MemoryUpdated);
        Assert.Empty(orchestrator.LastReport!.Value.MemoryChanges);
        Assert.Equal("Reverted last memory update", orchestrator.LastMemoryStatusMessage);
        Assert.Null(orchestrator.ErrorMessage);

        // Newly created entity file deleted and MEMORY.md restored verbatim
        Assert.Null(sandbox.ReadVaultFile("people/elena-vance.md"));
        Assert.Equal(initialMemory, sandbox.ReadVaultFile("MEMORY.md"));

        var statsAfterUndo = await orchestrator.LoadMemoryVaultStatsAsync();
        Assert.Equal(0, statsAfterUndo.PeopleCount);
        Assert.False(statsAfterUndo.CanUndoLastUpdate);
    });

    [Fact(DisplayName = "Manual updateMemoryNow works when autoUpdateMemory is false, and compactMemoryNow prunes stale commitments")]
    public Task ManualUpdateMemoryAndCompactNow() => SingleThreadContext.Run(async ui =>
    {
        using var sandbox = MemorySandbox(o => o.AutoUpdateMemory = false);
        var backend = new RecordingMockBackend(request => request.Role switch
        {
            AgentRole.PostCallSummary => """
                {
                  "title": "Partner Kickoff",
                  "summary": "Aligned on pilot launch with Harbor Labs.",
                  "key_decisions": ["Launch pilot May 1"],
                  "action_items": ["Alex: share API keys doc"]
                }
                """,
            AgentRole.MemoryConsolidation => """
                {
                  "entities": [
                    {
                      "kind": "org",
                      "name": "Harbor Labs",
                      "domains": ["harborlabs.io"],
                      "snapshot": ["Diagnostic lab partner for May pilot"],
                      "facts": [
                        {"fact": "Pilot starts May 1 across 3 clinics.", "supersedes": null, "source_speaker": "you"}
                      ]
                    }
                  ],
                  "new_vocabulary": ["Harbor Labs"]
                }
                """,
            _ => "{}",
        });
        var orchestrator = sandbox.Make(ui, backend: backend);

        await StartAndBriefAsync(orchestrator, "Partner Kickoff");

        // Even a short 2-segment call can be manually consolidated via updateMemoryNow()
        await SayAsync(
            orchestrator,
            Them("We are ready to launch the Harbor Labs pilot on May 1 across three clinics."),
            You("Great, I will share our integration onboarding doc today."));

        await orchestrator.StopSessionAndExportAsync();

        // autoUpdateMemory == false: consolidation did not run automatically
        Assert.Empty(backend.RequestsFor(AgentRole.MemoryConsolidation));
        Assert.False(orchestrator.LastReport?.MemoryUpdated);

        // Manual consolidation succeeds from the captured LastCallMemoryPayload
        await orchestrator.UpdateMemoryNowAsync();
        Assert.Single(backend.RequestsFor(AgentRole.MemoryConsolidation));
        Assert.True(orchestrator.LastReport?.MemoryUpdated);
        Assert.True(orchestrator.LastReport?.CanUndoMemory);
        Assert.Contains("Pilot starts May 1", sandbox.ReadVaultFile("orgs/harbor-labs.md") ?? "", StringComparison.Ordinal);

        // Seed stale and resolved commitments plus duplicate facts, then compact
        var oldDate = MarkdownMemoryStore.FormatISODate(DateTimeOffset.UtcNow.AddDays(-70));
        var freshDate = MarkdownMemoryStore.FormatISODate(DateTimeOffset.UtcNow.AddDays(-3));
        sandbox.WriteVaultFile("orgs/harbor-labs.md", $"""
            ---
            name: Harbor Labs
            domains:
              - harborlabs.io
            last_call: {freshDate}
            call_count: 4
            ---

            # Harbor Labs

            ## Key Facts
            - [{oldDate}] Pilot starts May 1 across 3 clinics.
            - [{freshDate}] Pilot starts May 1 across 3 clinics.

            ## Open Commitments
            - [x] [{freshDate}] Alex: Send NDA
            - [ ] [{oldDate}] Alex: Very stale commitment from 70 days ago
            - [ ] [{freshDate}] Alex: Active fresh commitment

            ## Your Notes
            Keep Harbor Labs notes intact during compaction.
            """);

        var compaction = await orchestrator.CompactMemoryNowAsync();
        Assert.False(orchestrator.IsCompactingMemory);
        Assert.NotNull(compaction);
        Assert.True(compaction.StaleCommitmentsPruned >= 2);
        Assert.True(compaction.DuplicateFactsRemoved >= 1);
        Assert.Contains("Compacted memory:", orchestrator.LastMemoryStatusMessage, StringComparison.Ordinal);

        var compacted = sandbox.ReadVaultFile("orgs/harbor-labs.md") ?? "";
        Assert.DoesNotContain("Send NDA", compacted, StringComparison.Ordinal);
        Assert.DoesNotContain("Very stale commitment from 70 days ago", compacted, StringComparison.Ordinal);
        Assert.Contains("Active fresh commitment", compacted, StringComparison.Ordinal);
        Assert.Contains("Keep Harbor Labs notes intact during compaction.", compacted, StringComparison.Ordinal);

        // clearSession clears lastMemoryStatusMessage and lastCallMemoryPayload
        orchestrator.ClearSession();
        Assert.Null(orchestrator.LastMemoryStatusMessage);
        await orchestrator.UpdateMemoryNowAsync();
        Assert.Single(backend.RequestsFor(AgentRole.MemoryConsolidation));
    });

    [Fact(DisplayName = "memoryEnabled == false completely disables T=0 reads, mid-call hydration, and post-call writes")]
    public Task MemoryDisabledCompletelyTurnsOffAllMemoryIO() => SingleThreadContext.Run(async ui =>
    {
        using var sandbox = MemorySandbox(o =>
        {
            o.MemoryEnabled = false;
            o.CustomVocabulary = "OnlyCustom";
        });
        var existingHot = Lf("""
            # Cue Memory — Alex

            ## User & Company Snapshot
            - Secret context that must not be read when disabled.

            ## Your Notes
            """);
        sandbox.WriteVaultFile("MEMORY.md", existingHot);
        sandbox.WriteVaultFile("vocabulary.md", "# Learned Vocabulary\n\n- LearnedShouldNotLoad\n");
        sandbox.WriteVaultFile("people/priya-nair.md", """
            ---
            name: Priya Nair
            aliases:
              - Priya
            ---

            # Priya Nair

            ## Snapshot
            - VP Product at Acme Health.

            ## Your Notes
            """);

        var speech = new FakeTranscriptionEngine();
        var backend = new RecordingMockBackend(request => request.Role switch
        {
            AgentRole.PreCallBrief => """
                {
                  "meeting_title": "Priya Nair Catchup",
                  "attendees": ["Priya Nair"],
                  "summary": "Catchup call",
                  "key_facts": [],
                  "open_commitments": [],
                  "likely_topics": []
                }
                """,
            AgentRole.PostCallSummary => Summary("Priya Nair Catchup", "Quick catchup."),
            AgentRole.MemoryConsolidation => """{"new_vocabulary": ["ShouldNeverBeWritten"]}""",
            _ => "{}",
        });
        var orchestrator = sandbox.Make(ui, speech, backend);

        await StartAsync(orchestrator, "Priya Nair Catchup");

        // 1. T=0 vocabulary omits learned terms and the context store has no hot memory
        Assert.Equal(["OnlyCustom"], speech.VocabularyUpdates[0]);
        Assert.Empty(await orchestrator.ContextStore.RenderedMemoryContext());

        // 2. Pre-call briefing omits <CUE_MEMORY> and skips dossier entity hydration
        await Completion(orchestrator.BriefingTask);
        var brief = Assert.Single(backend.RequestsFor(AgentRole.PreCallBrief));
        Assert.DoesNotContain("<CUE_MEMORY>", brief.Prompt, StringComparison.Ordinal);
        Assert.Empty(await orchestrator.ContextStore.LoadedMemoryEntityKeys());

        // 3. Mid-call utterances never hydrate memory entities
        string[] lines =
        [
            "Did Prya send the updated security packet yesterday?",
            "Yes, let's check Priya Nair's email thread.",
            "Can we confirm the Q2 enterprise pricing tier?",
            "Our enterprise plan starts at 150k per year.",
            "Let's follow up on Thursday with the full team.",
            "Sounds good, I will send calendar invites today.",
        ];
        for (var index = 0; index < lines.Length; index++)
        {
            orchestrator.InjectSimulatedUtterance(
                index % 2 == 0 ? AudioChannel.RemoteSystem : AudioChannel.LocalMic,
                lines[index]);
        }
        await Completion(orchestrator.MidCallMemoryHydrationTask);
        await WaitForSegmentCount(orchestrator, 6);
        Assert.Empty(await orchestrator.ContextStore.LoadedMemoryEntityKeys());
        Assert.Empty(await orchestrator.ContextStore.RenderedMemoryContext());

        // 4. Post-call auto-memory and manual updateMemoryNow never run or mutate the vault
        await orchestrator.StopSessionAndExportAsync();
        Assert.Empty(backend.RequestsFor(AgentRole.MemoryConsolidation));
        Assert.False(orchestrator.LastReport?.MemoryUpdated);
        Assert.Equal(existingHot, sandbox.ReadVaultFile("MEMORY.md"));
        Assert.Null(sandbox.ReadVaultFile(".cue-last-undo.json"));
        Assert.Null(sandbox.ReadVaultFile(".cue-memory-meta.json"));

        await orchestrator.UpdateMemoryNowAsync();
        Assert.Empty(backend.RequestsFor(AgentRole.MemoryConsolidation));
        Assert.Equal("Memory is disabled in Settings", orchestrator.LastMemoryStatusMessage);
    });

    [Fact(DisplayName = "Memory consolidation failure never breaks post-call export, and auto-compaction triggers at compaction interval")]
    public Task ConsolidationResilienceAndAutoCompaction() => SingleThreadContext.Run(async ui =>
    {
        using var sandbox = MemorySandbox(o => o.CompactionInterval = 3);

        // 1. Consolidation failure leaves lastReport intact and errorMessage null
        var failingBackend = new RecordingMockBackend(request => request.Role switch
        {
            AgentRole.PostCallSummary => Summary("Resilience Check", "Verified export survives memory backend failure."),
            AgentRole.MemoryConsolidation => throw new AgentBackendError.TimedOut(45),
            _ => "{}",
        });
        var orchestrator = sandbox.Make(ui, backend: failingBackend);

        await StartAndBriefAsync(orchestrator, "Resilience Check");
        await SayAsync(
            orchestrator,
            Them("Can we review the Q3 hospital onboarding roadmap today?"),
            You("Yes, our implementation engineers are ready for the first two sites."),
            Them("How long does the EHR integration typically take from kickoff?"),
            You("Usually about four weeks once IT approves the sandbox credentials."),
            Them("Let's confirm the security questionnaire before next Tuesday."),
            You("I will send the signed questionnaire and architecture diagram tonight."));
        await orchestrator.StopSessionAndExportAsync();
        await orchestrator.WaitForMemoryConsolidationAsync();

        Assert.Single(failingBackend.RequestsFor(AgentRole.MemoryConsolidation));
        Assert.Equal("Resilience Check", orchestrator.LastReport?.Title);
        Assert.Null(orchestrator.ErrorMessage);
        Assert.False(orchestrator.LastReport?.MemoryUpdated);
        // A failed consolidation must report a failure rather than "No new durable memory changes"
        Assert.Contains("Memory update failed", orchestrator.LastMemoryStatusMessage, StringComparison.Ordinal);

        // 2. Seed the vault with 2 prior calls and a stale commitment so the 3rd call triggers auto-compaction
        var store = new MarkdownMemoryStore(sandbox.MemoryDirectory);
        store.ApplyPatch(
            new MemoryPatch(entities: new[]
            {
                new MemoryEntityUpdate(
                    MemoryEntityKind.Topic,
                    "SOC 2 Audit",
                    commitments: new[] { new MemoryCommitmentUpdate("Alex", "Old stale task", "open") }),
            }),
            callTitle: "Prior Call 1",
            callDate: DateTimeOffset.UtcNow.AddDays(-60),
            compactionIntervalCalls: 3);
        store.ApplyPatch(
            new MemoryPatch(newVocabulary: new[] { "SOC 2" }),
            callTitle: "Prior Call 2",
            callDate: DateTimeOffset.UtcNow,
            compactionIntervalCalls: 3);
        var statsBefore = await orchestrator.LoadMemoryVaultStatsAsync();
        Assert.Equal(2, statsBefore.CallsSinceCompaction);

        var compactingBackend = new RecordingMockBackend(request => request.Role switch
        {
            AgentRole.PostCallSummary => Summary("Third Call", "Triggered compaction."),
            AgentRole.MemoryConsolidation => """{"new_vocabulary":["AutoCompactedTerm"]}""",
            _ => "{}",
        });
        var second = sandbox.Make(ui, backend: compactingBackend);
        await StartAndBriefAsync(second, "Third Call");
        await SayAsync(
            second,
            Them("Walk me through the auditor timeline for our Type II certification."),
            You("The observation window closes on May 15 with zero open exceptions."),
            Them("Do we need any additional penetration test evidence before sign-off?"),
            You("No, the annual pen test report was already accepted last Thursday."),
            Them("Awesome, then we can publish the updated trust portal right away."),
            You("Agreed, I will notify legal and enterprise sales once the PDF lands."));
        await second.StopSessionAndExportAsync();
        await second.WaitForMemoryConsolidationAsync();

        Assert.Single(compactingBackend.RequestsFor(AgentRole.MemoryConsolidation));
        var statsAfter = await second.LoadMemoryVaultStatsAsync();
        Assert.Equal(0, statsAfter.CallsSinceCompaction);
        Assert.DoesNotContain("Old stale task", sandbox.ReadVaultFile("topics/soc-2-audit.md") ?? "", StringComparison.Ordinal);
    });

    [Fact(DisplayName = "startSession and clearSession abort stale in-flight updateMemoryNow, guard undo, and avoid double-counting feedback")]
    public Task StaleConsolidationAbortUndoGuardAndFeedbackDedup() => SingleThreadContext.Run(async ui =>
    {
        using var sandbox = MemorySandbox(o => o.AutoUpdateMemory = false);

        // Part A: startSession cancels an in-flight updateMemoryNow so nothing is written during Call 2
        var call1Gate = new AsyncGate();
        var backendA = new RecordingMockBackend(async request =>
        {
            switch (request.Role)
            {
                case AgentRole.PostCallSummary:
                    return Summary("Call 1", "First call.");
                case AgentRole.MemoryConsolidation:
                    await call1Gate.EnterAndWait();
                    return """{"entities": [{"kind": "person", "name": "Stale Ghost", "snapshot": ["Should never be written during Call 2"]}]}""";
                default:
                    return "{}";
            }
        });
        var orchestrator = sandbox.Make(ui, backend: backendA);

        await StartAndBriefAsync(orchestrator, "Call 1");
        await SayAsync(orchestrator, Them("Let's wrap up Call 1 with a quick summary."));
        await orchestrator.StopSessionAndExportAsync();

        // Launch manual consolidation for Call 1 and wait until it is blocked in the backend
        var staleUpdate = orchestrator.UpdateMemoryNowAsync();
        await call1Gate.WaitUntilEntered();
        Assert.True(orchestrator.IsUpdatingMemory);

        // Undo is blocked while consolidation is in flight
        await orchestrator.UndoLastMemoryUpdateAsync();
        Assert.Null(orchestrator.LastMemoryStatusMessage);

        // Start Call 2 while Call 1 consolidation is still suspended
        await StartAsync(orchestrator, "Call 2");
        Assert.Equal(CallSessionState.Active, orchestrator.State);
        Assert.False(orchestrator.IsUpdatingMemory);

        call1Gate.Release();
        await staleUpdate;

        // Zero vault writes during Call 2, and Call 2 state untouched
        Assert.Null(sandbox.ReadVaultFile("people/stale-ghost.md"));
        Assert.Null(orchestrator.LastMemoryStatusMessage);
        Assert.Null(orchestrator.LastReport);

        // Undo is also a no-op while Call 2 is active
        await orchestrator.UndoLastMemoryUpdateAsync();
        Assert.Null(orchestrator.LastMemoryStatusMessage);

        await orchestrator.StopSessionAndExportAsync();

        // Part B: clearSession aborts an in-flight updateMemoryNow without repopulating status
        var clearGate = new AsyncGate();
        var backendB = new RecordingMockBackend(async request =>
        {
            switch (request.Role)
            {
                case AgentRole.PostCallSummary:
                    return Summary("Call Clear", "Cleared mid-update.");
                case AgentRole.MemoryConsolidation:
                    await clearGate.EnterAndWait();
                    return """{"new_vocabulary":["NeverPersistedAfterClear"]}""";
                default:
                    return "{}";
            }
        });
        var clearing = sandbox.Make(ui, backend: backendB);
        await StartAndBriefAsync(clearing, "Call Clear");
        await SayAsync(clearing, Them("Discussing a call that will be cleared."));
        await clearing.StopSessionAndExportAsync();

        var clearUpdate = clearing.UpdateMemoryNowAsync();
        await clearGate.WaitUntilEntered();
        clearing.ClearSession();
        clearGate.Release();
        await clearUpdate;

        Assert.Null(clearing.LastReport);
        Assert.Null(clearing.LastMemoryStatusMessage);
        Assert.DoesNotContain("NeverPersistedAfterClear", sandbox.ReadVaultFile("vocabulary.md") ?? "", StringComparison.Ordinal);

        // Part C: re-running updateMemoryNow without Undo does not double-count feedback
        var backendC = new RecordingMockBackend(request => request.Role switch
        {
            AgentRole.PostCallSummary => Summary("Feedback Dedup", "One pin only."),
            AgentRole.MemoryConsolidation => """{"new_vocabulary":["DedupCheck"]}""",
            _ => "{}",
        });
        var feedback = sandbox.Make(ui, backend: backendC);
        await StartAndBriefAsync(feedback, "Feedback Dedup");
        // Pin only 1 research card (the threshold for Coaching Preferences is >= 2 pins)
        var singleCard = new TipCard(TipKind.Research, "Single Pinned Card", ["One pin"]);
        feedback.InsertTip(singleCard);
        feedback.TogglePin(singleCard.Id);
        await SayAsync(feedback, Them("Quick call with a single pinned card."));
        await feedback.StopSessionAndExportAsync();

        await feedback.UpdateMemoryNowAsync();
        await feedback.UpdateMemoryNowAsync();

        // Double-counting (1 + 1 = 2 pins) would have written Coaching Preferences
        Assert.DoesNotContain("Values Research (`research`) cards", sandbox.ReadVaultFile("MEMORY.md") ?? "", StringComparison.Ordinal);
    });

    [Fact(DisplayName = "sessionGeneration prevents Session 1 briefing hydration from leaking into Session 2 CallContextStore")]
    public Task SessionGenerationPreventsCrossSessionHydrationLeak() => SingleThreadContext.Run(async ui =>
    {
        using var sandbox = MemorySandbox(o => o.AutoUpdateMemory = false);
        sandbox.WriteVaultFile("orgs/acme-corp.md", """
            ---
            name: Acme Corp
            aliases:
              - Acme
            ---

            # Acme Corp

            ## Snapshot
            - Enterprise healthcare prospect.

            ## Your Notes
            """);

        var briefGate = new AsyncGate();
        var backend = new RecordingMockBackend(async request =>
        {
            if (request.Role != AgentRole.PreCallBrief)
            {
                return "{}";
            }
            if (!request.Prompt.Contains("Session One", StringComparison.Ordinal))
            {
                return """{"meeting_title":"","attendees":[],"summary":"","key_facts":[],"open_commitments":[],"likely_topics":[]}""";
            }
            await briefGate.EnterAndWait();
            return """
                {
                  "meeting_title": "Acme Corp Deep Dive",
                  "attendees": ["Jordan (Acme Corp)"],
                  "summary": "Session 1 dossier that must not leak into Session 2",
                  "key_facts": ["Acme fact from session 1"],
                  "open_commitments": [],
                  "likely_topics": ["Acme Corp"]
                }
                """;
        });
        var orchestrator = sandbox.Make(ui, backend: backend);

        // Start Session 1 and wait until its pre-call brief is mid-flight
        await StartAsync(orchestrator, "Session One");
        var session1Brief = orchestrator.BriefingTask;
        await briefGate.WaitUntilEntered();

        // Stop Session 1 and start Session 2 before Session 1's brief completes
        await orchestrator.StopSessionAndExportAsync();
        await StartAndBriefAsync(orchestrator, "Session Two");

        briefGate.Release();
        await Completion(session1Brief);

        // Session 2 must not contain Session 1's entity or dossier
        Assert.Null(orchestrator.Dossier);
        Assert.Empty(await orchestrator.ContextStore.LoadedMemoryEntityKeys());
        Assert.DoesNotContain("Acme Corp", await orchestrator.ContextStore.RenderedMemoryContext(), StringComparison.Ordinal);

        await orchestrator.StopSessionAndExportAsync();
    });

    [Fact(DisplayName = "Concurrent runPostCallAgentSync preserves lastReport memory fields and never resurrects cleared reports")]
    public Task ConcurrentPostCallSyncPreservesMemoryFieldsAndRespectsClear() => SingleThreadContext.Run(async ui =>
    {
        using var sandbox = MemorySandbox(o => o.AutoUpdateMemory = false);
        var syncGate = new AsyncGate();
        var backend = new RecordingMockBackend(async request =>
        {
            switch (request.Role)
            {
                case AgentRole.PostCallSummary:
                    return Summary("Sync Race Call", "Testing sync + memory concurrency.");
                case AgentRole.PostCallSync:
                    await syncGate.EnterAndWait();
                    return "Synced recap to CRM successfully.";
                case AgentRole.MemoryConsolidation:
                    return """{"entities": [{"kind": "org", "name": "Northstar Bio", "snapshot": ["Partner org"]}]}""";
                default:
                    return "{}";
            }
        });
        var orchestrator = sandbox.Make(ui, backend: backend);

        await StartAndBriefAsync(orchestrator, "Sync Race Call");
        await SayAsync(orchestrator, Them("Northstar Bio confirmed next month's rollout."));
        await orchestrator.StopSessionAndExportAsync();

        // Start Sync Recap first and hold it mid-flight
        var sync = orchestrator.RunPostCallAgentSyncAsync();
        await syncGate.WaitUntilEntered();

        // Complete a manual memory update while Sync Recap is still running
        await orchestrator.UpdateMemoryNowAsync();
        Assert.True(orchestrator.LastReport?.MemoryUpdated);
        Assert.True(orchestrator.LastReport?.CanUndoMemory);
        var savedChanges = orchestrator.LastReport!.Value.MemoryChanges;
        Assert.NotEmpty(savedChanges);

        // Finishing Sync Recap must preserve the memory fields
        syncGate.Release();
        await sync;

        Assert.True(orchestrator.LastReport?.SyncedWithAgent);
        Assert.Equal("Synced recap to CRM successfully.", orchestrator.LastReport?.SyncOutput);
        Assert.True(orchestrator.LastReport?.MemoryUpdated);
        Assert.True(orchestrator.LastReport?.CanUndoMemory);
        Assert.Equal(savedChanges, orchestrator.LastReport!.Value.MemoryChanges);

        // clearSession during an in-flight sync never resurrects lastReport
        var clearGate = new AsyncGate();
        var clearBackend = new RecordingMockBackend(async request =>
        {
            switch (request.Role)
            {
                case AgentRole.PostCallSummary:
                    return Summary("Clear Sync Call", "Cleared while syncing.");
                case AgentRole.PostCallSync:
                    await clearGate.EnterAndWait();
                    return "Late sync output";
                default:
                    return "{}";
            }
        });
        var second = sandbox.Make(ui, backend: clearBackend);
        await StartAndBriefAsync(second, "Clear Sync Call");
        await SayAsync(second, Them("Short call before clear during sync."));
        await second.StopSessionAndExportAsync();

        var secondSync = second.RunPostCallAgentSyncAsync();
        await clearGate.WaitUntilEntered();
        second.ClearSession();
        Assert.Null(second.LastReport);

        clearGate.Release();
        await secondSync;
        Assert.Null(second.LastReport);
    });

    [Fact(DisplayName = "Auto-consolidation does not block .finishing for back-to-back calls, compactMemoryNow blocks during active calls, and undecodable output reports failure")]
    public Task NonBlockingFinishingActiveCompactionGuardAndDecodeFailureStatus() => SingleThreadContext.Run(async ui =>
    {
        using var sandbox = MemorySandbox();
        var gate = new AsyncGate();
        var backend = new RecordingMockBackend(async request =>
        {
            switch (request.Role)
            {
                case AgentRole.PostCallSummary:
                    return Summary("Back To Back 1", "Summary 1.");
                case AgentRole.MemoryConsolidation:
                    await gate.EnterAndWait();
                    return """{"entities":[{"kind":"person","name":"Should Not Write","snapshot":["Late"]}]}""";
                default:
                    return "{}";
            }
        });
        var orchestrator = sandbox.Make(ui, backend: backend);
        await StartAndBriefAsync(orchestrator, "Back To Back 1");

        // While active, compactMemoryNow must refuse to run
        Assert.Null(await orchestrator.CompactMemoryNowAsync());
        Assert.Contains("Finish the active call", orchestrator.LastMemoryStatusMessage, StringComparison.Ordinal);

        await SayAsync(orchestrator, [.. Enumerable.Range(1, 6).Select(i => You($"Substantive back-to-back call segment number {i}."))]);

        // Stop returns in .idle while consolidation runs in the background
        await orchestrator.StopSessionAndExportAsync();
        Assert.Equal(CallSessionState.Idle, orchestrator.State);
        await gate.WaitUntilEntered();
        Assert.True(orchestrator.IsUpdatingMemory);

        // Starting Call 2 immediately succeeds and cancels Call 1's background consolidation
        await StartAsync(orchestrator, "Back To Back 2");
        Assert.Equal(CallSessionState.Active, orchestrator.State);
        gate.Release();
        await orchestrator.WaitForMemoryConsolidationAsync();
        Assert.Null(sandbox.ReadVaultFile("people/should-not-write.md"));
        await orchestrator.StopSessionAndExportAsync();

        // Undecodable consolidation output reports an explicit failure
        var badBackend = new RecordingMockBackend(request => request.Role switch
        {
            AgentRole.PostCallSummary => Summary("Bad JSON Call", "Done."),
            AgentRole.MemoryConsolidation => "Sorry, I cannot format JSON right now.",
            _ => "{}",
        });
        var second = sandbox.Make(ui, backend: badBackend);
        await StartAndBriefAsync(second, "Bad JSON Call");
        await SayAsync(second, [.. Enumerable.Range(1, 6).Select(i => You($"Substantive decode failure call segment {i}."))]);
        await second.StopSessionAndExportAsync();
        await second.WaitForMemoryConsolidationAsync();

        Assert.Contains("Memory update failed", second.LastMemoryStatusMessage, StringComparison.Ordinal);
        Assert.False(second.LastReport?.MemoryUpdated);
    });
}
