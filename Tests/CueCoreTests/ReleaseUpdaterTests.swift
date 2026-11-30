import Foundation
import Testing
@testable import CueCore

@Suite("ReleaseUpdater")
struct ReleaseUpdaterTests {

    // MARK: - SemanticVersion

    @Test("SemanticVersion parses standard, v-prefixed, two-part, and prerelease strings")
    func semanticVersionParsing() {
        let plain = SemanticVersion("1.0.0")
        #expect(plain == SemanticVersion(major: 1, minor: 0, patch: 0))
        #expect(plain?.isPrerelease == false)
        #expect(plain?.description == "1.0.0")

        let vPrefixed = SemanticVersion("v1.2.3")
        #expect(vPrefixed == SemanticVersion(major: 1, minor: 2, patch: 3))
        #expect(vPrefixed?.isPrerelease == false)
        #expect(vPrefixed?.description == "1.2.3")

        let upperV = SemanticVersion("  V2.10.4  ")
        #expect(upperV == SemanticVersion(major: 2, minor: 10, patch: 4))

        let twoPart = SemanticVersion("1.4")
        #expect(twoPart == SemanticVersion(major: 1, minor: 4, patch: 0))
        #expect(twoPart?.description == "1.4.0")

        let prerelease = SemanticVersion("1.2.3-beta.1")
        #expect(prerelease == SemanticVersion(major: 1, minor: 2, patch: 3, prerelease: "beta.1"))
        #expect(prerelease?.isPrerelease == true)
        #expect(prerelease?.description == "1.2.3-beta.1")

        let withBuildMeta = SemanticVersion("v1.2.3-rc.2+20261130")
        #expect(withBuildMeta == SemanticVersion(major: 1, minor: 2, patch: 3, prerelease: "rc.2"))
        #expect(withBuildMeta?.isPrerelease == true)

        // Invalid strings
        #expect(SemanticVersion("") == nil)
        #expect(SemanticVersion("v") == nil)
        #expect(SemanticVersion("1") == nil)
        #expect(SemanticVersion("1.2.3.4") == nil)
        #expect(SemanticVersion("1.2.x") == nil)
        #expect(SemanticVersion("-1.0.0") == nil)
        #expect(SemanticVersion("1.2.3-") == nil)
        #expect(SemanticVersion("1.2.3+") == nil)
        #expect(SemanticVersion("1.2.3-beta..1") == nil)
        #expect(SemanticVersion("not-a-version") == nil)
    }

    @Test("SemanticVersion compares major, minor, patch, and prerelease precedence accurately")
    func semanticVersionComparison() throws {
        let v100 = try #require(SemanticVersion("1.0.0"))
        let v101 = try #require(SemanticVersion("1.0.1"))
        let v110 = try #require(SemanticVersion("1.1.0"))
        let v1100 = try #require(SemanticVersion("1.10.0"))
        let v200 = try #require(SemanticVersion("2.0.0"))

        #expect(v100 < v101)
        #expect(v101 < v110)
        #expect(v110 < v1100)
        #expect(v1100 < v200)
        #expect(!(v100 < v100))

        // Prerelease precedence (SemVer 2.0.0)
        let alpha = try #require(SemanticVersion("1.2.3-alpha"))
        let alpha1 = try #require(SemanticVersion("1.2.3-alpha.1"))
        let alphaBeta = try #require(SemanticVersion("1.2.3-alpha.beta"))
        let beta = try #require(SemanticVersion("1.2.3-beta"))
        let beta2 = try #require(SemanticVersion("1.2.3-beta.2"))
        let beta11 = try #require(SemanticVersion("1.2.3-beta.11"))
        let rc1 = try #require(SemanticVersion("1.2.3-rc.1"))
        let stable = try #require(SemanticVersion("1.2.3"))

        #expect(alpha < alpha1)
        #expect(alpha1 < alphaBeta)
        #expect(alphaBeta < beta)
        #expect(beta < beta2)
        #expect(beta2 < beta11)
        #expect(beta11 < rc1)
        #expect(rc1 < stable)
        #expect(!(stable < rc1))
    }

    // MARK: - parseRelease

