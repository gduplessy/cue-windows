import AppKit
import CryptoKit
import Foundation
import Observation

// MARK: - SemanticVersion

/// Lightweight SemVer 2.0 parser and comparator supporting `"1.0.0"`, `"v1.2.3"`,
/// `"1.2"`, and prerelease identifiers such as `"1.2.3-beta.1"`.
public struct SemanticVersion: Sendable, Equatable, Hashable, Comparable, CustomStringConvertible {
    public let major: Int
    public let minor: Int
    public let patch: Int
    public let prerelease: String?

    public var isPrerelease: Bool {
        prerelease != nil
    }

    public init(major: Int, minor: Int, patch: Int, prerelease: String? = nil) {
        self.major = max(0, major)
        self.minor = max(0, minor)
        self.patch = max(0, patch)
        if let prerelease {
            let trimmed = prerelease.trimmingCharacters(in: .whitespacesAndNewlines)
            self.prerelease = trimmed.isEmpty ? nil : trimmed
        } else {
            self.prerelease = nil
        }
    }

    public init?(_ rawString: String) {
        var value = rawString.trimmingCharacters(in: .whitespacesAndNewlines)
        guard !value.isEmpty else { return nil }

        if value.hasPrefix("v") || value.hasPrefix("V") {
            value.removeFirst()
        }
        guard !value.isEmpty else { return nil }

        // Strip optional build metadata ("+...")
        if let plusIndex = value.firstIndex(of: "+") {
            let buildMeta = value[value.index(after: plusIndex)...]
            guard !buildMeta.isEmpty else { return nil }
            value = String(value[..<plusIndex])
        }

        // Split optional prerelease ("-...")
        let coreString: String
        let prereleaseString: String?
        if let dashIndex = value.firstIndex(of: "-") {
            coreString = String(value[..<dashIndex])
            let pre = String(value[value.index(after: dashIndex)...])
            guard !pre.isEmpty else { return nil }
            let preIdentifiers = pre.split(separator: ".", omittingEmptySubsequences: false)
            guard !preIdentifiers.isEmpty, preIdentifiers.allSatisfy({ part in
                !part.isEmpty && part.allSatisfy { ch in
                    ch.isASCII && (ch.isLetter || ch.isNumber || ch == "-")
                }
            }) else {
                return nil
            }
            prereleaseString = pre
        } else {
            coreString = value
            prereleaseString = nil
        }

        let coreParts = coreString.split(separator: ".", omittingEmptySubsequences: false)
        guard coreParts.count == 2 || coreParts.count == 3 else { return nil }

        var numbers: [Int] = []
        numbers.reserveCapacity(3)
        for part in coreParts {
            guard !part.isEmpty, part.allSatisfy({ $0.isASCII && $0.isNumber }), let num = Int(part), num >= 0 else {
                return nil
            }
            numbers.append(num)
        }

        self.major = numbers[0]
        self.minor = numbers[1]
        self.patch = numbers.count == 3 ? numbers[2] : 0
        self.prerelease = prereleaseString
    }

    public var description: String {
        if let prerelease {
            return "\(major).\(minor).\(patch)-\(prerelease)"
        }
        return "\(major).\(minor).\(patch)"
    }

    public static func < (lhs: SemanticVersion, rhs: SemanticVersion) -> Bool {
        if lhs.major != rhs.major { return lhs.major < rhs.major }
        if lhs.minor != rhs.minor { return lhs.minor < rhs.minor }
        if lhs.patch != rhs.patch { return lhs.patch < rhs.patch }

        switch (lhs.prerelease, rhs.prerelease) {
        case (nil, nil):
            return false
        case (.some, nil):
            return true
        case (nil, .some):
            return false
        case let (.some(lPre), .some(rPre)):
            let lParts = lPre.split(separator: ".")
            let rParts = rPre.split(separator: ".")
            for (lPart, rPart) in zip(lParts, rParts) {
                if lPart == rPart { continue }
                let lNum = Int(lPart)
                let rNum = Int(rPart)
                switch (lNum, rNum) {
                case let (.some(a), .some(b)):
                    return a < b
                case (.some, nil):
                    return true
                case (nil, .some):
                    return false
                case (nil, nil):
                    return String(lPart) < String(rPart)
                }
            }
            return lParts.count < rParts.count
        }
    }
}

// MARK: - Models & Errors

/// Parsed metadata for a published GitHub Release suitable for macOS auto-updating.
public struct GitHubReleaseInfo: Sendable, Equatable {
    public let tagName: String
    public let version: SemanticVersion
    public let title: String
    public let releaseNotes: String
    public let htmlURL: URL
    public let zipAssetURL: URL
    public let zipAssetName: String
    public let checksumAssetURL: URL?
    public let publishedAt: Date?

    public init(
        tagName: String,
        version: SemanticVersion,
        title: String,
        releaseNotes: String,
        htmlURL: URL,
        zipAssetURL: URL,
        zipAssetName: String,
        checksumAssetURL: URL? = nil,
        publishedAt: Date? = nil
    ) {
        self.tagName = tagName
        self.version = version
        self.title = title
        self.releaseNotes = releaseNotes
        self.htmlURL = htmlURL
        self.zipAssetURL = zipAssetURL
        self.zipAssetName = zipAssetName
        self.checksumAssetURL = checksumAssetURL
        self.publishedAt = publishedAt
    }
}

/// Lifecycle state of the GitHub Releases updater.
public enum UpdateState: Sendable, Equatable {
    case idle
    case checking
    case upToDate(current: String)
    case available(GitHubReleaseInfo)
    case downloading(progress: Double)
    case installing
    case failed(String)
}

