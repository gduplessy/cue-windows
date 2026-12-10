import Foundation

/// Runs OpenAI Codex CLI (`codex exec --json`) using the user's existing logged-in Codex subscription.
/// Enforces `--sandbox read-only` during live calls and supports `--search` for live web lookup.
public final class CodexCLIBackend: AgentBackend, @unchecked Sendable {
    public let name = "Codex CLI"
    private let cliPathOverride: String

    public init(cliPathOverride: String = "") {
        self.cliPathOverride = cliPathOverride
    }

    public func run(
        _ request: AgentRunRequest,
        onStatus: (@Sendable (String) -> Void)? = nil
    ) async throws -> AgentRunResponse {
        guard let executable = CLIEnvironment.resolveExecutable(named: "codex", overridePath: cliPathOverride) else {
            throw AgentBackendError.cliNotFound("codex")
        }

        var args = ["exec", "--json", "--skip-git-repo-check"]

        if request.readOnly {
            args += ["--sandbox", "read-only"]
        } else {
            args += ["--sandbox", "workspace-write"]
        }

        if let model = request.model, !model.isEmpty {
            args += ["-m", model]
        }

        if request.allowTools && request.allowWebSearch {
            args.append("--search")
        }

        let combinedPrompt: String
        if request.systemPrompt.isEmpty {
            combinedPrompt = request.prompt
        } else {
            combinedPrompt = """
            <SYSTEM_INSTRUCTIONS>
            \(request.systemPrompt)
            </SYSTEM_INSTRUCTIONS>

            \(request.prompt)
            """
        }
        args.append(combinedPrompt)

        let startedAt = Date()
        let output = try await SubprocessRunner.run(
            executable: executable,
            arguments: args,
            workingDirectory: request.workingDirectory,
            timeoutSeconds: request.timeoutSeconds,
            onLine: { line in
                if let status = Self.extractStatus(from: line) {
                    onStatus?(status)
                }
            }
        )

        if output.stdoutTruncated || output.stderrTruncated {
            CueLogger.shared.warn(
                "codex",
                "[\(request.role.rawValue)] Output capped (stdoutTruncated=\(output.stdoutTruncated), stderrTruncated=\(output.stderrTruncated))"
            )
        }

        let parsed = Self.parseCodexJSONL(output.stdoutLines)
        let durationMs = Int(Date().timeIntervalSince(startedAt) * 1000)

        CueLogger.shared.info(
            "codex",
            "[\(request.role.rawValue)] wall=\(durationMs)ms tools=\(parsed.toolActivity.count)"
        )

        if CueLogger.shared.isLLMTraceEnabled {
            var traceMeta: [String: String] = [
                "exit_code": String(output.exitCode),
                "tools": String(parsed.toolActivity.count)
            ]
            if let tid = parsed.threadID {
                traceMeta["thread_id"] = tid
            }
            if output.exitCode != 0 && !output.stderr.isEmpty {
                traceMeta["stderr"] = String(output.stderr.prefix(1_000))
            }
            CueLogger.shared.recordLLMExchange(
                role: request.role.rawValue,
                backend: "codex",
                model: request.model ?? "",
                systemPrompt: request.systemPrompt,
                prompt: request.prompt,
                response: parsed.finalText,
                durationMs: durationMs,
                metadata: traceMeta
            )
        }

        if output.exitCode != 0 && parsed.finalText.isEmpty {
            CueLogger.shared.error("codex", "[\(request.role.rawValue)] exit=\(output.exitCode) stderr=\(output.stderr.prefix(240))")
            throw AgentBackendError.nonZeroExit(output.exitCode, output.stderr)
        }
        guard !parsed.finalText.isEmpty else {
            throw AgentBackendError.emptyOutput
        }

        return AgentRunResponse(
            text: parsed.finalText,
            sessionID: parsed.threadID,
            toolActivity: parsed.toolActivity,
            durationMs: durationMs,
            backendName: name
        )
    }

    /// Parses `codex exec --json` JSONL events into final agent message text, thread ID, and tool activity.
    public static func parseCodexJSONL(_ lines: [String]) -> (finalText: String, threadID: String?, toolActivity: [String]) {
        var threadID: String?
        var messages: [String] = []
        var tools: [String] = []

        for line in lines {
            let trimmed = line.trimmingCharacters(in: .whitespacesAndNewlines)
            guard trimmed.hasPrefix("{"),
                  let data = trimmed.data(using: .utf8),
                  let obj = try? JSONSerialization.jsonObject(with: data) as? [String: Any],
                  let type = obj["type"] as? String else {
                continue
            }

            if type == "thread.started", let tid = obj["thread_id"] as? String {
                threadID = tid
            } else if type == "item.completed", let item = obj["item"] as? [String: Any] {
                let itemType = item["type"] as? String ?? ""
                if itemType == "agent_message", let text = item["text"] as? String, !text.isEmpty {
                    messages.append(text)
                } else if itemType == "command_execution", let cmd = item["command"] as? String {
                    tools.append("cmd: \(cmd.prefix(40))")
                } else if itemType == "mcp_tool_call", let tool = item["tool"] as? String {
                    tools.append(tool)
                }
            }
        }

        let finalText = (messages.last ?? "").trimmingCharacters(in: .whitespacesAndNewlines)
        return (finalText, threadID, tools)
    }

    private static func extractStatus(from line: String) -> String? {
        let trimmed = line.trimmingCharacters(in: .whitespacesAndNewlines)
        guard trimmed.hasPrefix("{"),
              let data = trimmed.data(using: .utf8),
              let obj = try? JSONSerialization.jsonObject(with: data) as? [String: Any],
              (obj["type"] as? String) == "item.started",
              let item = obj["item"] as? [String: Any] else {
            return nil
        }

        let itemType = item["type"] as? String ?? ""
        if itemType == "command_execution" {
            return "Searching local tools…"
        } else if itemType == "web_search" {
            return "Searching web…"
        } else if itemType == "mcp_tool_call", let tool = item["tool"] as? String {
            return "Using \(tool)…"
        }
        return nil
    }
}