    @Test("parseRelease selects Cue-*-macOS.zip and SHA256SUMS.txt from multi-asset payload")
    func parseReleaseSelectsPreferredAssets() throws {
        let json = """
        {
          "tag_name": "v1.3.0",
          "name": "Cue 1.3.0",
          "body": "Faster transcription and auto-updates.",
          "html_url": "https://github.com/maccman/cue/releases/tag/v1.3.0",
          "draft": false,
          "prerelease": false,
          "published_at": "2026-11-30T12:00:00Z",
          "assets": [
            {
              "name": "Cue-source-backup.zip",
              "browser_download_url": "https://github.com/maccman/cue/releases/download/v1.3.0/Cue-source-backup.zip"
            },
            {
              "name": "Cue-1.3.0-macOS.zip",
              "browser_download_url": "https://github.com/maccman/cue/releases/download/v1.3.0/Cue-1.3.0-macOS.zip"
            },
            {
              "name": "SHA256SUMS.txt",
              "browser_download_url": "https://github.com/maccman/cue/releases/download/v1.3.0/SHA256SUMS.txt"
            }
          ]
        }
        """

        let release = try ReleaseUpdater.parseRelease(from: Data(json.utf8))
        #expect(release.tagName == "v1.3.0")
        #expect(release.version == SemanticVersion(major: 1, minor: 3, patch: 0))
        #expect(release.title == "Cue 1.3.0")
        #expect(release.releaseNotes == "Faster transcription and auto-updates.")
        #expect(release.htmlURL.absoluteString == "https://github.com/maccman/cue/releases/tag/v1.3.0")
        #expect(release.zipAssetName == "Cue-1.3.0-macOS.zip")
        #expect(release.zipAssetURL.absoluteString == "https://github.com/maccman/cue/releases/download/v1.3.0/Cue-1.3.0-macOS.zip")
        #expect(release.checksumAssetURL?.absoluteString == "https://github.com/maccman/cue/releases/download/v1.3.0/SHA256SUMS.txt")
        #expect(release.publishedAt != nil)
    }

    @Test("parseRelease falls back to generic .zip asset and handles missing SHA256SUMS.txt")
    func parseReleaseFallbackZipAsset() throws {
        let json = """
        {
          "tag_name": "v1.1.0",
          "name": "",
          "body": null,
          "html_url": "https://github.com/maccman/cue/releases/tag/v1.1.0",
          "draft": false,
          "prerelease": false,
          "assets": [
            {
              "name": "Cue.dmg",
              "browser_download_url": "https://github.com/maccman/cue/releases/download/v1.1.0/Cue.dmg"
            },
            {
              "name": "Cue-universal.zip",
              "browser_download_url": "https://release-assets.githubusercontent.com/files/Cue-universal.zip"
            }
          ]
        }
        """

        let release = try ReleaseUpdater.parseRelease(from: Data(json.utf8))
        #expect(release.title == "v1.1.0")
        #expect(release.releaseNotes == "")
        #expect(release.zipAssetName == "Cue-universal.zip")
        #expect(release.checksumAssetURL == nil)
    }

    @Test("parseRelease ignores drafts, prereleases, and prerelease version tags")
    func parseReleaseFiltersDraftsAndPrereleases() {
        let draftJSON = """
        {
          "tag_name": "v2.0.0",
          "html_url": "https://github.com/maccman/cue/releases/tag/v2.0.0",
          "draft": true,
          "prerelease": false,
          "assets": [
            {
              "name": "Cue-2.0.0-macOS.zip",
              "browser_download_url": "https://github.com/maccman/cue/releases/download/v2.0.0/Cue-2.0.0-macOS.zip"
            }
          ]
        }
        """
        #expect(throws: ReleaseUpdaterError.draftOrPrereleaseIgnored) {
            _ = try ReleaseUpdater.parseRelease(from: Data(draftJSON.utf8))
        }