/// Structured errors thrown during release parsing, verification, and installation.
public enum ReleaseUpdaterError: LocalizedError, Sendable, Equatable {
    case invalidRepository(String)
    case invalidResponse(statusCode: Int?)
    case noPublishedRelease
    case draftOrPrereleaseIgnored
    case invalidVersionTag(String)
    case missingZipAsset
    case untrustedDownloadURL(String)
    case checksumEntryMissing(String)
    case checksumMismatch(expected: String, actual: String)
    case extractionFailed(String)
    case appBundleNotFoundInArchive
    case codeSignatureInvalid(String)
    case teamIdentifierMismatch(expected: String, actual: String)
    case installFailed(String)

    public var errorDescription: String? {
        switch self {
        case .invalidRepository(let repo):
            return "Invalid update repository configuration: \(repo)"
        case .invalidResponse(let statusCode):
            if let statusCode {
                return "Update server returned HTTP \(statusCode)."
            }
            return "Update server returned an invalid response."
        case .noPublishedRelease:
            return "No published releases found yet."
        case .draftOrPrereleaseIgnored:
            return "Draft and prerelease builds are ignored."
        case .invalidVersionTag(let tag):
            return "Release tag '\(tag)' is not a valid semantic version."
        case .missingZipAsset:
            return "Release does not contain a downloadable macOS .zip archive."
        case .untrustedDownloadURL(let urlString):
            return "Blocked untrusted download URL: \(urlString)"
        case .checksumEntryMissing(let filename):
            return "SHA256SUMS.txt does not contain an entry for \(filename)."
        case .checksumMismatch:
            return "Downloaded archive failed SHA-256 checksum verification."
        case .extractionFailed(let detail):
            return "Failed to unpack update archive: \(detail)"
        case .appBundleNotFoundInArchive:
            return "Cue.app was not found inside the downloaded archive."
        case .codeSignatureInvalid(let detail):
            return "Update failed code signature verification: \(detail)"
        case .teamIdentifierMismatch(let expected, let actual):
            return "Update signing team (\(actual)) does not match the installed app (\(expected))."
        case .installFailed(let detail):
            return "Failed to install update: \(detail)"
        }
    }
}

// MARK: - ReleaseUpdater

/// Pure-Swift GitHub Releases auto-updater with SHA-256 checksum verification,
/// strict `codesign` & TeamIdentifier pinning, and atomic `.app` bundle replacement.
@MainActor
@Observable
public final class ReleaseUpdater {
    nonisolated public static let defaultRepository = "maccman/cue"

    nonisolated public static let trustedDownloadHosts: Set<String> = [
        "github.com",
        "objects.githubusercontent.com",
        "release-assets.githubusercontent.com",
        "codeload.github.com"
    ]

    public let repository: String
    public let currentVersion: String

    public private(set) var state: UpdateState = .idle
    public private(set) var lastCheckedAt: Date?
    public private(set) var statusMessage: String?

    @ObservationIgnored public var onStateChanged: ((UpdateState) -> Void)?

    @ObservationIgnored private let urlSession: URLSession
    @ObservationIgnored private let dataFetcher: (@Sendable (URLRequest) async throws -> (Data, URLResponse))?
    @ObservationIgnored private let fileDownloader: (@Sendable (URLRequest, @escaping @Sendable (Double) -> Void) async throws -> (URL, URLResponse))?
    @ObservationIgnored private let appBundleURLProvider: @Sendable () -> URL

    public var availableRelease: GitHubReleaseInfo? {
        if case .available(let release) = state {
            return release
        }
        return nil
    }

    public var isBusy: Bool {
        switch state {
        case .checking, .downloading, .installing:
            return true
        case .idle, .upToDate, .available, .failed:
            return false
        }
    }

    public init(
        repository: String = ReleaseUpdater.defaultRepository,
        currentVersion: String? = nil,
        urlSession: URLSession = .shared,
        dataFetcher: (@Sendable (URLRequest) async throws -> (Data, URLResponse))? = nil,
        fileDownloader: (@Sendable (URLRequest, @escaping @Sendable (Double) -> Void) async throws -> (URL, URLResponse))? = nil,
        appBundleURLProvider: @escaping @Sendable () -> URL = { Bundle.main.bundleURL }
    ) {
        self.repository = repository
        let resolvedVersion: String
        if let explicit = currentVersion?.trimmingCharacters(in: .whitespacesAndNewlines), !explicit.isEmpty {
            resolvedVersion = explicit
        } else if let bundleVersion = (Bundle.main.object(forInfoDictionaryKey: "CFBundleShortVersionString") as? String)?
            .trimmingCharacters(in: .whitespacesAndNewlines),
            !bundleVersion.isEmpty {
            resolvedVersion = bundleVersion
        } else {
            resolvedVersion = "1.0.0"
        }
        self.currentVersion = resolvedVersion
        self.urlSession = urlSession
        self.dataFetcher = dataFetcher
        self.fileDownloader = fileDownloader
        self.appBundleURLProvider = appBundleURLProvider
    }

    // MARK: - Update Checking

