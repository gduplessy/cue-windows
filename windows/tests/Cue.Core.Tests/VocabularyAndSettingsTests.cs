// Ported from macos/Tests/CueCoreTests/VocabularyAndSettingsTests.swift @ upstream 3c93cab
// UserDefaults suites map to InMemorySettingsStorage; `store.settings.x = y` maps to
// `store.Settings = store.Settings with { X = y }` (AppSettings is a value type in both).

using System.Text;
using Cue.Core.Logging;
using Cue.Core.Models;

namespace Cue.Core.Tests;

public class VocabularyAndSettingsTests
{
    [Fact(DisplayName = "AppSettings decodes legacy saved JSON missing useOnDeviceExtractor gracefully")]
    public void AppSettingsBackwardsCompatibility()
    {
        const string legacyJSON = """
        {
          "backendChoice": "claude",
          "claudeCLIPath": "",
          "codexCLIPath": "",
          "claudeFastModel": "sonnet",
          "claudeDeepModel": "sonnet",
          "codexModel": "",
          "stealthModeEnabled": true,
          "autoDetectCalls": true,
          "allowWebSearch": true,
          "coachIntervalSeconds": 10,
          "preemptIntervalSeconds": 60,
          "maxConcurrentWorkers": 3,
          "exportDirectory": "/tmp/calls",
          "workingDirectory": "/tmp",
          "userDisplayName": "Jordan",
          "researchInstructions": "Custom prompt",
          "postCallSyncPrompt": "Custom sync"
        }
        """;
        var decoded = CueJson.Deserialize<AppSettings>(legacyJSON);
        Assert.False(decoded.UseOnDeviceExtractor);
        Assert.Equal("", decoded.CustomVocabulary);
        Assert.Equal(1, decoded.SettingsVersion);
        Assert.Equal("Custom prompt", decoded.ResearchInstructions);
        Assert.Equal("Custom sync", decoded.PostCallSyncPrompt);

        // Migration upgrades slow v1 defaults and v2->v3 extractor default while strictly preserving custom prompts
        var (migrated, didMigrate) = SettingsStore.MigrateIfNeeded(decoded);
        Assert.True(didMigrate);
        Assert.Equal(AppSettings.CurrentSettingsVersion, migrated.SettingsVersion);
        Assert.Equal(3, migrated.SettingsVersion);
        Assert.Equal("claude-haiku-4-5", migrated.ClaudeFastModel);
        Assert.Equal(3, migrated.CoachIntervalSeconds);
        Assert.Equal(45, migrated.PreemptIntervalSeconds);
        Assert.False(migrated.UseOnDeviceExtractor);
        Assert.Equal("Custom prompt", migrated.ResearchInstructions);
        Assert.Equal("Custom sync", migrated.PostCallSyncPrompt);
    }

