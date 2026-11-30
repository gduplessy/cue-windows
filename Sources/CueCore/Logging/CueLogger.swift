import CryptoKit
import Foundation
import os

/// One captured tool invocation & bounded output for optional full LLM retro traces.
public struct LLMToolTraceEntry: Sendable, Equatable {
    public let tool: String
    public let input: String
    public let output: String
    public let durationMs: Int
    public let isError: Bool

    public init(
        tool: String,
        input: String,
        output: String,
        durationMs: Int,
        isError: Bool
    ) {
        self.tool = tool
        self.input = input
        self.output = output
        self.durationMs = durationMs
        self.isError = isError
    }
}

/// Structured diagnostic & performance logger writing to:
/// 1. Apple Unified Logging (`os.Logger`, subsystem `com.cueapp.Cue`)
/// 2. Human-readable rotating log at `~/Library/Logs/Cue/cue.log`
///    (rotates `cue.log` -> `cue.log.1` -> `cue.log.2` when exceeding 10 MB)
/// 3. Per-session JSONL waterfall trace at `~/Library/Logs/Cue/sessions/<timestamp>.jsonl`
///    (pruned to keep the most recent 30 sessions, mirrored to `~/Library/Logs/Cue/latest-session.jsonl`)
/// 4. Optional opt-in full LLM prompt/context/tool/response trace at
///    `~/Library/Logs/Cue/sessions/<timestamp>-llm.jsonl` (`0600` owner-only, pruned to last 15 sessions,
///    mirrored to `~/Library/Logs/Cue/latest-llm-trace.jsonl`).
public final class CueLogger: @unchecked Sendable {
    public static let defaultMaxLogFileBytes: UInt64 = 10 * 1024 * 1024
    public static let defaultMaxArchivedLogs: Int = 2
    public static let defaultMaxSessionFiles: Int = 30
    public static let defaultMaxLLMTraceFiles: Int = 15
    public static let defaultMaxToolInputChars: Int = 2_048
    public static let defaultMaxToolOutputChars: Int = 2_048

    public static let shared = CueLogger()

    private let osLog = Logger(subsystem: "com.cueapp.Cue", category: "runtime")
    private let queue = DispatchQueue(label: "com.cueapp.Cue.logger", qos: .utility)
    private let flagLock = NSLock()
    private var llmTraceEnabledStorage: Bool = false

    private let logsDirectoryURL: URL
    private let sessionsDirectoryURL: URL
    private let logFileURL: URL
    private let latestSessionURL: URL
    private let latestLLMTraceURL: URL
    private let maxLogFileBytes: UInt64
    private let maxArchivedLogs: Int
    private let maxSessionFiles: Int
    private let maxLLMTraceFiles: Int
    private let isoFormatter: ISO8601DateFormatter

    // Mutated exclusively on `queue`
    private var activeSessionFileURL: URL?
    private var activeLLMTraceFileURL: URL?
    private var activeLLMTraceInitialized: Bool = false
    private var lastLLMTraceFileURL: URL?
    private var seenSystemPromptHashes: Set<String> = []
    private var sessionMetrics = SessionMetricsAccumulator()

    private struct SessionMetricsAccumulator {
        var sessionID: String = ""
        var label: String = ""
        var backend: String = ""
        var startedAt: Date = Date()
        var tier0DurationsMs: [Int] = []
        var tier1DurationsMs: [Int] = []
        var warmWorkerDurationsMs: [Int] = []
        var parallelWorkerDurationsMs: [Int] = []
        var utteranceToCardMs: [Int] = []
        var toolCallsCount: Int = 0
        var toolErrorsCount: Int = 0
        var permissionDenialsCount: Int = 0
        var droppedTranscriptCount: Int = 0
    }

    private convenience init() {
        let home = FileManager.default.homeDirectoryForCurrentUser
        let dir = home.appendingPathComponent("Library/Logs/Cue", isDirectory: true)
        self.init(
            logsDirectoryURL: dir,
            maxLogFileBytes: Self.defaultMaxLogFileBytes,
            maxArchivedLogs: Self.defaultMaxArchivedLogs,
            maxSessionFiles: Self.defaultMaxSessionFiles,
            maxLLMTraceFiles: Self.defaultMaxLLMTraceFiles
        )
    }