    /// Checks GitHub Releases for a newer stable release.
    /// When `userInitiated` is `false`, 404s and offline/transient errors fail silently back to `.idle`.
    public func checkForUpdates(userInitiated: Bool) async {
        guard !isBusy else { return }
        statusMessage = nil

        guard let endpointURL = Self.latestReleaseEndpoint(for: repository) else {
            if userInitiated {
                setState(.failed(ReleaseUpdaterError.invalidRepository(repository).localizedDescription))
            } else {
                setState(.idle)
            }
            return
        }

        setState(.checking)

        var request = URLRequest(url: endpointURL)
        request.httpMethod = "GET"
        request.cachePolicy = .reloadIgnoringLocalCacheData
        request.timeoutInterval = 15
        request.setValue("application/vnd.github+json", forHTTPHeaderField: "Accept")
        request.setValue("2022-11-28", forHTTPHeaderField: "X-GitHub-Api-Version")
        request.setValue("Cue/\(currentVersion)", forHTTPHeaderField: "User-Agent")

        do {
            let (data, response) = try await fetchData(for: request, allowGitHubAPIHost: true)
            guard let httpResponse = response as? HTTPURLResponse else {
                handleCheckError(ReleaseUpdaterError.invalidResponse(statusCode: nil), userInitiated: userInitiated)
                return
            }

            if httpResponse.statusCode == 404 {
                lastCheckedAt = Date()
                if userInitiated {
                    setState(.failed(ReleaseUpdaterError.noPublishedRelease.localizedDescription))
                } else {
                    setState(.idle)
                }
                return
            }

            if httpResponse.statusCode == 403 || httpResponse.statusCode == 429 {
                if userInitiated {
                    setState(.failed("GitHub API rate limit reached. Try again later."))
                } else {
                    setState(.idle)
                }
                return
            }

            guard (200..<300).contains(httpResponse.statusCode) else {
                handleCheckError(
                    ReleaseUpdaterError.invalidResponse(statusCode: httpResponse.statusCode),
                    userInitiated: userInitiated
                )
                return
            }

            let release: GitHubReleaseInfo
            do {
                release = try Self.parseRelease(from: data)
            } catch ReleaseUpdaterError.draftOrPrereleaseIgnored {
                lastCheckedAt = Date()
                if userInitiated {
                    setState(.upToDate(current: currentVersion))
                } else {
                    setState(.idle)
                }
                return
            }

            lastCheckedAt = Date()
            let currentSemVer = SemanticVersion(currentVersion) ?? SemanticVersion(major: 0, minor: 0, patch: 0)
            if release.version > currentSemVer {
                CueLogger.shared.info("updater", "Update available: v\(release.version) (current v\(currentVersion))")
                setState(.available(release))
            } else {
                CueLogger.shared.info("updater", "Cue is up to date (current v\(currentVersion), latest v\(release.version))")
                if userInitiated {
                    setState(.upToDate(current: currentVersion))
                } else {
                    setState(.idle)
                }
            }
        } catch {
            handleCheckError(error, userInitiated: userInitiated)
        }
    }

    // MARK: - Download, Verify & Install