    [Fact(DisplayName = "SettingsStore.migrateIfNeeded migrates v2 to v3 once, preserving custom fields and leaving v3 opt-in intact")]
    public void SettingsStoreV2ToV3Migration()
    {
        Assert.Equal(3, AppSettings.CurrentSettingsVersion);
        Assert.False(AppSettings.Default.UseOnDeviceExtractor);

        // 1. v2 settings with useOnDeviceExtractor == true + custom user fields migrate once to v3 with extractor disabled
        var v2Settings = new AppSettings(
            backendChoice: AgentBackendChoice.HybridClaudeCodex,
            claudeCLIPath: "/usr/local/bin/claude",
            codexCLIPath: "/usr/local/bin/codex",
            claudeFastModel: "claude-haiku-4-5",
            claudeDeepModel: "opus",
            codexModel: "o3",
            stealthModeEnabled: false,
            autoDetectCalls: false,
            autoCheckForUpdates: false,
            allowWebSearch: false,
            useOnDeviceExtractor: true,
            logLLMPrompts: true,
            coachIntervalSeconds: 5,
            preemptIntervalSeconds: 30,
            maxConcurrentWorkers: 4,
            exportDirectory: "/tmp/acme-calls",
            workingDirectory: "/tmp/acme-workspace",
            userDisplayName: "Alice",
            researchInstructions: "Check Acme Corp pricing docs first.",
            postCallSyncPrompt: "Sync action items to Acme notes.",
            customVocabulary: "Acme Corp, CloudDB, SOC 2",
            settingsVersion: 2);

        var (migrated, didMigrate) = SettingsStore.MigrateIfNeeded(v2Settings);
        Assert.True(didMigrate);
        Assert.Equal(3, migrated.SettingsVersion);
        Assert.False(migrated.UseOnDeviceExtractor);
        Assert.Equal("Alice", migrated.UserDisplayName);
        Assert.Equal("Acme Corp, CloudDB, SOC 2", migrated.CustomVocabulary);
        Assert.Equal("Check Acme Corp pricing docs first.", migrated.ResearchInstructions);
        Assert.Equal("Sync action items to Acme notes.", migrated.PostCallSyncPrompt);
        Assert.Equal(AgentBackendChoice.HybridClaudeCodex, migrated.BackendChoice);
        Assert.Equal("opus", migrated.ClaudeDeepModel);
        Assert.Equal(5, migrated.CoachIntervalSeconds);
        Assert.Equal(30, migrated.PreemptIntervalSeconds);
        Assert.Equal(4, migrated.MaxConcurrentWorkers);

        // Running migration again on migrated v3 settings is a no-op
        var (secondPass, didMigrateAgain) = SettingsStore.MigrateIfNeeded(migrated);
        Assert.False(didMigrateAgain);
        Assert.Equal(migrated, secondPass);

        // 2. v3 settings where user explicitly re-enabled useOnDeviceExtractor = true must stay intact
        var v3OptIn = migrated;
        v3OptIn.UseOnDeviceExtractor = true;
        var (unchanged, didMigrateV3) = SettingsStore.MigrateIfNeeded(v3OptIn);
        Assert.False(didMigrateV3);
        Assert.Equal(3, unchanged.SettingsVersion);
        Assert.True(unchanged.UseOnDeviceExtractor);

        // 3. End-to-end SettingsStore load persists v2 -> v3 migration and respects subsequent v3 opt-in across reload
        var defaults = new InMemorySettingsStorage();

        var encodedV2 = CueJson.SerializeToUtf8Bytes(v2Settings);
        defaults.Write(encodedV2);

        var store = new SettingsStore(defaults);
        Assert.False(store.DidRecoverFromCorruption);
        Assert.Equal(3, store.Settings.SettingsVersion);
        Assert.False(store.Settings.UseOnDeviceExtractor);
        Assert.Equal("Alice", store.Settings.UserDisplayName);
        Assert.Equal("Acme Corp, CloudDB, SOC 2", store.Settings.CustomVocabulary);
        Assert.Equal("Check Acme Corp pricing docs first.", store.Settings.ResearchInstructions);
        Assert.Equal("Sync action items to Acme notes.", store.Settings.PostCallSyncPrompt);

        store.Settings = store.Settings with { UseOnDeviceExtractor = true };
        var reloaded = new SettingsStore(defaults);
        Assert.Equal(3, reloaded.Settings.SettingsVersion);
        Assert.True(reloaded.Settings.UseOnDeviceExtractor);
    }