    /// Creates a logger rooted at a custom directory with configurable rotation and retention limits.
    public init(
        logsDirectoryURL: URL,
        maxLogFileBytes: UInt64 = CueLogger.defaultMaxLogFileBytes,
        maxArchivedLogs: Int = CueLogger.defaultMaxArchivedLogs,
        maxSessionFiles: Int = CueLogger.defaultMaxSessionFiles,
        maxLLMTraceFiles: Int = CueLogger.defaultMaxLLMTraceFiles
    ) {
        let sessionsDir = logsDirectoryURL.appendingPathComponent("sessions", isDirectory: true)
        try? FileManager.default.createDirectory(at: sessionsDir, withIntermediateDirectories: true)
        self.logsDirectoryURL = logsDirectoryURL
        self.sessionsDirectoryURL = sessionsDir
        self.logFileURL = logsDirectoryURL.appendingPathComponent("cue.log")
        self.latestSessionURL = logsDirectoryURL.appendingPathComponent("latest-session.jsonl")
        self.latestLLMTraceURL = logsDirectoryURL.appendingPathComponent("latest-llm-trace.jsonl")
        self.maxLogFileBytes = max(1, maxLogFileBytes)
        self.maxArchivedLogs = max(0, maxArchivedLogs)
        self.maxSessionFiles = max(1, maxSessionFiles)
        self.maxLLMTraceFiles = max(1, maxLLMTraceFiles)
        self.isoFormatter = ISO8601DateFormatter()
        self.isoFormatter.formatOptions = [.withInternetDateTime, .withFractionalSeconds]

        queue.async { [self] in
            rotateLogIfNeededLocked()
            pruneSessionFilesLocked()
            pruneLLMTraceFilesLocked()
        }
    }

    public var logPath: String {
        logFileURL.path
    }

    public var logsDirectoryPath: String {
        logsDirectoryURL.path
    }

    public var latestSessionTracePath: String {
        latestSessionURL.path
    }

    public var latestLLMTracePath: String {
        latestLLMTraceURL.path
    }

    public var isLLMTraceEnabled: Bool {
        flagLock.withLock { llmTraceEnabledStorage }
    }

    public func setLLMTraceEnabled(_ enabled: Bool) {
        flagLock.withLock { llmTraceEnabledStorage = enabled }
    }

    /// Blocks until all previously enqueued log writes and rotation tasks complete.
    public func flush() {
        queue.sync {}
    }

    public func startSessionTrace(label: String, backend: String) {
        let now = Date()
        let fmt = DateFormatter()
        fmt.locale = Locale(identifier: "en_US_POSIX")
        fmt.dateFormat = "yyyy-MM-dd_HH-mm-ss"
        let sessionID = String(UUID().uuidString.prefix(8).lowercased())
        let stamp = fmt.string(from: now)
        let filename = "\(stamp)_\(sessionID).jsonl"
        let llmFilename = "\(stamp)_\(sessionID)-llm.jsonl"

        queue.async { [self] in
            let url = sessionsDirectoryURL.appendingPathComponent(filename)
            activeSessionFileURL = url
            activeLLMTraceFileURL = sessionsDirectoryURL.appendingPathComponent(llmFilename)
            activeLLMTraceInitialized = false
            seenSystemPromptHashes.removeAll()
            sessionMetrics = SessionMetricsAccumulator(sessionID: sessionID, label: label, backend: backend, startedAt: now)
            try? Data().write(to: url, options: .atomic)
            try? Data().write(to: latestSessionURL, options: .atomic)
            pruneSessionFilesLocked()
            writeEventLocked(stage: "session.start", fields: [
                "session_id": sessionID,
                "label": label,
                "backend": backend
            ])
        }
    }