    /// Downloads, verifies (SHA-256 + strict `codesign` + TeamIdentifier), and installs a release.
    public func downloadAndInstall(_ release: GitHubReleaseInfo) async {
        guard !isBusy else { return }
        statusMessage = nil

        // 1. Validate trusted download URLs before any network request.
        guard Self.isTrustedDownloadURL(release.zipAssetURL) else {
            setState(.failed(ReleaseUpdaterError.untrustedDownloadURL(release.zipAssetURL.absoluteString).localizedDescription))
            return
        }
        if let checksumURL = release.checksumAssetURL, !Self.isTrustedDownloadURL(checksumURL) {
            setState(.failed(ReleaseUpdaterError.untrustedDownloadURL(checksumURL.absoluteString).localizedDescription))
            return
        }

        // 2. Create a private staging directory (0700).
        let stagingDir = FileManager.default.temporaryDirectory
            .appendingPathComponent("CueUpdate-\(UUID().uuidString)", isDirectory: true)
        var keepStagingDir = false
        defer {
            if !keepStagingDir {
                try? FileManager.default.removeItem(at: stagingDir)
            }
        }

        do {
            try FileManager.default.createDirectory(
                at: stagingDir,
                withIntermediateDirectories: true,
                attributes: [.posixPermissions: 0o700]
            )

            setState(.downloading(progress: 0))

            var zipRequest = URLRequest(url: release.zipAssetURL)
            zipRequest.httpMethod = "GET"
            zipRequest.cachePolicy = .reloadIgnoringLocalCacheData
            zipRequest.timeoutInterval = 300
            zipRequest.setValue("Cue/\(currentVersion)", forHTTPHeaderField: "User-Agent")

            let zipFileName = sanitizeFileName(release.zipAssetName, fallback: "Cue-update.zip")
            let destinationZipURL = stagingDir.appendingPathComponent(zipFileName)

            let downloadedZipURL: URL
            if let fileDownloader {
                let (tempURL, response) = try await fileDownloader(zipRequest) { [weak self] progress in
                    Task { @MainActor [weak self] in
                        self?.updateDownloadProgress(progress)
                    }
                }
                if let http = response as? HTTPURLResponse, !(200..<300).contains(http.statusCode) {
                    throw ReleaseUpdaterError.invalidResponse(statusCode: http.statusCode)
                }
                if tempURL.standardizedFileURL != destinationZipURL.standardizedFileURL {
                    if FileManager.default.fileExists(atPath: destinationZipURL.path) {
                        try FileManager.default.removeItem(at: destinationZipURL)
                    }
                    try FileManager.default.moveItem(at: tempURL, to: destinationZipURL)
                }
                downloadedZipURL = destinationZipURL
            } else {
                downloadedZipURL = try await downloadFileWithProgress(
                    request: zipRequest,
                    destinationURL: destinationZipURL
                )
            }

            setState(.downloading(progress: 1.0))

            // 3. Optional SHA-256 verification against SHA256SUMS.txt.
            if let checksumURL = release.checksumAssetURL {
                var checksumRequest = URLRequest(url: checksumURL)
                checksumRequest.httpMethod = "GET"
                checksumRequest.cachePolicy = .reloadIgnoringLocalCacheData
                checksumRequest.timeoutInterval = 30
                checksumRequest.setValue("Cue/\(currentVersion)", forHTTPHeaderField: "User-Agent")

                let (checksumData, checksumResponse) = try await fetchData(for: checksumRequest)
                if let http = checksumResponse as? HTTPURLResponse, !(200..<300).contains(http.statusCode) {
                    throw ReleaseUpdaterError.invalidResponse(statusCode: http.statusCode)
                }

                let checksumText = String(decoding: checksumData, as: UTF8.self)
                let checksums = Self.parseSHA256Checksums(checksumText)
                let assetBasename = URL(fileURLWithPath: release.zipAssetName).lastPathComponent
                guard let expectedHash = checksums[release.zipAssetName] ?? checksums[assetBasename] else {
                    throw ReleaseUpdaterError.checksumEntryMissing(release.zipAssetName)
                }

                let actualHash = try await Task.detached(priority: .userInitiated) {
                    try ReleaseUpdater.sha256Hex(of: downloadedZipURL)
                }.value

                guard actualHash.lowercased() == expectedHash.lowercased() else {
                    CueLogger.shared.error(
                        "updater",
                        "SHA-256 mismatch for \(release.zipAssetName): expected \(expectedHash), got \(actualHash)"
                    )
                    throw ReleaseUpdaterError.checksumMismatch(expected: expectedHash, actual: actualHash)
                }
                CueLogger.shared.info("updater", "Verified SHA-256 checksum for \(release.zipAssetName)")
            }

            // 4. Unpack via /usr/bin/ditto -x -k, locate Cue.app, verify strict code signature.
            setState(.installing)

            let unpackDir = stagingDir.appendingPathComponent("unpacked", isDirectory: true)
            try FileManager.default.createDirectory(at: unpackDir, withIntermediateDirectories: true)

            let dittoResult = try await Self.runTool(
                executablePath: "/usr/bin/ditto",
                arguments: ["-x", "-k", downloadedZipURL.path, unpackDir.path]
            )
            guard dittoResult.exitCode == 0 else {
                let detail = dittoResult.stderr.trimmingCharacters(in: .whitespacesAndNewlines)
                throw ReleaseUpdaterError.extractionFailed(detail.isEmpty ? "ditto exited with \(dittoResult.exitCode)" : detail)
            }

            guard let stagedAppURL = Self.locateAppBundle(in: unpackDir) else {
                throw ReleaseUpdaterError.appBundleNotFoundInArchive
            }

            let verifyResult = try await Self.runTool(
                executablePath: "/usr/bin/codesign",
                arguments: ["--verify", "--deep", "--strict", stagedAppURL.path]
            )
            guard verifyResult.exitCode == 0 else {
                let detail = verifyResult.stderr.trimmingCharacters(in: .whitespacesAndNewlines)
                throw ReleaseUpdaterError.codeSignatureInvalid(detail.isEmpty ? "codesign exited with \(verifyResult.exitCode)" : detail)
            }

            // 5. Pin Developer ID TeamIdentifier when currently running a signed .app bundle.
            let currentBundleURL = appBundleURLProvider()
            if currentBundleURL.pathExtension.lowercased() == "app" {
                let currentInfo = try await Self.runTool(
                    executablePath: "/usr/bin/codesign",
                    arguments: ["-dv", currentBundleURL.path]
                )
                let currentCombined = currentInfo.stderr + "\n" + currentInfo.stdout
                if let currentTeamID = Self.parseTeamIdentifier(from: currentCombined) {
                    let stagedInfo = try await Self.runTool(
                        executablePath: "/usr/bin/codesign",
                        arguments: ["-dv", stagedAppURL.path]
                    )
                    let stagedCombined = stagedInfo.stderr + "\n" + stagedInfo.stdout
                    let stagedTeamID = Self.parseTeamIdentifier(from: stagedCombined)
                    guard stagedTeamID == currentTeamID else {
                        CueLogger.shared.error(
                            "updater",
                            "Blocked update with mismatched TeamIdentifier (expected \(currentTeamID), got \(stagedTeamID ?? "none"))"
                        )
                        throw ReleaseUpdaterError.teamIdentifierMismatch(
                            expected: currentTeamID,
                            actual: stagedTeamID ?? "unsigned/ad-hoc"
                        )
                    }
                    CueLogger.shared.info("updater", "Verified matching TeamIdentifier (\(currentTeamID))")
                }
            }

            // 6. Replace writable .app bundle atomically and relaunch, or reveal verified app in Finder.
            if Self.canReplaceAppBundle(at: currentBundleURL) {
                keepStagingDir = true
                CueLogger.shared.info("updater", "Replacing \(currentBundleURL.path) with verified Cue v\(release.version)")
                ManagedProcessRegistry.shared.terminateAll()
                try Self.spawnAtomicSwapHelper(
                    targetAppURL: currentBundleURL,
                    stagedAppURL: stagedAppURL,
                    stagingDirURL: stagingDir
                )
                NSApp.terminate(nil)
            } else {
                keepStagingDir = true
                CueLogger.shared.info(
                    "updater",
                    "Current bundle (\(currentBundleURL.path)) is not a writable .app; revealing verified Cue v\(release.version) in Finder"
                )
                NSWorkspace.shared.activateFileViewerSelecting([stagedAppURL])
                statusMessage = "Verified Cue v\(release.version) revealed in Finder. Drag Cue.app into Applications to finish updating."
                setState(.available(release))
            }
        } catch {
            CueLogger.shared.error("updater", "Update install failed: \(error.localizedDescription)")
            setState(.failed(friendlyErrorMessage(for: error)))
        }
    }

    // MARK: - Pure Testable Static Helpers

