import Foundation
import Testing
@testable import CueCore

@Suite("Launch Spec, Backends, Process Registry & Logging")
struct LaunchSpecAndBackendsTests {

    @Test("Claude stream-json parser extracts result, session ID, tools, and speed telemetry")
    func claudeStreamParser() {
        let lines = [
            #"{"type":"system","subtype":"init","session_id":"sess-123"}"#,
            #"{"type":"assistant","session_id":"sess-123","message":{"model":"claude-haiku-4-5","content":[{"type":"tool_use","id":"t1","name":"Read"},{"type":"text","text":"Working..."}]}}"#,
            #"{"type":"user","session_id":"sess-123","message":{"role":"user","content":[{"type":"tool_result","tool_use_id":"t1","is_error":true,"content":"exitCode 4: missing db"}]}}"#,
            #"{"type":"result","session_id":"sess-123","duration_api_ms":1120,"ttft_ms":430,"num_turns":2,"usage":{"input_tokens":12,"cache_read_input_tokens":8100,"cache_creation_input_tokens":200,"output_tokens":45},"permission_denials":[{"tool_name":"Bash","tool_input":{"command":"cal-cli list"}}],"result":"{\"should_speak\":false,\"tip\":null,\"research_requests\":[]}"}"#
        ]
        let parsed = ClaudeCLIBackend.parseStreamJSONLines(lines)
        #expect(parsed.sessionID == "sess-123")
        #expect(parsed.toolActivity == ["Read"])
        #expect(parsed.finalText.contains("should_speak"))
        #expect(parsed.telemetry.apiMs == 1120)
        #expect(parsed.telemetry.ttftMs == 430)
        #expect(parsed.telemetry.numTurns == 2)
        #expect(parsed.telemetry.cacheReadTokens == 8100)
        #expect(parsed.telemetry.toolErrors.count == 1)
        #expect(parsed.telemetry.permissionDenials.count == 1)
        #expect(parsed.telemetry.resultSubtype == nil)
        #expect(!parsed.telemetry.hitMaxTurns)
        #expect(!parsed.telemetry.compactLogSummary.contains("MAX_TURNS"))
    }

    @Test("Claude stream-json parser detects error_max_turns subtype and flags MAX_TURNS in compactLogSummary")
    func claudeStreamParserMaxTurnsSubtype() {
        let lines = [
            #"{"type":"system","subtype":"init","session_id":"sess-max-1"}"#,
            #"{"type":"assistant","session_id":"sess-max-1","message":{"model":"claude-sonnet-4-5","content":[{"type":"tool_use","id":"t1","name":"Read"}]}}"#,
            #"{"type":"result","subtype":"error_max_turns","session_id":"sess-max-1","duration_api_ms":3420,"ttft_ms":510,"num_turns":10,"usage":{"input_tokens":20,"cache_read_input_tokens":12400,"cache_creation_input_tokens":150,"output_tokens":90}}"#
        ]
        let parsed = ClaudeCLIBackend.parseStreamJSONLines(lines)
        #expect(parsed.sessionID == "sess-max-1")
        #expect(parsed.telemetry.numTurns == 10)
        #expect(parsed.telemetry.resultSubtype == "error_max_turns")
        #expect(parsed.telemetry.hitMaxTurns)
        #expect(parsed.telemetry.compactLogSummary.contains("MAX_TURNS"))
        #expect(parsed.telemetry.compactLogSummary.hasSuffix(" MAX_TURNS"))
    }

    @Test("Codex JSONL parser extracts thread ID, tool activity, and final agent message")
    func codexJSONLParser() {
        let lines = [
            #"{"type":"thread.started","thread_id":"thread-abc"}"#,
            #"{"type":"item.completed","item":{"id":"item_1","type":"command_execution","command":"rg pricing docs/"}}"#,
            #"{"type":"item.completed","item":{"id":"item_2","type":"agent_message","text":"{\"found\":true,\"title\":\"Pricing\",\"bullets\":[\"$49/mo\"],\"context_fact\":\"Standard tier is $49/mo\"}"}}"#
        ]
        let parsed = CodexCLIBackend.parseCodexJSONL(lines)
        #expect(parsed.threadID == "thread-abc")
        #expect(parsed.toolActivity.count == 1)
        #expect(parsed.finalText.contains("$49/mo"))
    }