    public func endSessionTrace() {
        queue.async { [self] in
            let totalSec = max(0, Int(Date().timeIntervalSince(sessionMetrics.startedAt)))
            let summaryLine = formatSummaryLocked(totalSeconds: totalSec)
            appendFileLocked(level: "INFO", category: "summary", message: summaryLine)
            writeEventLocked(stage: "session.summary", fields: [
                "session_id": sessionMetrics.sessionID,
                "duration_s": totalSec,
                "tier0_count": sessionMetrics.tier0DurationsMs.count,
                "tier0_p50_ms": Self.percentile(sessionMetrics.tier0DurationsMs, 0.50) ?? -1,
                "tier1_count": sessionMetrics.tier1DurationsMs.count,
                "tier1_p50_ms": Self.percentile(sessionMetrics.tier1DurationsMs, 0.50) ?? -1,
                "warm_worker_count": sessionMetrics.warmWorkerDurationsMs.count,
                "warm_worker_p50_ms": Self.percentile(sessionMetrics.warmWorkerDurationsMs, 0.50) ?? -1,
                "parallel_worker_count": sessionMetrics.parallelWorkerDurationsMs.count,
                "parallel_worker_p50_ms": Self.percentile(sessionMetrics.parallelWorkerDurationsMs, 0.50) ?? -1,
                "e2e_card_count": sessionMetrics.utteranceToCardMs.count,
                "e2e_card_p50_ms": Self.percentile(sessionMetrics.utteranceToCardMs, 0.50) ?? -1,
                "tool_calls": sessionMetrics.toolCallsCount,
                "tool_errors": sessionMetrics.toolErrorsCount,
                "permission_denials": sessionMetrics.permissionDenialsCount,
                "dropped_transcripts": sessionMetrics.droppedTranscriptCount
            ])
            if activeLLMTraceInitialized, let activeLLM = activeLLMTraceFileURL {
                lastLLMTraceFileURL = activeLLM
            }
            activeSessionFileURL = nil
            activeLLMTraceFileURL = nil
            activeLLMTraceInitialized = false
        }
    }

    public func recordMetric(
        stage: String,
        durationMs: Int? = nil,
        utteranceToCardMs: Int? = nil,
        toolErrors: Int = 0,
        permissionDenials: Int = 0,
        fields: [String: String] = [:]
    ) {
        queue.async { [self] in
            if let durationMs {
                switch stage {
                case "tier0.extract": sessionMetrics.tier0DurationsMs.append(durationMs)
                case "tier1.coach": sessionMetrics.tier1DurationsMs.append(durationMs)
                case "tier2.warm": sessionMetrics.warmWorkerDurationsMs.append(durationMs)
                case "tier2.parallel": sessionMetrics.parallelWorkerDurationsMs.append(durationMs)
                default: break
                }
            }
            if let utteranceToCardMs {
                sessionMetrics.utteranceToCardMs.append(utteranceToCardMs)
            }
            if stage == "tool.result" {
                sessionMetrics.toolCallsCount += 1
            }
            if stage == "transcript.drop" {
                sessionMetrics.droppedTranscriptCount += 1
            }
            sessionMetrics.toolErrorsCount += toolErrors
            sessionMetrics.permissionDenialsCount += permissionDenials

            var payload: [String: Any] = fields
            if let durationMs { payload["duration_ms"] = durationMs }
            if let utteranceToCardMs { payload["e2e_utterance_to_card_ms"] = utteranceToCardMs }
            if toolErrors > 0 { payload["tool_errors"] = toolErrors }
            if permissionDenials > 0 { payload["permission_denials"] = permissionDenials }
            writeEventLocked(stage: stage, fields: payload)
        }
    }