    /// Parses a GitHub `/releases/latest` JSON payload into a verified `GitHubReleaseInfo`.
    /// Ignores draft & prerelease entries, selects `Cue-*-macOS.zip` (or fallback `.zip`),
    /// attaches optional `SHA256SUMS.txt`, and validates all URLs are HTTPS on trusted GitHub hosts.
    nonisolated public static func parseRelease(from data: Data) throws -> GitHubReleaseInfo {
        struct Payload: Decodable {
            struct Asset: Decodable {
                let name: String
                let browserDownloadURL: String

                enum CodingKeys: String, CodingKey {
                    case name
                    case browserDownloadURL = "browser_download_url"
                }
            }

            let tagName: String
            let name: String?
            let body: String?
            let htmlURL: String
            let draft: Bool?
            let prerelease: Bool?
            let publishedAt: String?
            let assets: [Asset]?

            enum CodingKeys: String, CodingKey {
                case tagName = "tag_name"
                case name
                case body
                case htmlURL = "html_url"
                case draft
                case prerelease
                case publishedAt = "published_at"
                case assets
            }
        }

        let payload = try JSONDecoder().decode(Payload.self, from: data)

        if payload.draft == true || payload.prerelease == true {
            throw ReleaseUpdaterError.draftOrPrereleaseIgnored
        }

        guard let version = SemanticVersion(payload.tagName) else {
            throw ReleaseUpdaterError.invalidVersionTag(payload.tagName)
        }
        if version.isPrerelease {
            throw ReleaseUpdaterError.draftOrPrereleaseIgnored
        }

        guard let htmlURL = URL(string: payload.htmlURL), isTrustedDownloadURL(htmlURL) else {
            throw ReleaseUpdaterError.untrustedDownloadURL(payload.htmlURL)
        }

        let assets = payload.assets ?? []
        let zipAsset = selectZipAsset(from: assets.map { ($0.name, $0.browserDownloadURL) })
        guard let zipAsset else {
            throw ReleaseUpdaterError.missingZipAsset
        }

        guard let zipURL = URL(string: zipAsset.urlString), isTrustedDownloadURL(zipURL) else {
            throw ReleaseUpdaterError.untrustedDownloadURL(zipAsset.urlString)
        }

        var checksumURL: URL?
        if let checksumAsset = assets.first(where: { $0.name.lowercased() == "sha256sums.txt" }) {
            guard let parsed = URL(string: checksumAsset.browserDownloadURL), isTrustedDownloadURL(parsed) else {
                throw ReleaseUpdaterError.untrustedDownloadURL(checksumAsset.browserDownloadURL)
            }
            checksumURL = parsed
        }

        let trimmedTitle = payload.name?.trimmingCharacters(in: .whitespacesAndNewlines) ?? ""
        let title = trimmedTitle.isEmpty ? payload.tagName : trimmedTitle
        let publishedAt = payload.publishedAt.flatMap { parseISO8601Date($0) }

        return GitHubReleaseInfo(
            tagName: payload.tagName,
            version: version,
            title: title,
            releaseNotes: payload.body ?? "",
            htmlURL: htmlURL,
            zipAssetURL: zipURL,
            zipAssetName: zipAsset.name,
            checksumAssetURL: checksumURL,
            publishedAt: publishedAt
        )
    }

    /// Validates that a URL uses HTTPS on a trusted GitHub download host with no embedded credentials or non-standard port.
    nonisolated public static func isTrustedDownloadURL(_ url: URL) -> Bool {
        guard url.scheme?.lowercased() == "https" else { return false }
        guard url.user == nil, url.password == nil else { return false }
        if let port = url.port, port != 443 { return false }
        guard let host = url.host?.lowercased(), !host.isEmpty else { return false }
        return trustedDownloadHosts.contains(host)
    }

    /// Parses standard `shasum -a 256` / `sha256sum` text (`<64-hex>  <filename>`, `<64-hex> *<filename>`,
    /// or BSD `SHA256 (<filename>) = <64-hex>`) into a `[filename: lowercaseHex]` map.
    nonisolated public static func parseSHA256Checksums(_ text: String) -> [String: String] {
        var result: [String: String] = [:]

        for rawLine in text.split(whereSeparator: \.isNewline) {
            let line = rawLine.trimmingCharacters(in: .whitespaces)
            guard !line.isEmpty, !line.hasPrefix("#") else { continue }

            // BSD style: SHA256 (Cue-1.0.0-macOS.zip) = <64-hex>
            if line.hasPrefix("SHA256 ("),
               let closeParen = line.range(of: ") = ") {
                let start = line.index(line.startIndex, offsetBy: "SHA256 (".count)
                let filename = normalizeChecksumFilename(String(line[start..<closeParen.lowerBound]))
                let hash = String(line[closeParen.upperBound...]).trimmingCharacters(in: .whitespaces)
                if !filename.isEmpty, isValidSHA256Hex(hash) {
                    result[filename] = hash.lowercased()
                }
                continue
            }

            // Standard GNU / shasum style: <64-hex>[ \t]+[*]?<filename>
            guard let firstSpace = line.firstIndex(where: { $0 == " " || $0 == "\t" }) else { continue }
            let hash = String(line[..<firstSpace])
            guard isValidSHA256Hex(hash) else { continue }

            var rest = line[firstSpace...].trimmingCharacters(in: .whitespaces)
            if rest.hasPrefix("*") {
                rest.removeFirst()
            }
            let filename = normalizeChecksumFilename(rest)
            guard !filename.isEmpty else { continue }
            result[filename] = hash.lowercased()
        }

        return result
    }

    /// Streams a file from disk and returns its lowercase SHA-256 hex digest using `CryptoKit`.
    nonisolated public static func sha256Hex(of fileURL: URL) throws -> String {
        let handle = try FileHandle(forReadingFrom: fileURL)
        defer { try? handle.close() }

        var hasher = SHA256()
        let chunkSize = 64 * 1024
        while true {
            let chunk: Data? = try autoreleasepool {
                try handle.read(upToCount: chunkSize)
            }
            guard let chunk, !chunk.isEmpty else { break }
            hasher.update(data: chunk)
        }

        let digest = hasher.finalize()
        return digest.map { String(format: "%02x", $0) }.joined()
    }