    @Test("ClaudeCLIBackend.buildLaunchSpec configures fast no-tools coach/preemptor, MCP-preserving worker, strict no-MCP worker, and post-call sync")
    func claudeCLILaunchSpecs() {
        func flagValue(_ flag: String, in args: [String]) -> String? {
            guard let idx = args.firstIndex(of: flag), idx + 1 < args.count else { return nil }
            return args[idx + 1]
        }

        // (a) No-tools fast persistent coach / one-shot preemptor
        let coachSpec = ClaudeCLIBackend.buildLaunchSpec(
            persistent: true,
            model: "claude-haiku-4-5",
            effort: "low",
            systemPrompt: "Fast coach system",
            allowTools: false,
            readOnly: true,
            allowWebSearch: false,
            maxTurns: 1,
            disableThinking: true,
            includeMCPServers: false,
            includeCloudMCPServers: false,
            includeUserSkills: false
        )
        #expect(coachSpec.environmentOverrides["MAX_THINKING_TOKENS"] == "0")
        #expect(flagValue("--settings", in: coachSpec.arguments) == #"{"alwaysThinkingEnabled":false}"#)
        #expect(flagValue("--system-prompt", in: coachSpec.arguments) == "Fast coach system")
        #expect(!coachSpec.arguments.contains("--append-system-prompt"))
        #expect(coachSpec.arguments.contains("--disable-slash-commands"))
        #expect(flagValue("--setting-sources", in: coachSpec.arguments) == "")
        #expect(flagValue("--max-turns", in: coachSpec.arguments) == "1")
        #expect(flagValue("--tools", in: coachSpec.arguments) == "")
        #expect(coachSpec.arguments.contains("--strict-mcp-config"))
        #expect(flagValue("--input-format", in: coachSpec.arguments) == "stream-json")
        #expect(!coachSpec.arguments.contains("--"))

        let preemptorSpec = ClaudeCLIBackend.buildLaunchSpec(
            persistent: false,
            model: "claude-haiku-4-5",
            effort: "low",
            systemPrompt: "Preemptor system",
            prompt: "Predict next questions",
            allowTools: false,
            readOnly: true,
            allowWebSearch: false,
            maxTurns: 1,
            disableThinking: true,
            includeMCPServers: false,
            includeCloudMCPServers: false,
            includeUserSkills: false
        )
        #expect(preemptorSpec.environmentOverrides["MAX_THINKING_TOKENS"] == "0")
        #expect(flagValue("--max-turns", in: preemptorSpec.arguments) == "1")
        #expect(preemptorSpec.arguments.suffix(2) == ["--", "Predict next questions"])

        // (b) MCP-preserving research worker (local MCPs kept, cloud MCPs disabled, ReportFindings blocked, NO --tools)
        let mcpWorkerSpec = ClaudeCLIBackend.buildLaunchSpec(
            persistent: false,
            model: "sonnet",
            effort: "low",
            systemPrompt: "Research system",
            prompt: "Look up Northwind pricing",
            allowTools: true,
            readOnly: true,
            allowWebSearch: true,
            maxTurns: 6,
            disableThinking: true,
            includeMCPServers: true,
            includeCloudMCPServers: false,
            includeUserSkills: true
        )
        #expect(mcpWorkerSpec.environmentOverrides["ENABLE_CLAUDEAI_MCP_SERVERS"] == "false")
        #expect(mcpWorkerSpec.environmentOverrides["MAX_THINKING_TOKENS"] == "0")
        #expect(!mcpWorkerSpec.arguments.contains("--tools"))
        #expect(!mcpWorkerSpec.arguments.contains("--strict-mcp-config"))
        #expect(flagValue("--max-turns", in: mcpWorkerSpec.arguments) == "6")
        #expect(flagValue("--append-system-prompt", in: mcpWorkerSpec.arguments) == "Research system")
        let disallowed = flagValue("--disallowedTools", in: mcpWorkerSpec.arguments) ?? ""
        #expect(disallowed.contains("ReportFindings"))
        #expect(disallowed.contains("Edit"))
        #expect(disallowed.contains("Write"))
        let allowed = flagValue("--allowedTools", in: mcpWorkerSpec.arguments) ?? ""
        #expect(allowed.contains("mcp__*"))
        #expect(allowed.contains("Skill"))
        #expect(allowed.contains("WebSearch"))

        // (c) Strict no-MCP research worker
        let strictNoMCPSpec = ClaudeCLIBackend.buildLaunchSpec(
            persistent: false,
            model: "sonnet",
            effort: "low",
            systemPrompt: "Fast local worker",
            prompt: "Search repo",
            allowTools: true,
            readOnly: true,
            allowWebSearch: true,
            maxTurns: 6,
            disableThinking: true,
            includeMCPServers: false,
            includeCloudMCPServers: false,
            includeUserSkills: false
        )
        #expect(strictNoMCPSpec.arguments.contains("--strict-mcp-config"))
        #expect(strictNoMCPSpec.arguments.contains("--disable-slash-commands"))
        #expect(strictNoMCPSpec.environmentOverrides["ENABLE_CLAUDEAI_MCP_SERVERS"] == nil)
        let strictTools = flagValue("--tools", in: strictNoMCPSpec.arguments) ?? ""
        #expect(strictTools == "Bash,Read,Grep,Glob,WebSearch,WebFetch")
        #expect(!strictTools.contains("ReportFindings"))

        // (d) Post-call sync preserves full tools, skills, cloud/local MCPs, and thinking
        let postCallSyncSpec = ClaudeCLIBackend.buildLaunchSpec(
            persistent: false,
            model: "sonnet",
            effort: "medium",
            systemPrompt: "Sync system",
            prompt: "Sync notes",
            allowTools: true,
            readOnly: false,
            allowWebSearch: false,
            disableThinking: false,
            includeMCPServers: true,
            includeCloudMCPServers: true,
            includeUserSkills: true
        )
        #expect(postCallSyncSpec.environmentOverrides.isEmpty)
        #expect(!postCallSyncSpec.arguments.contains("--settings"))
        let syncAllowed = flagValue("--allowedTools", in: postCallSyncSpec.arguments) ?? ""
        #expect(syncAllowed.contains("Edit"))
        #expect(syncAllowed.contains("Write"))
        #expect(syncAllowed.contains("Skill"))
        let syncDisallowed = flagValue("--disallowedTools", in: postCallSyncSpec.arguments) ?? ""
        #expect(syncDisallowed.contains("WebSearch"))
    }