        let prereleaseFlagJSON = """
        {
          "tag_name": "v2.0.0",
          "html_url": "https://github.com/maccman/cue/releases/tag/v2.0.0",
          "draft": false,
          "prerelease": true,
          "assets": [
            {
              "name": "Cue-2.0.0-macOS.zip",
              "browser_download_url": "https://github.com/maccman/cue/releases/download/v2.0.0/Cue-2.0.0-macOS.zip"
            }
          ]
        }
        """
        #expect(throws: ReleaseUpdaterError.draftOrPrereleaseIgnored) {
            _ = try ReleaseUpdater.parseRelease(from: Data(prereleaseFlagJSON.utf8))
        }

        let prereleaseTagJSON = """
        {
          "tag_name": "v2.0.0-beta.1",
          "html_url": "https://github.com/maccman/cue/releases/tag/v2.0.0-beta.1",
          "draft": false,
          "prerelease": false,
          "assets": [
            {
              "name": "Cue-2.0.0-beta.1-macOS.zip",
              "browser_download_url": "https://github.com/maccman/cue/releases/download/v2.0.0-beta.1/Cue-2.0.0-beta.1-macOS.zip"
            }
          ]
        }
        """
        #expect(throws: ReleaseUpdaterError.draftOrPrereleaseIgnored) {
            _ = try ReleaseUpdater.parseRelease(from: Data(prereleaseTagJSON.utf8))
        }
    }

    @Test("parseRelease rejects missing zip asset and untrusted asset URLs")
    func parseReleaseValidationErrors() {
        let missingZipJSON = """
        {
          "tag_name": "v1.4.0",
          "html_url": "https://github.com/maccman/cue/releases/tag/v1.4.0",
          "draft": false,
          "prerelease": false,
          "assets": [
            {
              "name": "SHA256SUMS.txt",
              "browser_download_url": "https://github.com/maccman/cue/releases/download/v1.4.0/SHA256SUMS.txt"
            }
          ]
        }
        """
        #expect(throws: ReleaseUpdaterError.missingZipAsset) {
            _ = try ReleaseUpdater.parseRelease(from: Data(missingZipJSON.utf8))
        }

        let untrustedZipJSON = """
        {
          "tag_name": "v1.4.0",
          "html_url": "https://github.com/maccman/cue/releases/tag/v1.4.0",
          "draft": false,
          "prerelease": false,
          "assets": [
            {
              "name": "Cue-1.4.0-macOS.zip",
              "browser_download_url": "https://downloads.untrusted.example/Cue-1.4.0-macOS.zip"
            }
          ]
        }
        """
        #expect(throws: ReleaseUpdaterError.untrustedDownloadURL("https://downloads.untrusted.example/Cue-1.4.0-macOS.zip")) {
            _ = try ReleaseUpdater.parseRelease(from: Data(untrustedZipJSON.utf8))
        }

        let httpChecksumJSON = """
        {
          "tag_name": "v1.4.0",
          "html_url": "https://github.com/maccman/cue/releases/tag/v1.4.0",
          "draft": false,
          "prerelease": false,
          "assets": [
            {
              "name": "Cue-1.4.0-macOS.zip",
              "browser_download_url": "https://github.com/maccman/cue/releases/download/v1.4.0/Cue-1.4.0-macOS.zip"
            },
            {
              "name": "SHA256SUMS.txt",
              "browser_download_url": "http://github.com/maccman/cue/releases/download/v1.4.0/SHA256SUMS.txt"
            }
          ]
        }
        """
        #expect(throws: ReleaseUpdaterError.untrustedDownloadURL("http://github.com/maccman/cue/releases/download/v1.4.0/SHA256SUMS.txt")) {
            _ = try ReleaseUpdater.parseRelease(from: Data(httpChecksumJSON.utf8))
        }
    }

    // MARK: - Trusted URL Validation

    @Test("isTrustedDownloadURL allows trusted HTTPS GitHub hosts and blocks HTTP or untrusted domains")
    func trustedDownloadURLValidation() throws {
        let allowed = [
            "https://github.com/maccman/cue/releases/download/v1.0.0/Cue-1.0.0-macOS.zip",
            "https://GITHUB.COM/maccman/cue/releases/tag/v1.0.0",
            "https://objects.githubusercontent.com/github-production-release-asset/12345/Cue.zip",
            "https://release-assets.githubusercontent.com/github-production-release-asset/12345/Cue.zip",
            "https://codeload.github.com/maccman/cue/zip/refs/tags/v1.0.0",
            "https://github.com:443/maccman/cue/releases/download/v1.0.0/Cue.zip"
        ]
        for raw in allowed {
            let url = try #require(URL(string: raw))
            #expect(ReleaseUpdater.isTrustedDownloadURL(url) == true, "Expected trusted URL: \(raw)")
        }

        let blocked = [
            "http://github.com/maccman/cue/releases/download/v1.0.0/Cue-1.0.0-macOS.zip",
            "http://objects.githubusercontent.com/Cue.zip",
            "https://evil.example.com/Cue.zip",
            "https://github.com.evil.example/Cue.zip",
            "https://notgithub.com/Cue.zip",
            "https://api.github.com/repos/maccman/cue/releases/latest",
            "https://user@github.com/maccman/cue/releases/download/v1.0.0/Cue.zip",
            "https://github.com:8443/maccman/cue/releases/download/v1.0.0/Cue.zip",
            "file:///Applications/Cue.app",
            "ftp://github.com/Cue.zip"
        ]
        for raw in blocked {
            let url = try #require(URL(string: raw))
            #expect(ReleaseUpdater.isTrustedDownloadURL(url) == false, "Expected blocked URL: \(raw)")
        }
    }

    // MARK: - SHA-256 Parsing & Hashing

    @Test("parseSHA256Checksums parses GNU, binary, BSD, and normalized filename formats")
    func parseSHA256ChecksumsFormats() {
        let digestA = String(repeating: "a", count: 64)
        let digestB = String(repeating: "B", count: 64)
        let digestC = "0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef"

        let text = """
        # Release checksums
        \(digestA)  Cue-1.2.0-macOS.zip
        \(digestB) *./Cue-1.2.0-arm64.zip
        SHA256 (Cue-1.2.0-universal.zip) = \(digestC)
        not-a-valid-hash  ignored.zip
        zzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzz  nonhex.zip
        """

        let parsed = ReleaseUpdater.parseSHA256Checksums(text)
        #expect(parsed.count == 3)
        #expect(parsed["Cue-1.2.0-macOS.zip"] == digestA)
        #expect(parsed["Cue-1.2.0-arm64.zip"] == digestB.lowercased())
        #expect(parsed["Cue-1.2.0-universal.zip"] == digestC)
        #expect(parsed["ignored.zip"] == nil)
        #expect(parsed["nonhex.zip"] == nil)
    }

    @Test("sha256Hex computes exact SHA-256 digests for files on disk")
    func sha256HexFileDigest() throws {
        let tempDir = FileManager.default.temporaryDirectory
            .appendingPathComponent("CueUpdaterHashTests-\(UUID().uuidString)", isDirectory: true)
        try FileManager.default.createDirectory(at: tempDir, withIntermediateDirectories: true)
        defer { try? FileManager.default.removeItem(at: tempDir) }

        let emptyFile = tempDir.appendingPathComponent("empty.bin")
        try Data().write(to: emptyFile)
        #expect(try ReleaseUpdater.sha256Hex(of: emptyFile) == "e3b0c44298fc1c149afbf4c8996fb92427ae41e4649b934ca495991b7852b855")

        let abcFile = tempDir.appendingPathComponent("abc.txt")
        try Data("abc".utf8).write(to: abcFile)
        #expect(try ReleaseUpdater.sha256Hex(of: abcFile) == "ba7816bf8f01cfea414140de5dae2223b00361a396177a9cb410ff61f20015ad")
    }

    // MARK: - Codesign & Bundle Helpers

    @Test("parseTeamIdentifier extracts Developer ID TeamIdentifier and ignores unsigned builds")
    func parseTeamIdentifierBehavior() {
        let signedOutput = """
        Executable=/Applications/Cue.app/Contents/MacOS/Cue
        Identifier=com.cueapp.Cue
        Format=app bundle with Mach-O universal (arm64 x86_64)
        TeamIdentifier=ABCDE12345
        Signature size=9021
        """
        #expect(ReleaseUpdater.parseTeamIdentifier(from: signedOutput) == "ABCDE12345")

        let adHocOutput = """
        Executable=/Applications/Cue.app/Contents/MacOS/Cue
        Identifier=com.cueapp.Cue
        TeamIdentifier=not set
        """
        #expect(ReleaseUpdater.parseTeamIdentifier(from: adHocOutput) == nil)
        #expect(ReleaseUpdater.parseTeamIdentifier(from: "Identifier=com.cueapp.Cue") == nil)
    }

    @Test("canReplaceAppBundle verifies writable .app bundles and rejects non-app or translocated paths")
    func canReplaceAppBundleChecks() throws {
        let tempDir = FileManager.default.temporaryDirectory
            .appendingPathComponent("CueBundleCheck-\(UUID().uuidString)", isDirectory: true)
        try FileManager.default.createDirectory(at: tempDir, withIntermediateDirectories: true)
        defer { try? FileManager.default.removeItem(at: tempDir) }

        let fakeApp = tempDir.appendingPathComponent("Cue.app", isDirectory: true)
        try FileManager.default.createDirectory(at: fakeApp, withIntermediateDirectories: true)
        #expect(ReleaseUpdater.canReplaceAppBundle(at: fakeApp) == true)

        let plainBinary = tempDir.appendingPathComponent("Cue")
        try Data().write(to: plainBinary)
        #expect(ReleaseUpdater.canReplaceAppBundle(at: plainBinary) == false)

        let translocated = URL(fileURLWithPath: "/private/var/folders/xx/AppTranslocation/1234/d/Cue.app")
        #expect(ReleaseUpdater.canReplaceAppBundle(at: translocated) == false)
    }

    // MARK: - ReleaseUpdater checkForUpdates Behavior

    @Test("checkForUpdates handles 404 and offline errors quietly in background and visibly when user-initiated")
    @MainActor
    func checkForUpdatesErrorHandling() async throws {
        let apiURL = try #require(URL(string: "https://api.github.com/repos/maccman/cue/releases/latest"))

        // 404 response
        let updater404 = ReleaseUpdater(
            repository: "maccman/cue",
            currentVersion: "1.0.0",
            dataFetcher: { request in
                #expect(request.url == apiURL)
                #expect(request.value(forHTTPHeaderField: "Accept") == "application/vnd.github+json")
                #expect(request.value(forHTTPHeaderField: "User-Agent") == "Cue/1.0.0")
                let response = HTTPURLResponse(url: apiURL, statusCode: 404, httpVersion: nil, headerFields: nil)!
                return (Data(), response)
            }
        )

        await updater404.checkForUpdates(userInitiated: false)
        #expect(updater404.state == .idle)

        await updater404.checkForUpdates(userInitiated: true)
        #expect(updater404.state == .failed("No published releases found yet."))

        // Offline URLError
        let offlineUpdater = ReleaseUpdater(
            repository: "maccman/cue",
            currentVersion: "1.0.0",
            dataFetcher: { _ in
                throw URLError(.notConnectedToInternet)
            }
        )

        await offlineUpdater.checkForUpdates(userInitiated: false)
        #expect(offlineUpdater.state == .idle)

        await offlineUpdater.checkForUpdates(userInitiated: true)
        if case .failed(let message) = offlineUpdater.state {
            #expect(message.lowercased().contains("offline"))
        } else {
            Issue.record("Expected .failed state on user-initiated offline check, got \(offlineUpdater.state)")
        }
    }

    @Test("checkForUpdates detects newer releases and reports up-to-date when on current version")
    @MainActor
    func checkForUpdatesVersionComparison() async throws {
        let apiURL = try #require(URL(string: "https://api.github.com/repos/maccman/cue/releases/latest"))
        let releaseJSON = """
        {
          "tag_name": "v1.2.0",
          "name": "Cue v1.2.0",
          "body": "Bug fixes and improvements.",
          "html_url": "https://github.com/maccman/cue/releases/tag/v1.2.0",
          "draft": false,
          "prerelease": false,
          "assets": [
            {
              "name": "Cue-1.2.0-macOS.zip",
              "browser_download_url": "https://github.com/maccman/cue/releases/download/v1.2.0/Cue-1.2.0-macOS.zip"
            }
          ]
        }
        """
        let payload = Data(releaseJSON.utf8)

        let olderClient = ReleaseUpdater(
            repository: "maccman/cue",
            currentVersion: "1.0.0",
            dataFetcher: { _ in
                let response = HTTPURLResponse(url: apiURL, statusCode: 200, httpVersion: nil, headerFields: nil)!
                return (payload, response)
            }
        )

        await olderClient.checkForUpdates(userInitiated: false)
        if case .available(let info) = olderClient.state {
            #expect(info.version == SemanticVersion(major: 1, minor: 2, patch: 0))
            #expect(olderClient.availableRelease == info)
        } else {
            Issue.record("Expected .available state, got \(olderClient.state)")
        }

        let currentClient = ReleaseUpdater(
            repository: "maccman/cue",
            currentVersion: "1.2.0",
            dataFetcher: { _ in
                let response = HTTPURLResponse(url: apiURL, statusCode: 200, httpVersion: nil, headerFields: nil)!
                return (payload, response)
            }
        )

        await currentClient.checkForUpdates(userInitiated: true)
        #expect(currentClient.state == .upToDate(current: "1.2.0"))
        #expect(currentClient.availableRelease == nil)
    }

    // MARK: - AppSettings Backwards Compatibility

    @Test("AppSettings decodes legacy JSON missing autoCheckForUpdates with default true and round-trips false")
    func appSettingsAutoCheckForUpdatesBackwardsCompatibility() throws {
        #expect(AppSettings.default.autoCheckForUpdates == true)

        let legacyJSON = """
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
        """

        let decoded = try JSONDecoder().decode(AppSettings.self, from: Data(legacyJSON.utf8))
        #expect(decoded.autoCheckForUpdates == true)

        var disabled = decoded
        disabled.autoCheckForUpdates = false
        let encoded = try JSONEncoder().encode(disabled)
        let roundTripped = try JSONDecoder().decode(AppSettings.self, from: encoded)
        #expect(roundTripped.autoCheckForUpdates == false)
    }
}