    /// Extracts the `TeamIdentifier=` value from `codesign -dv` output, returning `nil` if unsigned or `"not set"`.
    nonisolated public static func parseTeamIdentifier(from codesignOutput: String) -> String? {
        for rawLine in codesignOutput.split(whereSeparator: \.isNewline) {
            let line = rawLine.trimmingCharacters(in: .whitespaces)
            guard line.hasPrefix("TeamIdentifier=") else { continue }
            let value = String(line.dropFirst("TeamIdentifier=".count)).trimmingCharacters(in: .whitespaces)
            if value.isEmpty || value.lowercased() == "not set" {
                return nil
            }
            return value
        }
        return nil
    }

    /// Returns `true` when `bundleURL` is a real, writable, non-translocated `.app` bundle on a writable volume.
    nonisolated public static func canReplaceAppBundle(
        at bundleURL: URL,
        fileManager: FileManager = .default
    ) -> Bool {
        guard bundleURL.pathExtension.lowercased() == "app" else { return false }
        let standardized = bundleURL.standardizedFileURL
        guard !standardized.path.contains("/AppTranslocation/") else { return false }
        guard fileManager.fileExists(atPath: standardized.path) else { return false }
        let parentURL = standardized.deletingLastPathComponent()
        guard fileManager.isWritableFile(atPath: standardized.path),
              fileManager.isWritableFile(atPath: parentURL.path) else {
            return false
        }
        if let values = try? standardized.resourceValues(forKeys: [.volumeIsReadOnlyKey]),
           values.volumeIsReadOnly == true {
            return false
        }
        return true
    }

    /// Detached POSIX shell script executed after `NSApp.terminate(nil)` to atomically swap the `.app` bundle
    /// with same-directory backup rollback and relaunch. All paths arrive strictly via positional arguments `$1`..`$5`.
    nonisolated public static let swapHelperScript = #"""
    set -eu
    PID="$1"
    TARGET="$2"
    STAGED="$3"
    BACKUP="$4"
    STAGING_DIR="$5"

    i=0
    while kill -0 "$PID" 2>/dev/null; do
      i=$((i + 1))
      if [ "$i" -ge 300 ]; then
        break
      fi
      sleep 0.1
    done

    rm -rf "$BACKUP"
    mv "$TARGET" "$BACKUP"
    if ! mv "$STAGED" "$TARGET"; then
      mv "$BACKUP" "$TARGET" || true
      exit 1
    fi