    @Test("ManagedProcessRegistry tracks active count, unregisters cleanly, and terminates running child processes")
    func managedProcessRegistryLifecycle() throws {
        let registry = ManagedProcessRegistry()
        #expect(registry.activeCount == 0)

        // Register & unregister an unlaunched Process
        let idleProc = Process()
        registry.register(idleProc)
        #expect(registry.activeCount == 1)
        // Re-registering the same process is idempotent
        registry.register(idleProc)
        #expect(registry.activeCount == 1)
        registry.unregister(idleProc)
        #expect(registry.activeCount == 0)

        // Launch a real child process and confirm terminateAll() terminates it and clears the registry
        let liveProc = Process()
        liveProc.executableURL = URL(fileURLWithPath: "/bin/sleep")
        liveProc.arguments = ["30"]
        liveProc.standardOutput = Pipe()
        liveProc.standardError = Pipe()
        registry.register(liveProc)
        try liveProc.run()
        defer {
            if liveProc.isRunning {
                liveProc.terminate()
                liveProc.waitUntilExit()
            }
        }

        #expect(liveProc.isRunning)
        #expect(registry.activeCount == 1)

        registry.terminateAll()
        #expect(registry.activeCount == 0)

        liveProc.waitUntilExit()
        #expect(!liveProc.isRunning)
    }

    @Test("CueLogger rotates log files when exceeding maxLogFileBytes and caps archived count")
    func cueLoggerLogRotation() throws {
        let tempDir = URL(fileURLWithPath: NSTemporaryDirectory())
            .appendingPathComponent("cue-logger-rotation-\(UUID().uuidString)", isDirectory: true)
        defer { try? FileManager.default.removeItem(at: tempDir) }

        let logger = CueLogger(
            logsDirectoryURL: tempDir,
            maxLogFileBytes: 120,
            maxArchivedLogs: 2,
            maxSessionFiles: 5
        )

        let payload = String(repeating: "x", count: 90)
        for idx in 1...8 {
            logger.info("test", "entry-\(idx) \(payload)")
        }
        logger.flush()

        let fm = FileManager.default
        let activeLog = tempDir.appendingPathComponent("cue.log")
        let archive1 = tempDir.appendingPathComponent("cue.log.1")
        let archive2 = tempDir.appendingPathComponent("cue.log.2")
        let archive3 = tempDir.appendingPathComponent("cue.log.3")

        #expect(fm.fileExists(atPath: activeLog.path))
        #expect(fm.fileExists(atPath: archive1.path))
        #expect(fm.fileExists(atPath: archive2.path))
        #expect(!fm.fileExists(atPath: archive3.path))

        let activeText = try String(contentsOf: activeLog, encoding: .utf8)
        #expect(activeText.contains("entry-8"))
    }

