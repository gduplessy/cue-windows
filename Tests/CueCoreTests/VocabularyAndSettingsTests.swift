import Foundation
import Testing
@testable import CueCore

@Suite("Vocabulary & SettingsStore")
struct VocabularyAndSettingsTests {

    @Test("AppSettings decodes legacy saved JSON missing useOnDeviceExtractor gracefully")
    func appSettingsBackwardsCompatibility() throws {
        let legacyJSON = """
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
        """
        let decoded = try JSONDecoder().decode(AppSettings.self, from: Data(legacyJSON.utf8))
        #expect(decoded.useOnDeviceExtractor == true)
        #expect(decoded.customVocabulary == "")
        #expect(decoded.settingsVersion == 1)
        #expect(decoded.researchInstructions == "Custom prompt")
        #expect(decoded.postCallSyncPrompt == "Custom sync")

        // Migration upgrades slow v1 defaults while strictly preserving custom prompts
        let (migrated, didMigrate) = SettingsStore.migrateIfNeeded(decoded)
        #expect(didMigrate == true)
        #expect(migrated.settingsVersion == AppSettings.currentSettingsVersion)
        #expect(migrated.claudeFastModel == "claude-haiku-4-5")
        #expect(migrated.coachIntervalSeconds == 3)
        #expect(migrated.preemptIntervalSeconds == 45)
        #expect(migrated.researchInstructions == "Custom prompt")
        #expect(migrated.postCallSyncPrompt == "Custom sync")
    }

    @Test("VocabularyHelper parses, deduplicates preserving first casing, caps limits, extracts dossier entities, and merges cleanly")
    func vocabularyHelperBehavior() {
        let parsed = VocabularyHelper.parse("  Acme Corp , acme corp\nPriya   Nair,\n,SOC 2, soc 2, Kestrel Bio ")
        #expect(parsed == ["Acme Corp", "Priya Nair", "SOC 2", "Kestrel Bio"])

        // Limit cap behavior
        let manyTerms = (1...120).map { "Term\($0)" }.joined(separator: ", ")
        #expect(VocabularyHelper.parse(manyTerms).count == VocabularyHelper.defaultLimit)
        #expect(VocabularyHelper.parse(manyTerms, limit: 3) == ["Term1", "Term2", "Term3"])
        #expect(VocabularyHelper.parse(manyTerms, limit: 0).isEmpty)

        // Dossier extraction filters generic roles, emails, and filler meeting words
        #expect(VocabularyHelper.extractTerms(from: nil).isEmpty)
        let dossier = CallDossier(
            meetingTitle: "Weekly Sync: Northwind / Kestrel Bio Q4 Review",
            attendees: [
                "Priya Nair (VP Product, Acme Corp) <priya@acme.example>",
                "Jordan Rivera - CEO at Northwind",
                "Guest",
                "You"
            ]
        )
        let extracted = VocabularyHelper.extractTerms(from: dossier)
        #expect(extracted.contains("Priya Nair"))
        #expect(extracted.contains("Acme Corp"))
        #expect(extracted.contains("Jordan Rivera"))
        #expect(extracted.contains("Northwind"))
        #expect(extracted.contains("Kestrel Bio"))
        #expect(!extracted.contains("VP Product"))
        #expect(!extracted.contains("CEO"))
        #expect(!extracted.contains("Guest"))
        #expect(!extracted.contains("You"))
        #expect(!extracted.contains { $0.contains("@") })

        // Merge prioritizes user terms & preserves user casing over dossier duplicates
        let merged = VocabularyHelper.mergeVocabulary(
            custom: "ACME CORP, ARR",
            dossier: dossier,
            limit: 5
        )
        #expect(merged.count == 5)
        #expect(merged[0] == "ACME CORP")
        #expect(merged[1] == "ARR")
        #expect(merged.filter { $0.lowercased() == "acme corp" }.count == 1)
        #expect(merged.contains("Priya Nair"))

        // AppSettings convenience helpers
        var settings = AppSettings.default
        settings.customVocabulary = "ACME CORP\nEBITDA"
        #expect(settings.parsedVocabularyTerms() == ["ACME CORP", "EBITDA"])
        let settingsMerged = settings.mergedVocabularyTerms(dossier: dossier)
        #expect(settingsMerged.first == "ACME CORP")
        #expect(settingsMerged.contains("EBITDA"))
        #expect(settingsMerged.contains("Northwind"))
    }

    @Test("SettingsStore recovers from corrupted JSON by backing up raw bytes, flagging recovery, and persisting clean defaults")
    @MainActor
    func settingsStoreCorruptedJSONRecovery() {
        let suiteName = "com.cueapp.tests.corrupted.\(UUID().uuidString)"
        let defaults = UserDefaults(suiteName: suiteName)!
        defer { defaults.removePersistentDomain(forName: suiteName) }

        let corruptedPayload = Data("{ \"backendChoice\": 12345, broken-json".utf8)
        defaults.set(corruptedPayload, forKey: SettingsStore.storageKey)

        let store = SettingsStore(userDefaults: defaults)
        #expect(store.didRecoverFromCorruption == true)
        #expect(store.settings == .default)
        #expect(defaults.data(forKey: SettingsStore.corruptedBackupKey) == corruptedPayload)

        // Persisted clean defaults ensure subsequent launches do not loop in corruption recovery
        let reloaded = SettingsStore(userDefaults: defaults)
        #expect(reloaded.didRecoverFromCorruption == false)
        #expect(reloaded.settings == .default)
    }

    @Test("SettingsStore recovers from unexpected non-Data storage value and persists normal updates")
    @MainActor
    func settingsStoreNonDataRecoveryAndRoundTrip() {
        let suiteName = "com.cueapp.tests.nondata.\(UUID().uuidString)"
        let defaults = UserDefaults(suiteName: suiteName)!
        defer { defaults.removePersistentDomain(forName: suiteName) }

        defaults.set("not-a-data-blob", forKey: SettingsStore.storageKey)

        let recovered = SettingsStore(userDefaults: defaults)
        #expect(recovered.didRecoverFromCorruption == true)
        #expect(recovered.settings == .default)

        recovered.settings.userDisplayName = "Morgan"
        recovered.settings.customVocabulary = "Northwind, Kestrel Bio"
        recovered.settings.logLLMPrompts = true

        let reloaded = SettingsStore(userDefaults: defaults)
        #expect(reloaded.didRecoverFromCorruption == false)
        #expect(reloaded.settings.userDisplayName == "Morgan")
        #expect(reloaded.settings.customVocabulary == "Northwind, Kestrel Bio")
        #expect(reloaded.settings.logLLMPrompts == true)
    }

    @Test("AppSettings defaults logLLMPrompts to false when decoding legacy JSON")
    func appSettingsLegacyLogLLMPromptsDefault() throws {
        let legacyJSON = """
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
        """
        let decoded = try JSONDecoder().decode(AppSettings.self, from: Data(legacyJSON.utf8))
        #expect(decoded.logLLMPrompts == false)
    }
}