    [Fact(DisplayName = "VocabularyHelper parses, deduplicates preserving first casing, caps limits, extracts dossier entities, and merges cleanly")]
    public void VocabularyHelperBehavior()
    {
        var parsed = VocabularyHelper.Parse("  Acme Corp , acme corp\nPriya   Nair,\n,SOC 2, soc 2, Kestrel Bio ");
        Assert.Equal(["Acme Corp", "Priya Nair", "SOC 2", "Kestrel Bio"], parsed);

        // Limit cap behavior
        var manyTerms = string.Join(", ", Enumerable.Range(1, 120).Select(i => $"Term{i}"));
        Assert.Equal(VocabularyHelper.DefaultLimit, VocabularyHelper.Parse(manyTerms).Count);
        Assert.Equal(["Term1", "Term2", "Term3"], VocabularyHelper.Parse(manyTerms, limit: 3));
        Assert.True(VocabularyHelper.Parse(manyTerms, limit: 0).IsEmpty);

        // Dossier extraction filters generic roles, emails, and filler meeting words
        Assert.True(VocabularyHelper.ExtractTerms(null).IsEmpty);
        var dossier = new CallDossier(
            meetingTitle: "Weekly Sync: Northwind / Kestrel Bio Q4 Review",
            attendees:
            [
                "Priya Nair (VP Product, Acme Corp) <priya@acme.example>",
                "Jordan Rivera - CEO at Northwind",
                "Guest",
                "You",
            ]);
        var extracted = VocabularyHelper.ExtractTerms(dossier);
        Assert.Contains("Priya Nair", extracted);
        Assert.Contains("Acme Corp", extracted);
        Assert.Contains("Jordan Rivera", extracted);
        Assert.Contains("Northwind", extracted);
        Assert.Contains("Kestrel Bio", extracted);
        Assert.DoesNotContain("VP Product", extracted);
        Assert.DoesNotContain("CEO", extracted);
        Assert.DoesNotContain("Guest", extracted);
        Assert.DoesNotContain("You", extracted);
        Assert.DoesNotContain(extracted, t => t.Contains('@', StringComparison.Ordinal));

        // Merge prioritizes user terms & preserves user casing over dossier duplicates
        var merged = VocabularyHelper.MergeVocabulary(
            custom: "ACME CORP, ARR",
            dossier: dossier,
            limit: 5);
        Assert.Equal(5, merged.Count);
        Assert.Equal("ACME CORP", merged[0]);
        Assert.Equal("ARR", merged[1]);
        Assert.Single(merged, t => string.Equals(t, "acme corp", StringComparison.OrdinalIgnoreCase));
        Assert.Contains("Priya Nair", merged);

        // AppSettings convenience helpers
        var settings = AppSettings.Default;
        settings.CustomVocabulary = "ACME CORP\nEBITDA";
        Assert.Equal(["ACME CORP", "EBITDA"], settings.ParsedVocabularyTerms());
        var settingsMerged = settings.MergedVocabularyTerms(dossier);
        Assert.Equal("ACME CORP", settingsMerged[0]);
        Assert.Contains("EBITDA", settingsMerged);
        Assert.Contains("Northwind", settingsMerged);
    }

    [Fact(DisplayName = "SettingsStore recovers from corrupted JSON by backing up raw bytes, flagging recovery, and persisting clean defaults")]
    public void SettingsStoreCorruptedJSONRecovery()
    {
        var defaults = new InMemorySettingsStorage();

        var corruptedPayload = Encoding.UTF8.GetBytes("{ \"backendChoice\": 12345, broken-json");
        defaults.Write(corruptedPayload);

        var store = new SettingsStore(defaults);
        Assert.True(store.DidRecoverFromCorruption);
        Assert.Equal(AppSettings.Default, store.Settings);
        Assert.Equal(corruptedPayload, defaults.CorruptedBackup);

        // Persisted clean defaults ensure subsequent launches do not loop in corruption recovery
        var reloaded = new SettingsStore(defaults);
        Assert.False(reloaded.DidRecoverFromCorruption);
        Assert.Equal(AppSettings.Default, reloaded.Settings);
    }

    [Fact(DisplayName = "SettingsStore recovers from unexpected non-Data storage value and persists normal updates")]
    public void SettingsStoreNonDataRecoveryAndRoundTrip()
    {
        var defaults = new InMemorySettingsStorage { HasNonDataValue = true };

        var recovered = new SettingsStore(defaults);
        Assert.True(recovered.DidRecoverFromCorruption);
        Assert.Equal(AppSettings.Default, recovered.Settings);

        recovered.Settings = recovered.Settings with { UserDisplayName = "Morgan" };
        recovered.Settings = recovered.Settings with { CustomVocabulary = "Northwind, Kestrel Bio" };
        recovered.Settings = recovered.Settings with { LogLLMPrompts = true };

        var reloaded = new SettingsStore(defaults);
        Assert.False(reloaded.DidRecoverFromCorruption);
        Assert.Equal("Morgan", reloaded.Settings.UserDisplayName);
        Assert.Equal("Northwind, Kestrel Bio", reloaded.Settings.CustomVocabulary);
        Assert.True(reloaded.Settings.LogLLMPrompts);
    }