    /// Records a full LLM exchange (deduplicated system prompt, user prompt/context, bounded tool calls,
    /// and raw response) into the opt-in owner-only (`0600`) per-session `-llm.jsonl` trace.
    /// No-op with zero disk I/O when `isLLMTraceEnabled` is `false`.
    public func recordLLMExchange(
        role: String,
        backend: String,
        model: String,
        systemPrompt: String,
        prompt: String,
        response: String,
        durationMs: Int,
        toolCalls: [LLMToolTraceEntry] = [],
        metadata: [String: String] = [:]
    ) {
        guard isLLMTraceEnabled else { return }

        let systemPromptHash = systemPrompt.isEmpty ? nil : Self.sha256Prefix(systemPrompt)

        queue.async { [self] in
            guard let targetURL = ensureLLMTraceFileLocked() else { return }

            let boundedTools: [[String: Any]] = toolCalls.map { entry in
                [
                    "tool": entry.tool,
                    "input": Self.truncateForTrace(entry.input, maxChars: Self.defaultMaxToolInputChars),
                    "output": Self.truncateForTrace(entry.output, maxChars: Self.defaultMaxToolOutputChars),
                    "duration_ms": entry.durationMs,
                    "is_error": entry.isError
                ]
            }

            if let hash = systemPromptHash, !seenSystemPromptHashes.contains(hash) {
                seenSystemPromptHashes.insert(hash)
                writeLLMEventLocked(
                    stage: "llm.system_prompt",
                    to: targetURL,
                    fields: [
                        "session_id": sessionMetrics.sessionID,
                        "hash": hash,
                        "chars": systemPrompt.count,
                        "text": systemPrompt
                    ]
                )
            }

            var fields: [String: Any] = [
                "session_id": sessionMetrics.sessionID,
                "role": role,
                "backend": backend,
                "model": model,
                "duration_ms": durationMs,
                "prompt": prompt,
                "response": response
            ]
            if let hash = systemPromptHash {
                fields["system_prompt_hash"] = hash
            }
            if !boundedTools.isEmpty {
                fields["tool_calls"] = boundedTools
            }
            if !metadata.isEmpty {
                fields["metadata"] = metadata
            }

            writeLLMEventLocked(stage: "llm.exchange", to: targetURL, fields: fields)
        }
    }

    public func info(_ category: String, _ message: String) {
        osLog.info("[\(category, privacy: .public)] \(message, privacy: .public)")
        queue.async { [self] in
            appendFileLocked(level: "INFO", category: category, message: message)
        }
    }

    public func warn(_ category: String, _ message: String) {
        osLog.warning("[\(category, privacy: .public)] \(message, privacy: .public)")
        queue.async { [self] in
            appendFileLocked(level: "WARN", category: category, message: message)
        }
    }

    public func error(_ category: String, _ message: String) {
        osLog.error("[\(category, privacy: .public)] \(message, privacy: .public)")
        queue.async { [self] in
            appendFileLocked(level: "ERROR", category: category, message: message)
        }
    }

    /// Computes a short deterministic SHA-256 hex digest (16 hex chars) for system-prompt deduplication.
    public static func sha256Prefix(_ text: String) -> String {
        let digest = SHA256.hash(data: Data(text.utf8))
        return digest.prefix(8).map { String(format: "%02x", $0) }.joined()
    }

    private static func truncateForTrace(_ text: String, maxChars: Int) -> String {
        guard text.count > maxChars else { return text }
        let omitted = text.count - maxChars
        return "\(text.prefix(maxChars))… [truncated \(omitted) chars]"
    }

    private func ensureLLMTraceFileLocked() -> URL? {
        if let active = activeLLMTraceFileURL {
            if !activeLLMTraceInitialized {
                createPrivateFile(at: active)
                createPrivateFile(at: latestLLMTraceURL)
                activeLLMTraceInitialized = true
                lastLLMTraceFileURL = active
                pruneLLMTraceFilesLocked()
                writeLLMEventLocked(stage: "llm.session.start", to: active, fields: [
                    "session_id": sessionMetrics.sessionID,
                    "label": sessionMetrics.label,
                    "backend": sessionMetrics.backend
                ])
            }
            return active
        }
        // Allow post-call sync (which runs right after endSessionTrace) to append to the just-ended session trace.
        if let previous = lastLLMTraceFileURL, FileManager.default.fileExists(atPath: previous.path) {
            return previous
        }
        // Standalone LLM call outside a tracked call session: create a standalone trace file.
        let now = Date()
        let fmt = DateFormatter()
        fmt.locale = Locale(identifier: "en_US_POSIX")
        fmt.dateFormat = "yyyy-MM-dd_HH-mm-ss"
        let id = String(UUID().uuidString.prefix(8).lowercased())
        let url = sessionsDirectoryURL.appendingPathComponent("\(fmt.string(from: now))_\(id)-llm.jsonl")
        createPrivateFile(at: url)
        createPrivateFile(at: latestLLMTraceURL)
        lastLLMTraceFileURL = url
        pruneLLMTraceFilesLocked()
        return url
    }

