// Ported from macos/Tests/CueCoreTests/OrchestratorAndPromptsTests.swift @ upstream 3c93cab
// Plan 019: the four tests that drive CallOrchestrator.
using System.Text.Json;
using Cue.Core.Agents.Orchestrator;
using Cue.Core.Models;

#pragma warning disable CA1861 // Expected-value arrays read inline, matching the Swift assertions.

namespace Cue.Core.Tests;

public partial class OrchestratorAndPromptsTests
{
    [Fact(DisplayName = "CallOrchestrator pushes initial custom vocabulary to the TranscriptionEngine on session start")]
    public Task OrchestratorPushesVocabularyOnStart() => SingleThreadContext.Run(async ui =>
    {
        using var sandbox = new OrchestratorSandbox();
        sandbox.Configure(s =>
        {
            s.BackendChoice = AgentBackendChoice.CodexOnly;
            s.UseOnDeviceExtractor = false;
            s.CustomVocabulary = "Acme Corp, Priya Nair\nSOC 2, acme corp";
            return s;
        });
        var speech = new FakeTranscriptionEngine();
        var orchestrator = sandbox.Make(ui, speech);

        await orchestrator.StartSessionAsync("Northwind Sync", enableAudioCapture: false);
        Assert.Equal(["Acme Corp", "Priya Nair", "SOC 2"], speech.VocabularyUpdates[0]);

        await orchestrator.StopSessionAndExportAsync();
        Assert.Equal(CallSessionState.Idle, orchestrator.State);
    });

    [Fact(DisplayName = "CallOrchestrator enforces maxRetainedTips prioritizing pinned/latest cards and resets state on clearSession()")]
    public Task OrchestratorTipCapAndClearSession() => SingleThreadContext.Run(ui =>
    {
        using var sandbox = new OrchestratorSandbox();
        var orchestrator = sandbox.Make(ui);

        var pinnedOld = new TipCard(TipKind.Research, "Pinned Benchmark", ["Keep me"], priority: TipPriority.High, isPinned: true);
        var dismissedOld = new TipCard(TipKind.Nudge, "Dismissed Old", ["Drop first"], priority: TipPriority.Low, isDismissed: true);
        orchestrator.InsertTip(pinnedOld);
        orchestrator.InsertTip(dismissedOld);

        const int extraCount = CallOrchestrator.MaxRetainedTips + 10;
        for (var idx = 1; idx <= extraCount; idx++)
        {
            orchestrator.InsertTip(new TipCard(TipKind.Answer, $"Tip {idx}", [$"Bullet {idx}"], priority: TipPriority.Medium));
        }

        Assert.Equal(CallOrchestrator.MaxRetainedTips, orchestrator.Tips.Count);
        Assert.Contains(orchestrator.Tips, t => t.Id == pinnedOld.Id);
        Assert.DoesNotContain(orchestrator.Tips, t => t.Id == dismissedOld.Id);
        Assert.Equal($"Tip {extraCount}", orchestrator.Tips[0].Title);

        // Populate other session fields to verify clearSession()
        orchestrator.ActiveCallName = "Northwind Debrief";
        orchestrator.StartedAt = DateTimeOffset.UtcNow;
        orchestrator.ErrorMessage = "Temporary warning";
        orchestrator.RemoteSilentWarning = true;
        orchestrator.Dossier = new CallDossier("Northwind Debrief");
        orchestrator.ReferencedLinks = [new CardLink("Spec", "https://example.com/spec")];
        orchestrator.PreemptedQuestions = [new PreemptedQuestion("Timeline?", "October 15 beta target.")];
        orchestrator.Transcript = [new TranscriptSegment(AudioChannel.RemoteSystem, "Hello")];
        orchestrator.LastExtractorSummary = "Checked pricing";
        orchestrator.LastReport = new PostCallReport(
            title: "Northwind Debrief",
            startedAt: DateTimeOffset.UtcNow.AddSeconds(-300),
            endedAt: DateTimeOffset.UtcNow,
            summary: "Done",
            markdownPath: "/tmp/debrief.md");

        // clearSession() must be a no-op while session is active
        orchestrator.State = CallSessionState.Active;
        Assert.True(orchestrator.HasClearableUIContent);
        orchestrator.ClearSession();
        Assert.Equal("Northwind Debrief", orchestrator.ActiveCallName);
        Assert.NotEmpty(orchestrator.Tips);

        // clearUI() clears visual cards/brief/docs while active without stopping or wiping the transcript
        orchestrator.ClearUI();
        Assert.Equal(CallSessionState.Active, orchestrator.State);
        Assert.Equal("Northwind Debrief", orchestrator.ActiveCallName);
        Assert.Empty(orchestrator.Tips);
        Assert.Null(orchestrator.Dossier);
        Assert.Empty(orchestrator.ReferencedLinks);
        Assert.Empty(orchestrator.PreemptedQuestions);
        Assert.Null(orchestrator.ErrorMessage);
        Assert.Single(orchestrator.Transcript);
        Assert.False(orchestrator.HasClearableUIContent);

        // Returning to idle with leftover report/transcript still reports clearable content and clearUI() resets all
        orchestrator.State = CallSessionState.Idle;
        Assert.True(orchestrator.HasClearableUIContent);
        orchestrator.ClearUI();
        Assert.Equal("Live Call", orchestrator.ActiveCallName);
        Assert.Null(orchestrator.StartedAt);
        Assert.Null(orchestrator.ErrorMessage);
        Assert.False(orchestrator.RemoteSilentWarning);
        Assert.Null(orchestrator.Dossier);
        Assert.Empty(orchestrator.Tips);
        Assert.Empty(orchestrator.ReferencedLinks);
        Assert.Empty(orchestrator.PreemptedQuestions);
        Assert.Empty(orchestrator.Transcript);
        Assert.Empty(orchestrator.Workers);
        Assert.Null(orchestrator.LastExtractorSummary);
        Assert.Null(orchestrator.LastReport);
        Assert.False(orchestrator.HasClearableUIContent);
        return Task.CompletedTask;
    });