    [Fact(DisplayName = "AppSettings defaults logLLMPrompts to false when decoding legacy JSON")]
    public void AppSettingsLegacyLogLLMPromptsDefault()
    {
        const string legacyJSON = """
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
          "userDisplayName": "Jordan"
        }
        """;
        var decoded = CueJson.Deserialize<AppSettings>(legacyJSON);
        Assert.False(decoded.LogLLMPrompts);
        Assert.Equal("", decoded.UserContext);
    }

    [Fact(DisplayName = "AppSettings.userContext defaults to empty for legacy JSON and persists across SettingsStore save/reload")]
    public void AppSettingsUserContextDefaultAndPersistence()
    {
        Assert.Equal("", AppSettings.Default.UserContext);

        // Legacy JSON missing `userContext` decodes cleanly with empty default
        const string legacyJSON = """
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
          "userDisplayName": "Alice"
        }
        """;
        var decoded = CueJson.Deserialize<AppSettings>(legacyJSON);
        Assert.Equal("", decoded.UserContext);

        // Persist userContext via SettingsStore and verify reload round-trip
        var defaults = new InMemorySettingsStorage();

        const string expectedContext = "Alice is CEO of Acme Corp, building CloudDB (managed Postgres for SaaS teams).";
        var store = new SettingsStore(defaults);
        store.Settings = store.Settings with { UserDisplayName = "Alice" };
        store.Settings = store.Settings with { UserContext = expectedContext };

        var reloaded = new SettingsStore(defaults);
        Assert.False(reloaded.DidRecoverFromCorruption);
        Assert.Equal("Alice", reloaded.Settings.UserDisplayName);
        Assert.Equal(expectedContext, reloaded.Settings.UserContext);
    }

    [Fact(DisplayName = "AppSettings.useAppleCalendar defaults to true for legacy JSON and persists across SettingsStore save/reload")]
    public void AppSettingsUseAppleCalendarDefaultAndPersistence()
    {
        Assert.True(AppSettings.Default.UseAppleCalendar);

        // Legacy JSON missing `useAppleCalendar` decodes cleanly with default true
        const string legacyJSON = """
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
          "userDisplayName": "Alice"
        }
        """;
        var decoded = CueJson.Deserialize<AppSettings>(legacyJSON);
        Assert.True(decoded.UseAppleCalendar);

        // Persist toggled values via SettingsStore and verify reload round-trip
        var defaults = new InMemorySettingsStorage();

        var store = new SettingsStore(defaults);
        Assert.True(store.Settings.UseAppleCalendar);

        store.Settings = store.Settings with { UseAppleCalendar = false };
        var reloadedDisabled = new SettingsStore(defaults);
        Assert.False(reloadedDisabled.DidRecoverFromCorruption);
        Assert.False(reloadedDisabled.Settings.UseAppleCalendar);

        reloadedDisabled.Settings = reloadedDisabled.Settings with { UseAppleCalendar = true };
        var reloadedEnabled = new SettingsStore(defaults);
        Assert.False(reloadedEnabled.DidRecoverFromCorruption);
        Assert.True(reloadedEnabled.Settings.UseAppleCalendar);
    }