    private func createPrivateFile(at url: URL) {
        let fm = FileManager.default
        if fm.fileExists(atPath: url.path) {
            try? Data().write(to: url, options: .atomic)
        } else {
            fm.createFile(atPath: url.path, contents: Data(), attributes: [.posixPermissions: 0o600])
        }
        try? fm.setAttributes([.posixPermissions: 0o600], ofItemAtPath: url.path)
    }

    private func writeLLMEventLocked(stage: String, to targetURL: URL, fields: [String: Any]) {
        var obj = fields
        obj["ts"] = isoFormatter.string(from: Date())
        obj["stage"] = stage
        guard var data = try? JSONSerialization.data(withJSONObject: obj, options: [.sortedKeys]) else {
            return
        }
        data.append(0x0A)
        appendBytes(data, to: targetURL, privatePermissions: true)
        appendBytes(data, to: latestLLMTraceURL, privatePermissions: true)
    }

    private func appendFileLocked(level: String, category: String, message: String) {
        let timestamp = isoFormatter.string(from: Date())
        let line = "\(timestamp) [\(level)] [\(category)] \(message)\n"
        rotateLogIfNeededLocked()
        appendBytes(Data(line.utf8), to: logFileURL)
    }

    /// Rotates `cue.log` -> `cue.log.1` -> `cue.log.2` (dropping older archives) once `cue.log` exceeds `maxLogFileBytes`.
    private func rotateLogIfNeededLocked() {
        let fm = FileManager.default
        guard let attrs = try? fm.attributesOfItem(atPath: logFileURL.path),
              let size = attrs[.size] as? UInt64,
              size > maxLogFileBytes else {
            return
        }

        let legacyArchive = logsDirectoryURL.appendingPathComponent("cue.prev.log")
        if fm.fileExists(atPath: legacyArchive.path) {
            try? fm.removeItem(at: legacyArchive)
        }

        guard maxArchivedLogs > 0 else {
            try? fm.removeItem(at: logFileURL)
            return
        }

        let oldestArchive = logsDirectoryURL.appendingPathComponent("cue.log.\(maxArchivedLogs)")
        if fm.fileExists(atPath: oldestArchive.path) {
            try? fm.removeItem(at: oldestArchive)
        }

        if maxArchivedLogs > 1 {
            for index in stride(from: maxArchivedLogs - 1, through: 1, by: -1) {
                let source = logsDirectoryURL.appendingPathComponent("cue.log.\(index)")
                let destination = logsDirectoryURL.appendingPathComponent("cue.log.\(index + 1)")
                if fm.fileExists(atPath: source.path) {
                    if fm.fileExists(atPath: destination.path) {
                        try? fm.removeItem(at: destination)
                    }
                    try? fm.moveItem(at: source, to: destination)
                }
            }
        }

        let firstArchive = logsDirectoryURL.appendingPathComponent("cue.log.1")
        if fm.fileExists(atPath: firstArchive.path) {
            try? fm.removeItem(at: firstArchive)
        }
        try? fm.moveItem(at: logFileURL, to: firstArchive)
    }

    /// Prunes regular `sessions/*.jsonl` (excluding `*-llm.jsonl`) to keep at most `maxSessionFiles`.
    private func pruneSessionFilesLocked() {
        pruneFilesInSessionsLocked(
            matching: { $0.pathExtension == "jsonl" && !$0.lastPathComponent.hasSuffix("-llm.jsonl") },
            maxCount: maxSessionFiles,
            protectedURL: activeSessionFileURL
        )
    }

    /// Prunes `sessions/*-llm.jsonl` to keep at most `maxLLMTraceFiles`.
    private func pruneLLMTraceFilesLocked() {
        pruneFilesInSessionsLocked(
            matching: { $0.lastPathComponent.hasSuffix("-llm.jsonl") },
            maxCount: maxLLMTraceFiles,
            protectedURL: activeLLMTraceFileURL ?? lastLLMTraceFileURL
        )
    }

