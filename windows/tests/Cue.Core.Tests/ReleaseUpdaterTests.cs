// Ported from macos/Tests/CueCoreTests/ReleaseUpdaterTests.swift @ upstream 3c93cab
// Plan 007 ports the AppSettings test (Swift line 494). The release tests are in ReleaseUpdaterTests.Releases.cs (plan 014).

using Cue.Core.Models;

namespace Cue.Core.Tests;

public partial class ReleaseUpdaterTests
{
    // MARK: - AppSettings Backwards Compatibility

    [Fact(DisplayName = "AppSettings decodes legacy JSON missing autoCheckForUpdates with default true and round-trips false")]
    public void AppSettingsAutoCheckForUpdatesBackwardsCompatibility()
    {
        Assert.True(AppSettings.Default.AutoCheckForUpdates);

        const string legacyJSON = """
        {
          "settingsVersion": 2,
          "backendChoice": "claude",
          "claudeCLIPath": "",
          "codexCLIPath": "",
          "claudeFastModel": "claude-haiku-4-5",
          "claudeDeepModel": "sonnet",
          "codexModel": "",
          "stealthModeEnabled": true,
          "autoDetectCalls": true,
          "allowWebSearch": true,
          "useOnDeviceExtractor": true,
          "coachIntervalSeconds": 3,
          "preemptIntervalSeconds": 45,
          "maxConcurrentWorkers": 3,
          "exportDirectory": "/tmp/calls",
          "workingDirectory": "/tmp",
          "userDisplayName": "Jordan",
          "researchInstructions": "Prompt",
          "postCallSyncPrompt": "Sync",
          "customVocabulary": ""
        }
        """;

        var decoded = CueJson.Deserialize<AppSettings>(legacyJSON);
        Assert.True(decoded.AutoCheckForUpdates);

        var disabled = decoded;
        disabled.AutoCheckForUpdates = false;
        var encoded = CueJson.SerializeToUtf8Bytes(disabled);
        var roundTripped = CueJson.Deserialize<AppSettings>(encoded);
        Assert.False(roundTripped.AutoCheckForUpdates);
    }
}
