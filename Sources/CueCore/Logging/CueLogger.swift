import Foundation
import os

/// Structured diagnostic & performance logger writing to:
/// 1. Apple Unified Logging (`os.Logger`, subsystem `com.cueapp.Cue`)
/// 2. Human-readable rotating log at `~/Library/Logs/Cue/cue.log`
///    (rotates `cue.log` -> `cue.log.1` -> `cue.log.2` when exceeding 10 MB)
/// 3. Per-session JSONL waterfall trace at `~/Library/Logs/Cue/sessions/<timestamp>.jsonl`
///    (pruned to keep the most recent 30 sessions, mirrored to `~/Library/Logs/Cue/latest-session.jsonl`).
public final class CueLogger: @unchecked Sendable {
    public static let defaultMaxLogFileBytes: UInt64 = 10 * 1024 * 1024
    public static let defaultMaxArchivedLogs: Int = 2
    public static let defaultMaxSessionFiles: Int = 30

    public static let shared = CueLogger()

    private let osLog = Logger(subsystem: "com.cueapp.Cue", category: "runtime")
    private let queue = DispatchQueue(label: "com.cueapp.Cue.logger", qos: .utility)
    private let logsDirectoryURL: URL
    private let sessionsDirectoryURL: URL
    private let logFileURL: URL
    private let latestSessionURL: URL
    private let maxLogFileBytes: UInt64
    private let maxArchivedLogs: Int
    private let maxSessionFiles: Int
    private let isoFormatter: ISO8601DateFormatter

    // Mutated exclusively on `queue`
    private var activeSessionFileURL: URL?
    private var sessionMetrics = SessionMetricsAccumulator()

    private struct SessionMetricsAccumulator {
        var sessionID: String = ""
        var label: String = ""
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
            maxSessionFiles: Self.defaultMaxSessionFiles
        )
    }

    /// Creates a logger rooted at a custom directory with configurable rotation and retention limits.
    public init(
        logsDirectoryURL: URL,
        maxLogFileBytes: UInt64 = CueLogger.defaultMaxLogFileBytes,
        maxArchivedLogs: Int = CueLogger.defaultMaxArchivedLogs,
        maxSessionFiles: Int = CueLogger.defaultMaxSessionFiles
    ) {
        let sessionsDir = logsDirectoryURL.appendingPathComponent("sessions", isDirectory: true)
        try? FileManager.default.createDirectory(at: sessionsDir, withIntermediateDirectories: true)
        self.logsDirectoryURL = logsDirectoryURL
        self.sessionsDirectoryURL = sessionsDir
        self.logFileURL = logsDirectoryURL.appendingPathComponent("cue.log")
        self.latestSessionURL = logsDirectoryURL.appendingPathComponent("latest-session.jsonl")
        self.maxLogFileBytes = max(1, maxLogFileBytes)
        self.maxArchivedLogs = max(0, maxArchivedLogs)
        self.maxSessionFiles = max(1, maxSessionFiles)
        self.isoFormatter = ISO8601DateFormatter()
        self.isoFormatter.formatOptions = [.withInternetDateTime, .withFractionalSeconds]

        queue.async { [self] in
            rotateLogIfNeededLocked()
            pruneSessionFilesLocked()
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
        let filename = "\(fmt.string(from: now))_\(sessionID).jsonl"

        queue.async { [self] in
            let url = sessionsDirectoryURL.appendingPathComponent(filename)
            activeSessionFileURL = url
            sessionMetrics = SessionMetricsAccumulator(sessionID: sessionID, label: label, startedAt: now)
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
            activeSessionFileURL = nil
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

        // Remove legacy pre-rotation archive if present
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

    /// Prunes `sessions/*.jsonl` to keep at most the `maxSessionFiles` most recent session traces.
    private func pruneSessionFilesLocked() {
        let fm = FileManager.default
        let resourceKeys: Set<URLResourceKey> = [.isRegularFileKey, .contentModificationDateKey, .creationDateKey]
        guard let entries = try? fm.contentsOfDirectory(
            at: sessionsDirectoryURL,
            includingPropertiesForKeys: Array(resourceKeys),
            options: [.skipsHiddenFiles]
        ) else {
            return
        }

        var sessionFiles: [(url: URL, modifiedAt: Date)] = []
        for url in entries where url.pathExtension == "jsonl" {
            let values = try? url.resourceValues(forKeys: resourceKeys)
            guard values?.isRegularFile != false else { continue }
            let timestamp = values?.contentModificationDate ?? values?.creationDate ?? .distantPast
            sessionFiles.append((url: url, modifiedAt: timestamp))
        }

        guard sessionFiles.count > maxSessionFiles else { return }

        sessionFiles.sort { lhs, rhs in
            if lhs.modifiedAt != rhs.modifiedAt {
                return lhs.modifiedAt > rhs.modifiedAt
            }
            return lhs.url.lastPathComponent > rhs.url.lastPathComponent
        }

        let activePath = activeSessionFileURL?.standardizedFileURL.path
        let activePresent = activePath.map { path in
            sessionFiles.contains { $0.url.standardizedFileURL.path == path }
        } ?? false
        let nonActiveBudget = max(0, maxSessionFiles - (activePresent ? 1 : 0))

        var keptNonActive = 0
        for item in sessionFiles {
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

    private func appendBytes(_ data: Data, to url: URL) {
        if FileManager.default.fileExists(atPath: url.path),
           let handle = try? FileHandle(forWritingTo: url) {
            defer { try? handle.close() }
            _ = try? handle.seekToEnd()
            try? handle.write(contentsOf: data)
        } else {
            try? data.write(to: url, options: .atomic)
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