    [Fact(DisplayName = "AppSettings.autoEndCalls defaults to true for legacy JSON and persists across SettingsStore save/reload")]
    public void AppSettingsAutoEndCallsDefaultAndPersistence()
    {
        Assert.True(AppSettings.Default.AutoEndCalls);

        const string legacyJSON = """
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
          "userDisplayName": "Alice"
        }
        """;
        var decoded = CueJson.Deserialize<AppSettings>(legacyJSON);
        Assert.True(decoded.AutoEndCalls);

        var defaults = new InMemorySettingsStorage();

        var store = new SettingsStore(defaults);
        Assert.True(store.Settings.AutoEndCalls);

        store.Settings = store.Settings with { AutoEndCalls = false };
        var reloadedDisabled = new SettingsStore(defaults);
        Assert.False(reloadedDisabled.DidRecoverFromCorruption);
        Assert.False(reloadedDisabled.Settings.AutoEndCalls);

        reloadedDisabled.Settings = reloadedDisabled.Settings with { AutoEndCalls = true };
        var reloadedEnabled = new SettingsStore(defaults);
        Assert.False(reloadedEnabled.DidRecoverFromCorruption);
        Assert.True(reloadedEnabled.Settings.AutoEndCalls);
    }

    [Fact(DisplayName = "PostCallReport preserves optional autoEndReasonLabel and decodes legacy payloads as nil")]
    public void PostCallReportAutoEndReasonLabel()
    {
        var now = DateTimeOffset.UtcNow;
        var reportWithReason = new PostCallReport(
            title: "Zoom Sync",
            startedAt: now.AddSeconds(-600),
            endedAt: now,
            summary: "Wrapped up sprint planning.",
            markdownPath: "/tmp/zoom-sync.md",
            autoEndReasonLabel: "AUTO-SAVED · Zoom ended");
        Assert.Equal("AUTO-SAVED · Zoom ended", reportWithReason.AutoEndReasonLabel);

        var encoded = CueJson.SerializeToUtf8Bytes(reportWithReason);
        var decoded = CueJson.Deserialize<PostCallReport>(encoded);
        Assert.Equal("AUTO-SAVED · Zoom ended", decoded.AutoEndReasonLabel);

        var manualReport = new PostCallReport(
            title: "Manual Call",
            startedAt: now.AddSeconds(-300),
            endedAt: now,
            summary: "Quick check-in.",
            markdownPath: "/tmp/manual.md");
        Assert.Null(manualReport.AutoEndReasonLabel);
    }

    // MARK: - Windows-specific

