import Foundation

/// Tracks individual `tool_use` -> `tool_result` durations and errors from Claude `stream-json` lines
/// so every slow command or failing CLI (e.g. exitCode 4, timeout, auth error) is immediately visible in `cue.log`.
final class ClaudeToolCallTracker: @unchecked Sendable {
    private let label: String
    private let lock = NSLock()
    private var inFlight: [String: (name: String, summary: String, startedAt: Date)] = [:]

    init(label: String) {
        self.label = label
    }

    func observeLine(_ line: String) -> String? {
        guard let (obj, type) = ClaudeStreamParser.decodeJSONLine(line) else {
            return nil
        }

        if type == "assistant",
           let message = obj["message"] as? [String: Any],
           let content = message["content"] as? [[String: Any]] {
            var latestStatus: String?
            for block in content where (block["type"] as? String) == "tool_use" {
                let id = block["id"] as? String ?? UUID().uuidString
                let name = block["name"] as? String ?? "tool"
                let summary = Self.summarizeInput(name: name, input: block["input"] as? [String: Any])
                lock.withLock {
                    inFlight[id] = (name: name, summary: summary, startedAt: Date())
                }
                CueLogger.shared.info("tool", "[\(label)] start \(name)\(summary.isEmpty ? "" : "(\(summary))")")
                latestStatus = "Using \(name)…"
            }
            return latestStatus
        }

        if type == "user",
           let message = obj["message"] as? [String: Any],
           let content = message["content"] as? [[String: Any]] {
            for block in content where (block["type"] as? String) == "tool_result" {
                let id = block["tool_use_id"] as? String ?? ""
                let isError = (block["is_error"] as? Bool) == true
                let meta = lock.withLock { inFlight.removeValue(forKey: id) }
                let durationMs = meta.map { Int(Date().timeIntervalSince($0.startedAt) * 1000) } ?? 0
                let toolDesc = meta.map { "\($0.name)\($0.summary.isEmpty ? "" : "(\($0.summary))")" } ?? "tool"

                if isError {
                    let errPreview = Self.extractResultText(block["content"]).prefix(160)
                    CueLogger.shared.warn("tool", "[\(label)] FAIL \(toolDesc) in \(durationMs)ms: \(errPreview)")
                } else {
                    CueLogger.shared.info("tool", "[\(label)] done \(toolDesc) in \(durationMs)ms")
                }
                CueLogger.shared.recordMetric(
                    stage: "tool.result",
                    durationMs: durationMs,
                    toolErrors: isError ? 1 : 0,
                    fields: [
                        "owner": label,
                        "tool": meta?.name ?? "unknown",
                        "summary": meta?.summary ?? "",
                        "is_error": isError ? "true" : "false"
                    ]
                )
            }
        }
        return nil
    }

    private static func summarizeInput(name: String, input: [String: Any]?) -> String {
        guard let input else { return "" }
        if let cmd = input["command"] as? String {
            return String(cmd.replacingOccurrences(of: "\n", with: " ").prefix(80))
        }
        if let query = input["query"] as? String {
            return String(query.prefix(60))
        }
        if let pattern = input["pattern"] as? String {
            return String(pattern.prefix(50))
        }
        if let path = input["file_path"] as? String ?? input["path"] as? String {
            return URL(fileURLWithPath: path).lastPathComponent
        }
        if let skill = input["skill"] as? String {
            return skill
        }
        return ""
    }

    private static func extractResultText(_ raw: Any?) -> String {
        if let s = raw as? String {
            return s.replacingOccurrences(of: "\n", with: " ")
        }
        if let arr = raw as? [[String: Any]] {
            return arr.compactMap { $0["text"] as? String }
                .joined(separator: " ")
                .replacingOccurrences(of: "\n", with: " ")
        }
        return ""
    }
}
