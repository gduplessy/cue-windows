// Ported from Tests/CueCoreTests/MemoryStoreTests.swift @ upstream 3c93cab
// Plan 007 ports the model-decoding test (Swift line 741). The MarkdownMemoryStore tests are ported by plan 013.

using Cue.Core.Memory;
using Cue.Core.Models;

namespace Cue.Core.Tests;

public class MemoryStoreTests
{
    // MARK: - 11. Backwards-Compatible Decoding & Lenient Patch Parsing

    [Fact(DisplayName = "AppSettings and PostCallReport decode legacy JSON cleanly and clamp memoryCompactionIntervalCalls")]
    public void BackwardsCompatibleModelDecoding()
    {
        // Legacy AppSettings JSON missing all new memory fields
        const string legacySettingsJSON = """
        {
          "backendChoice": "claude",
          "claudeFastModel": "claude-haiku-4-5",
          "claudeDeepModel": "sonnet",
          "codexModel": "",
          "stealthModeEnabled": true,
          "autoDetectCalls": true,
          "coachIntervalSeconds": 3,
          "preemptIntervalSeconds": 45,
          "maxConcurrentWorkers": 3,
          "exportDirectory": "/tmp/cue",
          "workingDirectory": "/tmp",
          "userDisplayName": "Alex"
        }
        """;
        var decodedSettings = CueJson.Deserialize<AppSettings>(legacySettingsJSON);
        Assert.True(decodedSettings.MemoryEnabled);
        // Upgraded installs default autoUpdateMemory to false (opt-in) while AppSettings.default keeps true
        Assert.False(decodedSettings.AutoUpdateMemory);
        Assert.True(AppSettings.Default.AutoUpdateMemory);
        Assert.Equal(AppSettings.DefaultMemoryDirectory, decodedSettings.MemoryDirectory);
        Assert.Equal(10, decodedSettings.MemoryCompactionIntervalCalls);

        // Clamping of memoryCompactionIntervalCalls (3...100)
        const string lowIntervalJSON = """
        {
          "memoryCompactionIntervalCalls": 1
        }
        """;
        var lowDecoded = CueJson.Deserialize<AppSettings>(lowIntervalJSON);
        Assert.Equal(3, lowDecoded.MemoryCompactionIntervalCalls);

        const string highIntervalJSON = """
        {
          "memoryCompactionIntervalCalls": 500
        }
        """;
        var highDecoded = CueJson.Deserialize<AppSettings>(highIntervalJSON);
        Assert.Equal(100, highDecoded.MemoryCompactionIntervalCalls);

        // Legacy PostCallReport JSON missing new memory fields
        const string legacyReportJSON = """
        {
          "id": "11111111-2222-3333-4444-555555555555",
          "title": "Legacy Call",
          "startedAt": 1000,
          "endedAt": 2000,
          "summary": "Discussed roadmap.",
          "keyDecisions": ["Ship v1"],
          "actionItems": ["Follow up"],
          "markdownPath": "/tmp/legacy.md",
          "syncedWithAgent": false
        }
        """;
        var decodedReport = CueJson.Deserialize<PostCallReport>(legacyReportJSON);
        Assert.Equal("Legacy Call", decodedReport.Title);
        Assert.False(decodedReport.MemoryUpdated);
        Assert.True(decodedReport.MemoryChanges.IsEmpty);
        Assert.False(decodedReport.CanUndoMemory);
        Assert.False(decodedReport.MemoryUndone);

        // Lenient MemoryPatch decoding: handles "organization" -> .org, case variants, string facts
        const string lenientPatchJSON = """
        {
          "user_snapshot_updates": [
            {"fact": "Raised Series A", "supersedes": null, "source_speaker": "you"},
            "Plain string fact fallback"
          ],
          "entities": [
            {
              "kind": "Organization",
              "name": "Northwind Health",
              "domains": ["northwind.health"],
              "call_dynamic": "Constructive partnership review",
              "facts": [{"fact": "Expanding to 20 clinics", "source_speaker": "remote"}],
              "commitments": [{"owner": "Alex", "text": "Send API docs", "status": "DONE"}]
            },
            {
              "kind": "totally_unknown_kind",
              "name": "FHIR Integration"
            }
          ],
          "objections_and_answers": [
            {"question": "Are you HIPAA compliant?", "answer": "Yes, BAA available on Enterprise tier."}
          ],
          "new_vocabulary": ["FHIR", "Northwind Health"]
        }
        """;
        var patch = CueJson.Deserialize<MemoryPatch>(lenientPatchJSON);
        Assert.Equal(2, patch.UserSnapshotUpdates?.Count);
        Assert.Equal(2, patch.Entities?.Count);
        Assert.Equal(MemoryEntityKind.Org, patch.Entities?[0].Kind);
        Assert.Equal("resolved", patch.Entities?[0].Commitments?.FirstOrDefault()?.Status);
        Assert.Equal(MemoryEntityKind.Topic, patch.Entities?[1].Kind);
        Assert.Equal(1, patch.ObjectionsAndAnswers?.Count);
        Assert.Equal(["FHIR", "Northwind Health"], patch.NewVocabulary);
    }
}
