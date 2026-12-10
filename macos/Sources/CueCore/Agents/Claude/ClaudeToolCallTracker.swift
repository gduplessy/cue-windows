import Foundation

/// Tracks individual `tool_use` -> `tool_result` durations and errors from Claude `stream-json` lines
/// so every slow command or failing CLI (e.g. exitCode 4, timeout, auth error) is immediately visible in `cue.log`.
/// When `CueLogger.shared.isLLMTraceEnabled` is `true`, also captures full bounded tool inputs and outputs
/// for per-session LLM retro traces.
final class ClaudeToolCallTracker: @unchecked Sendable {
    private let label: String
    private let lock = NSLock()
    private var inFlight: [String: (name: String, summary: String, fullInput: String, startedAt: Date)] = [:]
    private var completedTraceEntries: [LLMToolTraceEntry] = []

    init(label: String) {
        self.label = label
    }

    func snapshotTraceEntries() -> [LLMToolTraceEntry] {
        lock.withLock { completedTraceEntries }
    }

    func observeLine(_ line: String) -> String? {
        guard let (obj, type) = ClaudeStreamParser.decodeJSONLine(line) else {
            return nil
        }

        if type == "assistant",
           let message = obj["message"] as? [String: Any],
           let content = message["content"] as? [[String: Any]] {
            let captureFull = CueLogger.shared.isLLMTraceEnabled
            var latestStatus: String?
            for block in content where (block["type"] as? String) == "tool_use" {
                let id = block["id"] as? String ?? UUID().uuidString
                let name = block["name"] as? String ?? "tool"
                let inputObj = block["input"] as? [String: Any]
                let summary = Self.summarizeInput(name: name, input: inputObj)
                let fullInput = captureFull ? Self.formatFullInput(inputObj) : ""
                lock.withLock {
                    inFlight[id] = (name: name, summary: summary, fullInput: fullInput, startedAt: Date())
                }
                CueLogger.shared.info("tool", "[\(label)] start \(name)\(summary.isEmpty ? "" : "(\(summary))")")
                latestStatus = "Using \(name)…"
            }
            return latestStatus
        }

        if type == "user",
           let message = obj["message"] as? [String: Any],
           let content = message["content"] as? [[String: Any]] {
            let captureFull = CueLogger.shared.isLLMTraceEnabled
            for block in content where (block["type"] as? String) == "tool_result" {
                let id = block["tool_use_id"] as? String ?? ""
                let isError = (block["is_error"] as? Bool) == true
                let meta = lock.withLock { inFlight.removeValue(forKey: id) }
                let durationMs = meta.map { Int(Date().timeIntervalSince($0.startedAt) * 1000) } ?? 0
                let toolDesc = meta.map { "\($0.name)\($0.summary.isEmpty ? "" : "(\($0.summary))")" } ?? "tool"
                let rawOutputText = (isError || captureFull) ? Self.extractResultText(block["content"], preserveNewlines: captureFull) : ""

                if isError {
                    let errPreview = rawOutputText.replacingOccurrences(of: "\n", with: " ").prefix(160)
                    CueLogger.shared.warn("tool", "[\(label)] FAIL \(toolDesc) in \(durationMs)ms: \(errPreview)")
                } else {
                    CueLogger.shared.info("tool", "[\(label)] done \(toolDesc) in \(durationMs)ms")
                }

                if captureFull {
                    let entry = LLMToolTraceEntry(
                        tool: meta?.name ?? "unknown",
                        input: meta?.fullInput.isEmpty == false ? (meta?.fullInput ?? "") : (meta?.summary ?? ""),
                        output: String(rawOutputText.prefix(CueLogger.defaultMaxToolOutputChars)),
                        durationMs: durationMs,
                        isError: isError
                    )
                    lock.withLock {
                        completedTraceEntries.append(entry)
                    }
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

    private static func formatFullInput(_ input: [String: Any]?) -> String {
        guard let input, !input.isEmpty else { return "" }
        if let cmd = input["command"] as? String {
            return String(cmd.prefix(CueLogger.defaultMaxToolInputChars))
        }
        if let data = try? JSONSerialization.data(withJSONObject: input, options: [.sortedKeys]),
           let json = String(data: data, encoding: .utf8) {
            return String(json.prefix(CueLogger.defaultMaxToolInputChars))
        }
        return ""
    }

    private static func extractResultText(_ raw: Any?, preserveNewlines: Bool = false) -> String {
        let joined: String
        if let s = raw as? String {
            joined = s
        } else if let arr = raw as? [[String: Any]] {
            joined = arr.compactMap { $0["text"] as? String }.joined(separator: "\n")
        } else {
            return ""
        }
        return preserveNewlines ? joined : joined.replacingOccurrences(of: "\n", with: " ")
    }
}
