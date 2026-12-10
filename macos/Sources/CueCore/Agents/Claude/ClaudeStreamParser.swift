import Foundation

/// Stream-JSON NDJSON parsing and bounded line-buffering utilities shared by
/// one-shot `ClaudeCLIBackend` runs and long-lived `ClaudePersistentSession` turns.
enum ClaudeStreamParser {
    /// Decodes a single `stream-json` NDJSON line into its top-level JSON dictionary and event type.
    static func decodeJSONLine(_ line: String) -> (object: [String: Any], type: String)? {
        let trimmed = line.trimmingCharacters(in: .whitespacesAndNewlines)
        guard trimmed.hasPrefix("{"),
              let data = trimmed.data(using: .utf8),
              let obj = try? JSONSerialization.jsonObject(with: data) as? [String: Any],
              let type = obj["type"] as? String else {
            return nil
        }
        return (obj, type)
    }

    /// Extracts concatenated non-empty assistant text blocks from an `"assistant"` event payload.
    static func extractAssistantTexts(from object: [String: Any]) -> [String] {
        guard let message = object["message"] as? [String: Any],
              let content = message["content"] as? [[String: Any]] else {
            return []
        }
        var texts: [String] = []
        for block in content {
            if (block["type"] as? String) == "text",
               let text = block["text"] as? String,
               !text.isEmpty {
                texts.append(text)
            }
        }
        return texts
    }

    /// Parses Claude Code `stream-json` NDJSON lines into final assistant text, session ID, tool trace,
    /// and speed/token telemetry.
    static func parseStreamJSONLines(
        _ lines: [String]
    ) -> (finalText: String, sessionID: String?, toolActivity: [String], telemetry: AgentTelemetry) {
        var resultText: String?
        var assistantTexts: [String] = []
        var sessionID: String?
        var tools: [String] = []
        var toolErrors: [String] = []
        var apiMs: Int?
        var ttftMs: Int?
        var numTurns = 0
        var inputTokens = 0
        var cacheReadTokens = 0
        var cacheCreationTokens = 0
        var outputTokens = 0
        var permissionDenials: [String] = []
        var modelName: String?
        var resultSubtype: String?

        for line in lines {
            guard let (obj, type) = decodeJSONLine(line) else {
                continue
            }

            if sessionID == nil, let sid = obj["session_id"] as? String {
                sessionID = sid
            }

            switch type {
            case "result":
                if let sub = obj["subtype"] as? String, !sub.isEmpty {
                    resultSubtype = sub
                }
                if let res = obj["result"] as? String, !res.isEmpty {
                    resultText = res
                }
                if let v = obj["duration_api_ms"] as? Int { apiMs = v }
                if let v = obj["ttft_ms"] as? Int { ttftMs = v }
                if let v = obj["num_turns"] as? Int { numTurns = v }
                if let usage = obj["usage"] as? [String: Any] {
                    inputTokens = usage["input_tokens"] as? Int ?? inputTokens
                    cacheReadTokens = usage["cache_read_input_tokens"] as? Int ?? cacheReadTokens
                    cacheCreationTokens = usage["cache_creation_input_tokens"] as? Int ?? cacheCreationTokens
                    outputTokens = usage["output_tokens"] as? Int ?? outputTokens
                }
                if let modelUsage = obj["modelUsage"] as? [String: Any], let firstModel = modelUsage.keys.first {
                    modelName = firstModel
                }
                if let denials = obj["permission_denials"] as? [[String: Any]] {
                    for d in denials {
                        let tool = d["tool_name"] as? String ?? "tool"
                        let cmd = (d["tool_input"] as? [String: Any])?["command"] as? String ?? ""
                        permissionDenials.append(cmd.isEmpty ? tool : "\(tool)(\(cmd.prefix(60)))")
                    }
                }
            case "assistant":
                if let message = obj["message"] as? [String: Any] {
                    if modelName == nil, let m = message["model"] as? String {
                        modelName = m
                    }
                    if let content = message["content"] as? [[String: Any]] {
                        for block in content {
                            let blockType = block["type"] as? String
                            if blockType == "text", let text = block["text"] as? String, !text.isEmpty {
                                assistantTexts.append(text)
                            } else if blockType == "tool_use", let name = block["name"] as? String {
                                tools.append(name)
                            }
                        }
                    }
                }
            case "user":
                if let message = obj["message"] as? [String: Any],
                   let content = message["content"] as? [[String: Any]] {
                    for block in content where (block["type"] as? String) == "tool_result" {
                        if (block["is_error"] as? Bool) == true {
                            let snippet = (block["content"] as? String ?? "error")
                                .replacingOccurrences(of: "\n", with: " ")
                                .prefix(120)
                            toolErrors.append(String(snippet))
                        }
                    }
                }
            default:
                break
            }
        }

        let finalText = (resultText ?? assistantTexts.joined(separator: "\n"))
            .trimmingCharacters(in: .whitespacesAndNewlines)
        let telemetry = AgentTelemetry(
            apiMs: apiMs,
            ttftMs: ttftMs,
            numTurns: numTurns,
            inputTokens: inputTokens,
            cacheReadTokens: cacheReadTokens,
            cacheCreationTokens: cacheCreationTokens,
            outputTokens: outputTokens,
            permissionDenials: permissionDenials,
            toolErrors: toolErrors,
            modelName: modelName,
            resultSubtype: resultSubtype
        )
        return (finalText, sessionID, tools, telemetry)
    }
}