    [Fact(DisplayName = "CallOrchestrator.upsertTipCard updates in place, merges reactive collisions, bubbles below pinned cards, and syncs dismissTip/clearUI")]
    public Task OrchestratorLivingCardsUpsertAndRegistrySync() => SingleThreadContext.Run(async ui =>
    {
        using var sandbox = new OrchestratorSandbox();
        var orchestrator = sandbox.Make(ui);

        var olderDate = DateTimeOffset.UtcNow.AddSeconds(-120);
        var midDate = DateTimeOffset.UtcNow.AddSeconds(-60);

        var pinnedCard = new TipCard(
            TipKind.Research,
            "Pinned Executive Brief",
            ["Key Q4 target is $4M ARR."],
            createdAt: olderDate,
            isPinned: true,
            topicKey: "exec-brief",
            updatedAt: olderDate);
        var targetID = Guid.NewGuid();
        var linkA = new CardLink("Acme Pricing Doc", "https://docs.google.com/document/d/acme-pricing/edit", LinkKind.GoogleDoc);
        var linkB = new CardLink("CloudDB Benchmark Sheet", "https://docs.google.com/spreadsheets/d/clouddb-bench/edit", LinkKind.GoogleSheet);
        var initialTarget = new TipCard(
            TipKind.Research,
            "Acme Corp Pricing",
            ["Enterprise tier starts at $48k/yr."],
            detail: "Initial pricing note.",
            sources: new[] { "Pricing Sheet", "Sales Notes" },
            links: new[] { linkA },
            createdAt: olderDate,
            isPinned: false,
            topicKey: "acme-pricing",
            revision: 1,
            updatedAt: olderDate,
            id: targetID);
        var newerUnpinned = new TipCard(
            TipKind.Research,
            "CloudDB Migration Timeline",
            ["Phase 1 rollout begins in Q3."],
            createdAt: midDate,
            isPinned: false,
            topicKey: "clouddb-migration",
            updatedAt: midDate);

        orchestrator.UpsertTipCard(null, pinnedCard.TopicKey, pinnedCard);
        orchestrator.UpsertTipCard(null, initialTarget.TopicKey, initialTarget);
        orchestrator.UpsertTipCard(null, newerUnpinned.TopicKey, newerUnpinned);

        // Confirm initial ordering: pinned first, then newerUnpinned, then initialTarget
        Assert.Equal([pinnedCard.Id, newerUnpinned.Id, targetID], orchestrator.VisibleTips.Select(t => t.Id));

        // Mark target card as updating, then update in place by targetCardID
        orchestrator.SetCardUpdating(targetID, isUpdating: true);
        Assert.True(orchestrator.Tips.Single(t => t.Id == targetID).IsUpdating);

        var replacementTip = new TipCard(
            TipKind.Research,
            "Acme Corp Pricing & Volume Tiers",
            [
                "Enterprise tier starts at $48k/yr.",
                "Volume discount of 15% applies above 100 seats.",
                "Annual prepay includes dedicated onboarding.",
            ],
            detail: "Updated with volume tier schedule.",
            sources: new[] { "sales notes", "Enterprise Rate Card" },
            links: new[]
            {
                new CardLink("Acme Pricing Duplicate", "https://docs.google.com/document/d/acme-pricing/edit", LinkKind.GoogleDoc),
                linkB,
            },
            priority: TipPriority.High,
            topicKey: "acme-pricing");
        var updated = orchestrator.UpsertTipCard(targetID, "acme-pricing", replacementTip);

        Assert.Equal(targetID, updated.Id);
        Assert.False(updated.IsPinned);
        Assert.Equal(2, updated.Revision);
        Assert.True(updated.UpdatedAt > olderDate);
        Assert.False(updated.IsUpdating);
        Assert.Equal(2, updated.Links.Count);
        Assert.Equal(["Pricing Sheet", "Sales Notes", "Enterprise Rate Card"], updated.Sources);
        Assert.Equal(3, updated.Bullets.Count);
        Assert.Equal(3, orchestrator.Tips.Count);
        // Unpinned updated card bubbles to top below pinned cards
        Assert.Equal([pinnedCard.Id, targetID, newerUnpinned.Id], orchestrator.VisibleTips.Select(t => t.Id));

        // Updating a pinned card preserves isPinned == true and stays at top
        var pinnedUpdate = orchestrator.UpsertTipCard(
            pinnedCard.Id,
            "exec-brief",
            new TipCard(TipKind.Research, "Pinned Executive Brief", ["Q4 target updated to $4.2M ARR."]));
        Assert.Equal(pinnedCard.Id, pinnedUpdate.Id);
        Assert.True(pinnedUpdate.IsPinned);
        Assert.Equal(2, pinnedUpdate.Revision);
        Assert.Equal(pinnedCard.Id, orchestrator.VisibleTips[0].Id);

        // Reactive collision merge by normalized topicKey (targetCardID == nil): merges unique bullets capped at 5
        var topicCollisionTip = new TipCard(
            TipKind.Research,
            "Acme Pricing Add-ons",
            [
                "Enterprise tier starts at $48k/yr.", // duplicate (case-insensitive)
                "SSO add-on is bundled in Enterprise.",
                "EU data residency adds 8% uplift.",
                "Dedicated support engineer costs $12k/yr.", // 6th unique bullet -> should cap at 5
            ],
            detail: "Add-on schedule from Q4 deck.",
            topicKey: "The Acme Pricing");
        var topicMerged = orchestrator.UpsertTipCard(null, "The Acme Pricing", topicCollisionTip);
        Assert.Equal(targetID, topicMerged.Id);
        Assert.Equal(3, topicMerged.Revision);
        Assert.Equal(3, orchestrator.Tips.Count);
        Assert.Equal(5, topicMerged.Bullets.Count);
        Assert.Contains("SSO add-on is bundled in Enterprise.", topicMerged.Bullets);
        Assert.Contains("EU data residency adds 8% uplift.", topicMerged.Bullets);
        Assert.DoesNotContain("Dedicated support engineer costs $12k/yr.", topicMerged.Bullets);
        Assert.Contains("Updated with volume tier schedule.", topicMerged.Detail, StringComparison.Ordinal);
        Assert.Contains("Add-on schedule from Q4 deck.", topicMerged.Detail, StringComparison.Ordinal);

        // Exact normalized title collision merge (targetCardID == nil, no topicKey) merges cleanly in place
        var exactTitleCollisionTip = new TipCard(
            TipKind.Research,
            "The CloudDB Migration Timeline!",
            [
                "Phase 1 rollout begins in Q3.", // duplicate
                "Zero-downtime cutover requires dual-write window.",
                "Schema freeze scheduled 2 weeks prior.",
            ]);
        var exactTitleMerged = orchestrator.UpsertTipCard(null, null, exactTitleCollisionTip);
        Assert.Equal(newerUnpinned.Id, exactTitleMerged.Id);
        Assert.Equal(2, exactTitleMerged.Revision);
        Assert.Equal(3, orchestrator.Tips.Count);
        Assert.Equal(
            [
                "Phase 1 rollout begins in Q3.",
                "Zero-downtime cutover requires dual-write window.",
                "Schema freeze scheduled 2 weeks prior.",
            ],
            exactTitleMerged.Bullets);

        // Non-matching title sharing generic words must NOT blindly fuzzy-merge into newerUnpinned
        var distinctSubtopicSaved = orchestrator.UpsertTipCard(
            null,
            null,
            new TipCard(TipKind.Research, "CloudDB Migration Timeline Risks", ["Rollback rehearsal required before production cutover."]));
        Assert.NotEqual(newerUnpinned.Id, distinctSubtopicSaved.Id);
        Assert.Equal(1, distinctSubtopicSaved.Revision);
        Assert.Equal(4, orchestrator.Tips.Count);

        // Register all cards in contextStore and verify dismissTip removes from active registry
        foreach (var tip in orchestrator.Tips)
        {
            await orchestrator.ContextStore.RegisterOrUpdateActiveCard(tip);
        }
        Assert.Equal(targetID, (await orchestrator.ContextStore.ActiveCard(null, "acme-pricing", null))?.CardID);

        orchestrator.DismissTip(targetID);
        var removedAfterDismiss = false;
        for (var i = 0; i < 50 && !removedAfterDismiss; i++)
        {
            removedAfterDismiss = await orchestrator.ContextStore.ActiveCard(null, "acme-pricing", null) is null;
            if (!removedAfterDismiss)
            {
                await Task.Delay(10);
            }
        }
        Assert.True(removedAfterDismiss);
        Assert.DoesNotContain(orchestrator.VisibleTips, t => t.Id == targetID);

        // clearUI in .active state removes remaining cards from contextStore's active registry
        orchestrator.State = CallSessionState.Active;
        orchestrator.ClearUI();
        Assert.Empty(orchestrator.Tips);
        var clearedActiveRegistry = false;
        for (var i = 0; i < 50 && !clearedActiveRegistry; i++)
        {
            clearedActiveRegistry = (await orchestrator.ContextStore.RenderActiveCardsIndex()).Length == 0;
            if (!clearedActiveRegistry)
            {
                await Task.Delay(10);
            }
        }
        Assert.True(clearedActiveRegistry);

        // Legacy TipCard JSON without v1.1.0 fields decodes cleanly with backward-compatible defaults
        const string legacyCardJSON = """
            {
              "id": "11111111-1111-1111-1111-111111111111",
              "kind": "research",
              "title": "Legacy Pricing Card",
              "bullets": ["Standard rate is $20k."],
              "createdAt": 1000
            }
            """;
        var decodedLegacyCard = JsonSerializer.Deserialize<TipCard>(legacyCardJSON, CueJson.Options);
        Assert.Null(decodedLegacyCard.TopicKey);
        Assert.Equal(1, decodedLegacyCard.Revision);
        Assert.Equal(decodedLegacyCard.CreatedAt, decodedLegacyCard.UpdatedAt);
        Assert.False(decodedLegacyCard.IsUpdating);
    });