    [Fact(DisplayName = "FileSettingsStorage writes atomically and recovers from a directory at the settings path")]
    public void FileSettingsStorageWritesAtomicallyAndRecoversFromDirectoryAtPath()
    {
        var dir = Path.Combine(Path.GetTempPath(), $"cue-settings-{Guid.NewGuid():N}");
        try
        {
            var storage = new FileSettingsStorage(dir);

            // A directory squatting on settings.json is the Windows "non-Data value" case.
            Directory.CreateDirectory(storage.SettingsPath);
            File.WriteAllText(Path.Combine(storage.SettingsPath, "keep.txt"), "user data");
            Assert.True(storage.HasNonDataValue);

            var recovered = new SettingsStore(storage);
            Assert.True(recovered.DidRecoverFromCorruption);
            Assert.Equal(AppSettings.Default, recovered.Settings);
            Assert.True(File.Exists(storage.SettingsPath));
            Assert.False(storage.HasNonDataValue);
            // The squatting directory was moved aside, not deleted.
            var movedAside = Assert.Single(Directory.GetDirectories(dir, "settings.json.non-data-*"));
            Assert.Equal("user data", File.ReadAllText(Path.Combine(movedAside, "keep.txt")));

            recovered.Settings = recovered.Settings with { UserDisplayName = "Morgan" };
            var reloaded = new SettingsStore(storage);
            Assert.False(reloaded.DidRecoverFromCorruption);
            Assert.Equal("Morgan", reloaded.Settings.UserDisplayName);

            // The file on disk is always complete JSON, and no temp files are left behind.
            Assert.Equal("Morgan", CueJson.Deserialize<AppSettings>(File.ReadAllBytes(storage.SettingsPath)).UserDisplayName);
            Assert.Empty(Directory.GetFiles(dir, "*.tmp"));

            // Corrupted bytes are backed up verbatim next to the settings file.
            var corrupted = Encoding.UTF8.GetBytes("{ \"backendChoice\": 12345, broken-json");
            File.WriteAllBytes(storage.SettingsPath, corrupted);
            var afterCorruption = new SettingsStore(storage);
            Assert.True(afterCorruption.DidRecoverFromCorruption);
            Assert.Equal(corrupted, File.ReadAllBytes(storage.CorruptedBackupPath));
            Assert.False(new SettingsStore(storage).DidRecoverFromCorruption);
            Assert.Empty(Directory.GetFiles(dir, "*.tmp"));
        }
        finally
        {
            if (Directory.Exists(dir))
            {
                Directory.Delete(dir, recursive: true);
            }
        }
    }
    [Fact(DisplayName = "SettingsStore reports a settings decode failure and the LLM trace flag through CueLogger")]
    public void SettingsStoreLogsDecodeFailureThroughCueLogger()
    {
        var dir = Path.Combine(Path.GetTempPath(), $"cue-settings-logger-{Guid.NewGuid():N}");
        try
        {
            var logger = new CueLogger(dir);
            var storage = new InMemorySettingsStorage { Data = Encoding.UTF8.GetBytes("{ \"backendChoice\": 12345, broken-json") };

            var store = new SettingsStore(storage, logger);
            Assert.True(store.DidRecoverFromCorruption);
            Assert.False(logger.IsLLMTraceEnabled);

            store.Settings = store.Settings with { LogLLMPrompts = true };
            Assert.True(logger.IsLLMTraceEnabled);

            logger.Flush();
            var logText = File.ReadAllText(logger.LogPath);
            Assert.Contains("[WARN] [settings] Corrupted settings JSON", logText, StringComparison.Ordinal);
            Assert.Contains(SettingsStore.CorruptedBackupKey, logText, StringComparison.Ordinal);
        }
        finally
        {
            if (Directory.Exists(dir))
            {
                Directory.Delete(dir, recursive: true);
            }
        }
    }

    [Fact(DisplayName = "SettingsStore falls back to defaults without overwriting disk when Read throws IOException")]
    public void SettingsStoreFallsBackToDefaultsWithoutWritingWhenReadThrowsIOException()
    {
        var storage = new FaultingSettingsStorage { ReadException = new IOException("sharing violation") };
        var log = new RecordingSettingsLog();

        var store = new SettingsStore(storage, log);

        Assert.Equal(AppSettings.Default, store.Settings);
        Assert.False(store.DidRecoverFromCorruption);
        Assert.Equal(0, storage.WriteCount);
        Assert.Single(log.Warnings);
    }

    [Fact(DisplayName = "SettingsStore still recovers to defaults when WriteCorruptedBackup throws IOException")]
    public void SettingsStoreStillRecoversToDefaultsWhenCorruptedBackupWriteThrowsIOException()
    {
        var storage = new FaultingSettingsStorage
        {
            Data = Encoding.UTF8.GetBytes("{ \"backendChoice\": 12345, broken-json"),
            WriteCorruptedBackupException = new IOException("backup path locked"),
        };
        var log = new RecordingSettingsLog();

        var store = new SettingsStore(storage, log);

        Assert.True(store.DidRecoverFromCorruption);
        Assert.Equal(AppSettings.Default, store.Settings);
        Assert.Equal(1, storage.WriteCount);
        Assert.Equal(2, log.Warnings.Count);
    }