/// Thread-safe, bounded newline framer for long-lived `stream-json` pipes.
/// Protects against unbounded memory growth if a child emits an oversized line without `\n`.
final class ClaudeStreamLineBuffer: @unchecked Sendable {
    private let lock = NSLock()
    private let maxLineBytes: Int
    private var data = Data()
    private var droppingOversizedLine = false

    init(maxLineBytes: Int = SubprocessLimits.maxStdoutBytes) {
        self.maxLineBytes = maxLineBytes
    }

    func append(_ chunk: Data) -> [String] {
        lock.withLock {
            var emitted: [String] = []
            var cursor = chunk.startIndex

            while cursor < chunk.endIndex {
                if let nl = chunk[cursor...].firstIndex(of: 0x0A) {
                    if !droppingOversizedLine {
                        let slice = chunk[cursor..<nl]
                        if data.count + slice.count <= maxLineBytes {
                            data.append(slice)
                            if let str = String(data: data, encoding: .utf8) {
                                emitted.append(str)
                            }
                        }
                    }
                    data.removeAll(keepingCapacity: true)
                    droppingOversizedLine = false
                    cursor = chunk.index(after: nl)
                } else {
                    let tail = chunk[cursor...]
                    if !droppingOversizedLine {
                        if data.count + tail.count <= maxLineBytes {
                            data.append(tail)
                        } else {
                            data.removeAll(keepingCapacity: false)
                            droppingOversizedLine = true
                        }
                    }
                    break
                }
            }

            return emitted
        }
    }
}

/// Thread-safe rolling tail buffer for retaining recent stderr diagnostics in persistent sessions
/// without unbounded memory accumulation.
final class BoundedStderrTailBuffer: @unchecked Sendable {
    private let lock = NSLock()
    private let maxBytes: Int
    private var buffer = Data()

    init(maxBytes: Int = 8 * 1024) {
        self.maxBytes = maxBytes
    }

    func append(_ chunk: Data) {
        lock.withLock {
            guard !chunk.isEmpty else { return }
            if chunk.count >= maxBytes {
                buffer = Data(chunk.suffix(maxBytes))
                return
            }
            buffer.append(chunk)
            if buffer.count > maxBytes {
                buffer.removeFirst(buffer.count - maxBytes)
            }
        }
    }

    func snapshot() -> String {
        lock.withLock {
            (String(data: buffer, encoding: .utf8) ?? "").trimmingCharacters(in: .whitespacesAndNewlines)
        }
    }
}

extension ClaudeCLIBackend {
    /// Parses Claude Code `stream-json` NDJSON lines into final assistant text, session ID, tool trace, and rich speed telemetry.
    public static func parseStreamJSONLines(
        _ lines: [String]
    ) -> (finalText: String, sessionID: String?, toolActivity: [String], telemetry: AgentTelemetry) {
        ClaudeStreamParser.parseStreamJSONLines(lines)
    }
}