    [Fact(DisplayName = "ContextStore.activeCard and CallOrchestrator.upsertTipCard prevent cross-entity collisions and support worker-redirected preserveExistingContent merges")]
    public Task V131DeterministicCardMatchingAndPreserveExistingContent() => SingleThreadContext.Run(async ui =>
    {
        using var sandbox = new OrchestratorSandbox();
        var orchestrator = sandbox.Make(ui);

        // 1. Insert first competitor card ("Northwind Health" / northwind-health-competitor)
        var northwindID = Guid.NewGuid();
        var northwindCard = new TipCard(
            TipKind.Research,
            "Northwind Health",
            [
                "Founded in 2021; $18M Series A.",
                "Offers direct-to-employer diagnostic panels.",
            ],
            detail: "Initial Northwind Health overview.",
            sources: new[] { "Northwind Press Release" },
            links: new[] { new CardLink("Northwind Site", "https://northwind.example.com", LinkKind.Web) },
            topicKey: "northwind-health-competitor",
            id: northwindID);
        var savedNorthwind = orchestrator.UpsertTipCard(null, "northwind-health-competitor", northwindCard);
        Assert.Equal(northwindID, savedNorthwind.Id);
        Assert.Equal(1, savedNorthwind.Revision);
        Assert.Equal("C1", await orchestrator.ContextStore.RegisterOrUpdateActiveCard(savedNorthwind));

        // 2. Distinct competitor sharing generic words ("Contoso Health") must NOT collide
        Assert.Null(await orchestrator.ContextStore.ActiveCard(null, "contoso-health-competitor", "Contoso Health competitor overview"));
        Assert.Null(await orchestrator.ContextStore.ActiveCard(null, null, "Contoso Health"));

        var contosoID = Guid.NewGuid();
        var contosoCard = new TipCard(
            TipKind.Research,
            "Contoso Health",
            [
                "Raised $42M Series B focused on regional clinics.",
                "Priced at $199/member/year.",
            ],
            topicKey: "contoso-health-competitor",
            id: contosoID);
        var savedContoso = orchestrator.UpsertTipCard(null, "contoso-health-competitor", contosoCard);
        Assert.Equal(contosoID, savedContoso.Id);
        Assert.NotEqual(northwindID, savedContoso.Id);
        Assert.Equal(1, savedContoso.Revision);
        Assert.Equal(2, orchestrator.Tips.Count);
        Assert.Equal("C2", await orchestrator.ContextStore.RegisterOrUpdateActiveCard(savedContoso));

        // Confirm Northwind Health remained untouched
        var untouchedNorthwind = orchestrator.Tips.Single(t => t.Id == northwindID);
        Assert.Equal("Northwind Health", untouchedNorthwind.Title);
        Assert.Equal(
            ["Founded in 2021; $18M Series A.", "Offers direct-to-employer diagnostic panels."],
            untouchedNorthwind.Bullets);

        // 3. Exact shortID, exact normalized topicKey, and exact normalized title DO match and update in place
        Assert.Equal(northwindID, (await orchestrator.ContextStore.ActiveCard("c1", null, null))?.CardID);
        Assert.Equal(northwindID, (await orchestrator.ContextStore.ActiveCard(null, "Northwind Health Competitor!", null))?.CardID);
        Assert.Equal(northwindID, (await orchestrator.ContextStore.ActiveCard(null, null, "Who is Northwind Health?"))?.CardID);

        // Exact normalized topicKey updates Contoso in place
        var contosoTopicUpdate = orchestrator.UpsertTipCard(
            null,
            "The Contoso Health Competitor!",
            new TipCard(TipKind.Research, "Contoso Health Pricing", ["Enterprise volume discount starts at 500 seats."]));
        Assert.Equal(contosoID, contosoTopicUpdate.Id);
        Assert.Equal(2, contosoTopicUpdate.Revision);
        Assert.Equal(2, orchestrator.Tips.Count);
        Assert.Contains("Raised $42M Series B focused on regional clinics.", contosoTopicUpdate.Bullets);
        Assert.Contains("Enterprise volume discount starts at 500 seats.", contosoTopicUpdate.Bullets);

        // Exact normalized title updates Northwind in place (even with topicKey: nil)
        var northwindTitleUpdate = orchestrator.UpsertTipCard(
            null,
            null,
            new TipCard(TipKind.Research, "The Northwind Health!", ["Partnered with 14 regional lab networks."]));
        Assert.Equal(northwindID, northwindTitleUpdate.Id);
        Assert.Equal(2, northwindTitleUpdate.Revision);
        Assert.Equal(2, orchestrator.Tips.Count);
        Assert.Contains("Founded in 2021; $18M Series A.", northwindTitleUpdate.Bullets);
        Assert.Contains("Partnered with 14 regional lab networks.", northwindTitleUpdate.Bullets);

        // 4. Worker-redirected update_card_id merge preserves prior bullets
        var redirectedTip = new TipCard(
            TipKind.Research,
            "Northwind Health Recent Funding",
            [
                "Founded in 2021; $18M Series A.", // duplicate (must not double-insert)
                "Expanded into 12 US states in Q1.",
            ],
            detail: "Follow-up expansion note.",
            sources: new[] { "Q1 Expansion Brief" },
            links: new[] { new CardLink("Expansion Note", "https://docs.example.com/northwind-q1", LinkKind.Web) },
            topicKey: "northwind-health-competitor");
        var redirectedMerged = orchestrator.UpsertTipCard(
            northwindID,
            "northwind-health-competitor",
            redirectedTip,
            preserveExistingContent: true);
        Assert.Equal(northwindID, redirectedMerged.Id);
        Assert.Equal(3, redirectedMerged.Revision);
        Assert.Equal(2, orchestrator.Tips.Count);
        Assert.Equal(
            [
                "Founded in 2021; $18M Series A.",
                "Offers direct-to-employer diagnostic panels.",
                "Partnered with 14 regional lab networks.",
                "Expanded into 12 US states in Q1.",
            ],
            redirectedMerged.Bullets);
        Assert.Contains("Initial Northwind Health overview.", redirectedMerged.Detail, StringComparison.Ordinal);
        Assert.Contains("Follow-up expansion note.", redirectedMerged.Detail, StringComparison.Ordinal);
        Assert.Equal(2, redirectedMerged.Links.Count);
        Assert.Equal(["Northwind Press Release", "Q1 Expansion Brief"], redirectedMerged.Sources);
    });
}