    private func pruneFilesInSessionsLocked(
        matching predicate: (URL) -> Bool,
        maxCount: Int,
        protectedURL: URL?
    ) {
        let fm = FileManager.default
        let resourceKeys: Set<URLResourceKey> = [.isRegularFileKey, .contentModificationDateKey, .creationDateKey]
        guard let entries = try? fm.contentsOfDirectory(
            at: sessionsDirectoryURL,
            includingPropertiesForKeys: Array(resourceKeys),
            options: [.skipsHiddenFiles]
        ) else {
            return
        }

        var files: [(url: URL, modifiedAt: Date)] = []
        for url in entries where predicate(url) {
            let values = try? url.resourceValues(forKeys: resourceKeys)
            guard values?.isRegularFile != false else { continue }
            let timestamp = values?.contentModificationDate ?? values?.creationDate ?? .distantPast
            files.append((url: url, modifiedAt: timestamp))
        }

        guard files.count > maxCount else { return }

        files.sort { lhs, rhs in
            if lhs.modifiedAt != rhs.modifiedAt {
                return lhs.modifiedAt > rhs.modifiedAt
            }
            return lhs.url.lastPathComponent > rhs.url.lastPathComponent
        }

        let activePath = protectedURL?.standardizedFileURL.path
        let activePresent = activePath.map { path in
            files.contains { $0.url.standardizedFileURL.path == path }
        } ?? false
        let nonActiveBudget = max(0, maxCount - (activePresent ? 1 : 0))

        var keptNonActive = 0
        for item in files {
            if item.url.standardizedFileURL.path == activePath {
                continue
            }
            if keptNonActive < nonActiveBudget {
                keptNonActive += 1
            } else {
                try? fm.removeItem(at: item.url)
            }
        }
    }

    private func writeEventLocked(stage: String, fields: [String: Any]) {
        guard let sessionURL = activeSessionFileURL else { return }
        var obj = fields
        obj["ts"] = isoFormatter.string(from: Date())
        obj["stage"] = stage
        guard var data = try? JSONSerialization.data(withJSONObject: obj, options: [.sortedKeys]) else {
            return
        }
        data.append(0x0A)
        appendBytes(data, to: sessionURL)
        appendBytes(data, to: latestSessionURL)
    }

    private func appendBytes(_ data: Data, to url: URL, privatePermissions: Bool = false) {
        let fm = FileManager.default
        if fm.fileExists(atPath: url.path),
           let handle = try? FileHandle(forWritingTo: url) {
            defer { try? handle.close() }
            _ = try? handle.seekToEnd()
            try? handle.write(contentsOf: data)
        } else {
            try? data.write(to: url, options: .atomic)
            if privatePermissions {
                try? fm.setAttributes([.posixPermissions: 0o600], ofItemAtPath: url.path)
            }
        }
    }

    private func formatSummaryLocked(totalSeconds: Int) -> String {
        func stat(_ values: [Int]) -> String {
            guard !values.isEmpty else { return "n=0" }
            let p50 = Self.percentile(values, 0.50) ?? 0
            let maxV = values.max() ?? 0
            return "n=\(values.count) p50=\(p50)ms max=\(maxV)ms"
        }
        return "SESSION SUMMARY (\(totalSeconds)s) | tier0(\(stat(sessionMetrics.tier0DurationsMs))) | tier1(\(stat(sessionMetrics.tier1DurationsMs))) | warm(\(stat(sessionMetrics.warmWorkerDurationsMs))) | parallel(\(stat(sessionMetrics.parallelWorkerDurationsMs))) | e2e_card(\(stat(sessionMetrics.utteranceToCardMs))) | tools=\(sessionMetrics.toolCallsCount) tool_errs=\(sessionMetrics.toolErrorsCount) denials=\(sessionMetrics.permissionDenialsCount) dropped_stt=\(sessionMetrics.droppedTranscriptCount)"
    }

    private static func percentile(_ values: [Int], _ p: Double) -> Int? {
        guard !values.isEmpty else { return nil }
        let sorted = values.sorted()
        let idx = min(sorted.count - 1, max(0, Int(Double(sorted.count - 1) * p)))
        return sorted[idx]
    }
}