    rm -rf "$BACKUP" || true
    xattr -dr com.apple.quarantine "$TARGET" 2>/dev/null || true
    /usr/bin/open -n "$TARGET"
    rm -rf "$STAGING_DIR" || true
    """#

    // MARK: - Private Helpers

    private func setState(_ newState: UpdateState) {
        state = newState
        onStateChanged?(newState)
    }

    private func updateDownloadProgress(_ progress: Double) {
        guard case .downloading = state else { return }
        let clamped = min(1.0, max(0.0, progress))
        setState(.downloading(progress: clamped))
    }

    private func handleCheckError(_ error: Error, userInitiated: Bool) {
        CueLogger.shared.warn("updater", "Update check failed: \(error.localizedDescription)")
        if userInitiated {
            setState(.failed(friendlyErrorMessage(for: error)))
        } else {
            setState(.idle)
        }
    }

    private func friendlyErrorMessage(for error: Error) -> String {
        if let updaterError = error as? ReleaseUpdaterError {
            return updaterError.localizedDescription
        }
        if let urlError = error as? URLError {
            switch urlError.code {
            case .notConnectedToInternet, .networkConnectionLost, .dataNotAllowed:
                return "Unable to check for updates — you appear to be offline."
            case .timedOut:
                return "Update request timed out. Please try again."
            case .cannotFindHost, .cannotConnectToHost, .dnsLookupFailed:
                return "Could not reach GitHub to check for updates."
            default:
                return urlError.localizedDescription
            }
        }
        return error.localizedDescription
    }

    private func fetchData(for request: URLRequest, allowGitHubAPIHost: Bool = false) async throws -> (Data, URLResponse) {
        if let dataFetcher {
            return try await dataFetcher(request)
        }
        let redirectDelegate = TrustedRedirectDelegate(allowGitHubAPIHost: allowGitHubAPIHost)
        return try await urlSession.data(for: request, delegate: redirectDelegate)
    }

    private func downloadFileWithProgress(request: URLRequest, destinationURL: URL) async throws -> URL {
        let onProgress: @Sendable (Double) -> Void = { [weak self] progress in
            Task { @MainActor [weak self] in
                self?.updateDownloadProgress(progress)
            }
        }
        let delegate = TrustedDownloadDelegate(
            destinationURL: destinationURL,
            onProgress: onProgress
        )
        let config = URLSessionConfiguration.ephemeral
        config.waitsForConnectivity = false
        let session = URLSession(configuration: config, delegate: delegate, delegateQueue: nil)

        return try await withCheckedThrowingContinuation { continuation in
            delegate.setContinuation(continuation, session: session)
            let task = session.downloadTask(with: request)
            task.resume()
        }
    }

    private func sanitizeFileName(_ rawName: String, fallback: String) -> String {
        let base = URL(fileURLWithPath: rawName).lastPathComponent
        guard !base.isEmpty, base != ".", base != ".." else { return fallback }
        return base
    }

    nonisolated private static func latestReleaseEndpoint(for repository: String) -> URL? {
        let trimmed = repository.trimmingCharacters(in: .whitespacesAndNewlines)
        let parts = trimmed.split(separator: "/", omittingEmptySubsequences: false)
        guard parts.count == 2 else { return nil }
        let owner = String(parts[0])
        let repo = String(parts[1])
        let validSegment: (String) -> Bool = { seg in
            !seg.isEmpty && seg != "." && seg != ".." && seg.allSatisfy { ch in
                ch.isASCII && (ch.isLetter || ch.isNumber || ch == "-" || ch == "_" || ch == ".")
            }
        }
        guard validSegment(owner), validSegment(repo) else { return nil }
        return URL(string: "https://api.github.com/repos/\(owner)/\(repo)/releases/latest")
    }

    nonisolated private static func selectZipAsset(from assets: [(name: String, urlString: String)]) -> (name: String, urlString: String)? {
        // Priority 1: Cue-*-macOS.zip (case-insensitive)
        if let preferred = assets.first(where: { asset in
            let lower = asset.name.lowercased()
            return lower.hasPrefix("cue-") && lower.hasSuffix("-macos.zip")
        }) {
            return preferred
        }
        // Priority 2: any *-macOS*.zip
        if let macOSZip = assets.first(where: { asset in
            let lower = asset.name.lowercased()
            return lower.contains("macos") && lower.hasSuffix(".zip")
        }) {
            return macOSZip
        }
        // Priority 3: first .zip asset
        return assets.first(where: { $0.name.lowercased().hasSuffix(".zip") })
    }

    nonisolated private static func parseISO8601Date(_ string: String) -> Date? {
        let formatter = ISO8601DateFormatter()
        formatter.formatOptions = [.withInternetDateTime, .withFractionalSeconds]
        if let date = formatter.date(from: string) {
            return date
        }
        formatter.formatOptions = [.withInternetDateTime]
        return formatter.date(from: string)
    }

    nonisolated private static func isValidSHA256Hex(_ value: String) -> Bool {
        guard value.count == 64 else { return false }
        return value.allSatisfy { ch in
            ch.isASCII && (ch.isNumber || ("a"..."f").contains(ch) || ("A"..."F").contains(ch))
        }
    }

    nonisolated private static func normalizeChecksumFilename(_ raw: String) -> String {
        var cleaned = raw.trimmingCharacters(in: .whitespacesAndNewlines)
        while cleaned.hasPrefix("./") {
            cleaned.removeFirst(2)
        }
        return cleaned
    }

    nonisolated private static func locateAppBundle(in unpackDir: URL) -> URL? {
        let fm = FileManager.default
        let direct = unpackDir.appendingPathComponent("Cue.app", isDirectory: true)
        if isValidAppBundle(direct, fileManager: fm) {
            return direct
        }

        guard let enumerator = fm.enumerator(
            at: unpackDir,
            includingPropertiesForKeys: [.isDirectoryKey],
            options: [.skipsHiddenFiles]
        ) else {
            return nil
        }

        for case let candidate as URL in enumerator {
            let name = candidate.lastPathComponent
            if name == "__MACOSX" {
                enumerator.skipDescendants()
                continue
            }
            if candidate.pathExtension.lowercased() == "app" {
                enumerator.skipDescendants()
                if name.lowercased() == "cue.app", isValidAppBundle(candidate, fileManager: fm) {
                    return candidate
                }
            }
        }
        return nil
    }

    nonisolated private static func isValidAppBundle(_ url: URL, fileManager: FileManager) -> Bool {
        var isDir: ObjCBool = false
        guard fileManager.fileExists(atPath: url.path, isDirectory: &isDir), isDir.boolValue else {
            return false
        }
        let infoPlist = url.appendingPathComponent("Contents/Info.plist")
        return fileManager.fileExists(atPath: infoPlist.path)
    }

    nonisolated private static func runTool(
        executablePath: String,
        arguments: [String]
    ) async throws -> (exitCode: Int32, stdout: String, stderr: String) {
        try await withCheckedThrowingContinuation { continuation in
            DispatchQueue.global(qos: .userInitiated).async {
                do {
                    let result = try runToolSync(executablePath: executablePath, arguments: arguments)
                    continuation.resume(returning: result)
                } catch {
                    continuation.resume(throwing: error)
                }
            }
        }
    }

    nonisolated private static func runToolSync(
        executablePath: String,
        arguments: [String]
    ) throws -> (exitCode: Int32, stdout: String, stderr: String) {
        let process = Process()
        process.executableURL = URL(fileURLWithPath: executablePath)
        process.arguments = arguments

        let stdoutPipe = Pipe()
        let stderrPipe = Pipe()
        process.standardOutput = stdoutPipe
        process.standardError = stderrPipe

        try process.run()

        // Drain stdout & stderr concurrently to prevent pipe buffer deadlocks.
        let group = DispatchGroup()
        let stdoutBox = LockedDataBox()
        let stderrBox = LockedDataBox()

        group.enter()
        DispatchQueue.global(qos: .userInitiated).async {
            stdoutBox.set(stdoutPipe.fileHandleForReading.readDataToEndOfFile())
            group.leave()
        }

        group.enter()
        DispatchQueue.global(qos: .userInitiated).async {
            stderrBox.set(stderrPipe.fileHandleForReading.readDataToEndOfFile())
            group.leave()
        }

        process.waitUntilExit()
        group.wait()

        let finalStdout = String(decoding: stdoutBox.get(), as: UTF8.self)
        let finalStderr = String(decoding: stderrBox.get(), as: UTF8.self)
        return (process.terminationStatus, finalStdout, finalStderr)
    }

    nonisolated private static func spawnAtomicSwapHelper(
        targetAppURL: URL,
        stagedAppURL: URL,
        stagingDirURL: URL
    ) throws {
        let standardizedTarget = targetAppURL.standardizedFileURL
        let parentDir = standardizedTarget.deletingLastPathComponent()
        let backupURL = parentDir.appendingPathComponent(".Cue-update-backup-\(UUID().uuidString).app")

        let process = Process()
        process.executableURL = URL(fileURLWithPath: "/bin/sh")
        process.arguments = [
            "-c",
            swapHelperScript,
            "cue-updater",
            String(ProcessInfo.processInfo.processIdentifier),
            standardizedTarget.path,
            stagedAppURL.standardizedFileURL.path,
            backupURL.path,
            stagingDirURL.standardizedFileURL.path
        ]
        process.standardInput = FileHandle.nullDevice
        process.standardOutput = FileHandle.nullDevice
        process.standardError = FileHandle.nullDevice

        do {
            try process.run()
        } catch {
            throw ReleaseUpdaterError.installFailed(error.localizedDescription)
        }
    }
}

// MARK: - Redirect & Download Delegates

private final class LockedDataBox: @unchecked Sendable {
    private let lock = NSLock()
    private var data = Data()

    func set(_ newValue: Data) {
        lock.withLock { data = newValue }
    }

    func get() -> Data {
        lock.withLock { data }
    }
}

/// Ensures HTTP redirects stay strictly on trusted HTTPS GitHub hosts.
private final class TrustedRedirectDelegate: NSObject, URLSessionTaskDelegate, @unchecked Sendable {
    private let allowGitHubAPIHost: Bool

    init(allowGitHubAPIHost: Bool = false) {
        self.allowGitHubAPIHost = allowGitHubAPIHost
    }

    func urlSession(
        _ session: URLSession,
        task: URLSessionTask,
        willPerformHTTPRedirection response: HTTPURLResponse,
        newRequest request: URLRequest,
        completionHandler: @escaping @Sendable (URLRequest?) -> Void
    ) {
        if let url = request.url, isAllowedRedirect(url) {
            completionHandler(request)
        } else {
            completionHandler(nil)
            task.cancel()
        }
    }

    private func isAllowedRedirect(_ url: URL) -> Bool {
        if ReleaseUpdater.isTrustedDownloadURL(url) {
            return true
        }
        guard allowGitHubAPIHost else { return false }
        guard url.scheme?.lowercased() == "https",
              url.user == nil,
              url.password == nil,
              (url.port == nil || url.port == 443),
              url.host?.lowercased() == "api.github.com" else {
            return false
        }
        return true
    }
}

/// Streams a download directly to disk while reporting progress and pinning all HTTP redirects to trusted GitHub hosts.
private final class TrustedDownloadDelegate: NSObject, URLSessionDownloadDelegate, URLSessionTaskDelegate, @unchecked Sendable {
    private let destinationURL: URL
    private let onProgress: @Sendable (Double) -> Void
    private let lock = NSLock()
    private var continuation: CheckedContinuation<URL, Error>?
    private var session: URLSession?
    private var movedFileURL: URL?
    private var customError: Error?

    init(destinationURL: URL, onProgress: @escaping @Sendable (Double) -> Void) {
        self.destinationURL = destinationURL
        self.onProgress = onProgress
    }

    func setContinuation(_ continuation: CheckedContinuation<URL, Error>, session: URLSession) {
        lock.withLock {
            self.continuation = continuation
            self.session = session
        }
    }

    func urlSession(
        _ session: URLSession,
        task: URLSessionTask,
        willPerformHTTPRedirection response: HTTPURLResponse,
        newRequest request: URLRequest,
        completionHandler: @escaping @Sendable (URLRequest?) -> Void
    ) {
        if let url = request.url, ReleaseUpdater.isTrustedDownloadURL(url) {
            completionHandler(request)
        } else {
            let badURL = request.url?.absoluteString ?? ""
            lock.withLock {
                self.customError = ReleaseUpdaterError.untrustedDownloadURL(badURL)
            }
            completionHandler(nil)
            task.cancel()
        }
    }

    func urlSession(
        _ session: URLSession,
        downloadTask: URLSessionDownloadTask,
        didWriteData bytesWritten: Int64,
        totalBytesWritten: Int64,
        totalBytesExpectedToWrite: Int64
    ) {
        guard totalBytesExpectedToWrite > 0 else { return }
        let progress = Double(totalBytesWritten) / Double(totalBytesExpectedToWrite)
        onProgress(progress)
    }

    func urlSession(
        _ session: URLSession,
        downloadTask: URLSessionDownloadTask,
        didFinishDownloadingTo location: URL
    ) {
        if let http = downloadTask.response as? HTTPURLResponse, !(200..<300).contains(http.statusCode) {
            lock.withLock {
                self.customError = ReleaseUpdaterError.invalidResponse(statusCode: http.statusCode)
            }
            return
        }

        do {
            let fm = FileManager.default
            if fm.fileExists(atPath: destinationURL.path) {
                try fm.removeItem(at: destinationURL)
            }
            try fm.moveItem(at: location, to: destinationURL)
            lock.withLock {
                self.movedFileURL = destinationURL
            }
        } catch {
            lock.withLock {
                self.customError = error
            }
        }
    }

    func urlSession(_ session: URLSession, task: URLSessionTask, didCompleteWithError error: Error?) {
        let (cont, sess, fileURL, recordedError) = lock.withLock {
            let c = self.continuation
            let s = self.session
            self.continuation = nil
            self.session = nil
            return (c, s, self.movedFileURL, self.customError)
        }
        sess?.finishTasksAndInvalidate()

        guard let cont else { return }
        if let recordedError {
            cont.resume(throwing: recordedError)
        } else if let error {
            cont.resume(throwing: error)
        } else if let fileURL {
            cont.resume(returning: fileURL)
        } else {
            cont.resume(throwing: ReleaseUpdaterError.installFailed("Download completed without producing a file."))
        }
    }
}