    @Test("CueLogger prunes oldest session traces while preserving the active session")
    func cueLoggerSessionPruning() throws {
        let tempDir = URL(fileURLWithPath: NSTemporaryDirectory())
            .appendingPathComponent("cue-logger-sessions-\(UUID().uuidString)", isDirectory: true)
        let sessionsDir = tempDir.appendingPathComponent("sessions", isDirectory: true)
        defer { try? FileManager.default.removeItem(at: tempDir) }

        let fm = FileManager.default
        try fm.createDirectory(at: sessionsDir, withIntermediateDirectories: true)

        // Seed 5 older session files with distinct modification timestamps
        let baseDate = Date().addingTimeInterval(-3600)
        for index in 1...5 {
            let fileURL = sessionsDir.appendingPathComponent("2026-01-0\(index)_00-00-00_seed000\(index).jsonl")
            try Data("{\"stage\":\"seed\",\"n\":\(index)}\n".utf8).write(to: fileURL)
            try fm.setAttributes(
                [.modificationDate: baseDate.addingTimeInterval(Double(index) * 60)],
                ofItemAtPath: fileURL.path
            )
        }

        let logger = CueLogger(
            logsDirectoryURL: tempDir,
            maxLogFileBytes: 1024 * 1024,
            maxArchivedLogs: 2,
            maxSessionFiles: 3
        )
        logger.startSessionTrace(label: "Northwind Planning", backend: "claude")
        logger.recordMetric(stage: "tier1.coach", durationMs: 145)
        logger.flush()

        let remaining = try fm.contentsOfDirectory(atPath: sessionsDir.path)
            .filter { $0.hasSuffix(".jsonl") }
        #expect(remaining.count == 3)
        // Oldest 3 seeded sessions should have been pruned; newest 2 seeds + active session remain
        #expect(!remaining.contains("2026-01-01_00-00-00_seed0001.jsonl"))
        #expect(!remaining.contains("2026-01-02_00-00-00_seed0002.jsonl"))
        #expect(!remaining.contains("2026-01-03_00-00-00_seed0003.jsonl"))
        #expect(remaining.contains("2026-01-04_00-00-00_seed0004.jsonl"))
        #expect(remaining.contains("2026-01-05_00-00-00_seed0005.jsonl"))

        logger.endSessionTrace()
        logger.flush()

        let latestContent = try String(contentsOfFile: logger.latestSessionTracePath, encoding: .utf8)
        #expect(latestContent.contains("Northwind Planning"))
        #expect(latestContent.contains("session.summary"))
    }