    [Fact(DisplayName = "FileSettingsStorage Write and Read survive a brief contending reader on settings.json")]
    public void FileSettingsStorageWriteAndReadSurviveBriefContendingReader()
    {
        var dir = Path.Combine(Path.GetTempPath(), $"cue-settings-contention-{Guid.NewGuid():N}");
        try
        {
            var storage = new FileSettingsStorage(dir);
            storage.Write(CueJson.SerializeToUtf8Bytes(AppSettings.Default with { UserDisplayName = "Initial" }));

            // Contending FileShare.Read reader: Read succeeds immediately, Write retries until release.
            using (var hold = new SettingsFileHold(storage.SettingsPath, TimeSpan.FromMilliseconds(100), FileShare.Read))
            {
                Assert.True(hold.WaitUntilReady(TimeSpan.FromSeconds(5)));

                var readDuringHold = storage.Read();
                Assert.NotNull(readDuringHold);
                Assert.Equal("Initial", CueJson.Deserialize<AppSettings>(readDuringHold).UserDisplayName);

                storage.Write(CueJson.SerializeToUtf8Bytes(AppSettings.Default with { UserDisplayName = "Updated" }));
                Assert.True(hold.Stop());
            }

            // Brief exclusive lock: Read retries until release and returns the updated payload.
            using (var exclusiveHold = new SettingsFileHold(storage.SettingsPath, TimeSpan.FromMilliseconds(100), FileShare.None))
            {
                Assert.True(exclusiveHold.WaitUntilReady(TimeSpan.FromSeconds(5)));

                var readAfterExclusiveHold = storage.Read();
                Assert.NotNull(readAfterExclusiveHold);
                Assert.Equal("Updated", CueJson.Deserialize<AppSettings>(readAfterExclusiveHold).UserDisplayName);

                Assert.True(exclusiveHold.Stop());
            }

            Assert.Empty(Directory.GetFiles(dir, "*.tmp"));
        }
        finally
        {
            if (Directory.Exists(dir))
            {
                Directory.Delete(dir, recursive: true);
            }
        }
    }

    private sealed class FaultingSettingsStorage : ISettingsStorage
    {
        public byte[]? Data { get; set; }

        public bool HasNonDataValue { get; set; }

        public Exception? ReadException { get; set; }

        public Exception? WriteCorruptedBackupException { get; set; }

        public int WriteCount { get; private set; }

        public byte[]? Read()
        {
            if (ReadException is not null)
            {
                throw ReadException;
            }
            return Data;
        }

        public void Write(byte[] data)
        {
            WriteCount++;
            Data = data;
            HasNonDataValue = false;
        }

        public void WriteCorruptedBackup(byte[] data)
        {
            if (WriteCorruptedBackupException is not null)
            {
                throw WriteCorruptedBackupException;
            }
        }
    }

    private sealed class RecordingSettingsLog : ISettingsStoreLog
    {
        public List<string> Warnings { get; } = [];

        public List<string> Errors { get; } = [];

        public void LogWarning(string category, string message) => Warnings.Add($"[{category}] {message}");

        public void LogError(string category, string message) => Errors.Add($"[{category}] {message}");

        public void SetLLMTraceEnabled(bool enabled)
        {
        }
    }

    private sealed class SettingsFileHold : IDisposable
    {
        private readonly ManualResetEventSlim _ready = new();
        private readonly ManualResetEventSlim _cancel = new();
        private readonly Thread _thread;
        private bool _stopped;
        private bool _joined;
        private bool _disposed;

        public SettingsFileHold(string path, TimeSpan duration, FileShare share)
        {
            var handle = new FileStream(path, FileMode.Open, FileAccess.Read, share);
            _thread = new Thread(() =>
            {
                try
                {
                    _ready.Set();
                    _cancel.Wait(duration);
                }
                finally
                {
                    handle.Dispose();
                }
            })
            {
                IsBackground = true,
                Name = "Cue.VocabularyAndSettingsTests.SettingsFileHold",
            };

            try
            {
                _thread.Start();
            }
            catch
            {
                handle.Dispose();
                _ready.Dispose();
                _cancel.Dispose();
                throw;
            }
        }

        public bool WaitUntilReady(TimeSpan timeout) => _ready.Wait(timeout);

        public bool Stop()
        {
            if (_stopped)
            {
                return _joined;
            }

            _stopped = true;
            _cancel.Set();
            _joined = _thread.Join(TimeSpan.FromSeconds(5));
            return _joined;
        }

        public void Dispose()
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            if (Stop())
            {
                _ready.Dispose();
                _cancel.Dispose();
            }
        }
    }
}