    @Test("CueLogger LLM prompt trace is opt-in, deduplicates system prompts, sets 0600 permissions, bounds tool output, and prunes independently")
    func cueLoggerLLMTraceCaptureAndPruning() throws {
        let tempDir = URL(fileURLWithPath: NSTemporaryDirectory())
            .appendingPathComponent("cue-logger-llm-\(UUID().uuidString)", isDirectory: true)
        let sessionsDir = tempDir.appendingPathComponent("sessions", isDirectory: true)
        defer { try? FileManager.default.removeItem(at: tempDir) }

        let fm = FileManager.default
        try fm.createDirectory(at: sessionsDir, withIntermediateDirectories: true)

        // Seed 3 older LLM traces + 1 regular session trace
        let baseDate = Date().addingTimeInterval(-3600)
        for index in 1...3 {
            let llmSeed = sessionsDir.appendingPathComponent("2026-01-0\(index)_00-00-00_seed000\(index)-llm.jsonl")
            try Data("{\"stage\":\"seed\"}\n".utf8).write(to: llmSeed)
            try fm.setAttributes(
                [.modificationDate: baseDate.addingTimeInterval(Double(index) * 60)],
                ofItemAtPath: llmSeed.path
            )
        }
        let regularSeed = sessionsDir.appendingPathComponent("2026-01-01_00-00-00_reg0001.jsonl")
        try Data("{\"stage\":\"seed\"}\n".utf8).write(to: regularSeed)

        let logger = CueLogger(
            logsDirectoryURL: tempDir,
            maxLogFileBytes: 1024 * 1024,
            maxArchivedLogs: 2,
            maxSessionFiles: 5,
            maxLLMTraceFiles: 2
        )

        // 1. Disabled by default: recording an exchange writes nothing
        #expect(logger.isLLMTraceEnabled == false)
        logger.startSessionTrace(label: "Northwind Q4", backend: "claude")
        logger.recordLLMExchange(
            role: "researchWorker",
            backend: "claude",
            model: "sonnet",
            systemPrompt: "SYS_PROMPT_A",
            prompt: "Should not be written",
            response: "{\"found\":false}",
            durationMs: 120
        )
        logger.flush()
        #expect(!fm.fileExists(atPath: logger.latestLLMTracePath))

        // 2. Enable tracing: system prompt is deduplicated across exchanges, tool output is bounded, permissions are 0600
        logger.setLLMTraceEnabled(true)
        let sharedSystem = "You are a generic call research assistant for Northwind Labs."
        let giantOutput = String(repeating: "x", count: CueLogger.defaultMaxToolOutputChars + 250)
        logger.recordLLMExchange(
            role: "researchWorker",
            backend: "claude",
            model: "sonnet",
            systemPrompt: sharedSystem,
            prompt: "QUERY: Northwind Q4 ARR",
            response: "{\"found\":true,\"title\":\"$4.2M ARR\"}",
            durationMs: 420,
            toolCalls: [
                LLMToolTraceEntry(
                    tool: "Bash",
                    input: "cat metrics.json",
                    output: giantOutput,
                    durationMs: 35,
                    isError: false
                )
            ],
            metadata: ["turns": "2"]
        )
        logger.recordLLMExchange(
            role: "researchWorker",
            backend: "claude",
            model: "sonnet",
            systemPrompt: sharedSystem,
            prompt: "QUERY: Northwind renewal date",
            response: "{\"found\":false}",
            durationMs: 190
        )
        logger.endSessionTrace()

        // 3. Post-call sync after endSessionTrace still appends to the same session's LLM trace
        logger.recordLLMExchange(
            role: "postCallSync",
            backend: "claude",
            model: "sonnet",
            systemPrompt: "Post-call sync system",
            prompt: "Sync Northwind Q4 report",
            response: "Synced cleanly.",
            durationMs: 310
        )
        logger.flush()

        #expect(fm.fileExists(atPath: logger.latestLLMTracePath))
        let attrs = try fm.attributesOfItem(atPath: logger.latestLLMTracePath)
        let perms = (attrs[.posixPermissions] as? NSNumber)?.intValue
        #expect(perms == 0o600)

        let rawLines = try String(contentsOfFile: logger.latestLLMTracePath, encoding: .utf8)
            .split(separator: "\n")
            .map(String.init)
        let events = rawLines.compactMap { line -> [String: Any]? in
            guard let data = line.data(using: .utf8) else { return nil }
            return try? JSONSerialization.jsonObject(with: data) as? [String: Any]
        }

        let sysPromptEvents = events.filter { ($0["stage"] as? String) == "llm.system_prompt" }
        let exchangeEvents = events.filter { ($0["stage"] as? String) == "llm.exchange" }
        // Two distinct system prompts (sharedSystem logged once, post-call sync once)
        #expect(sysPromptEvents.count == 2)
        #expect(exchangeEvents.count == 3)

        let expectedHash = CueLogger.sha256Prefix(sharedSystem)
        #expect(exchangeEvents[0]["system_prompt_hash"] as? String == expectedHash)
        #expect(exchangeEvents[1]["system_prompt_hash"] as? String == expectedHash)
        #expect(exchangeEvents[0]["prompt"] as? String == "QUERY: Northwind Q4 ARR")
        #expect(exchangeEvents[2]["role"] as? String == "postCallSync")

        let loggedTools = exchangeEvents[0]["tool_calls"] as? [[String: Any]]
        #expect(loggedTools?.count == 1)
        let loggedOutput = loggedTools?.first?["output"] as? String ?? ""
        #expect(loggedOutput.contains("[truncated 250 chars]"))

        // 4. LLM traces pruned to maxLLMTraceFiles (2) without evicting regular session traces
        let remainingLLM = try fm.contentsOfDirectory(atPath: sessionsDir.path)
            .filter { $0.hasSuffix("-llm.jsonl") }
        let remainingRegular = try fm.contentsOfDirectory(atPath: sessionsDir.path)
            .filter { $0.hasSuffix(".jsonl") && !$0.hasSuffix("-llm.jsonl") }
        #expect(remainingLLM.count == 2)
        #expect(!remainingLLM.contains("2026-01-01_00-00-00_seed0001-llm.jsonl"))
        #expect(!remainingLLM.contains("2026-01-02_00-00-00_seed0002-llm.jsonl"))
        #expect(remainingRegular.contains("2026-01-01_00-00-00_reg0001.jsonl"))
    }
}
