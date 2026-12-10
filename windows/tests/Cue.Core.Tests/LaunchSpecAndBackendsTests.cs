// Ported from macos/Tests/CueCoreTests/LaunchSpecAndBackendsTests.swift @ upstream 3c93cab
// Plan 008 ports the CueLogger tests; the launch spec, parser and process registry tests follow in plans 010 and 018.

using System.Collections.Concurrent;
using System.Text.Json;
using Cue.Core.Logging;

namespace Cue.Core.Tests;

public partial class LaunchSpecAndBackendsTests
{
    [Fact(DisplayName = "CueLogger rotates log files when exceeding maxLogFileBytes and caps archived count")]
    public void CueLoggerLogRotation()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), $"cue-logger-rotation-{Guid.NewGuid()}");
        try
        {
            var logger = new CueLogger(
                tempDir,
                maxLogFileBytes: 120,
                maxArchivedLogs: 2,
                maxSessionFiles: 5);

            var payload = new string('x', 90);
            for (var idx = 1; idx <= 8; idx++)
            {
                logger.Info("test", $"entry-{idx} {payload}");
            }
            logger.Flush();

            var activeLog = Path.Combine(tempDir, "cue.log");
            var archive1 = Path.Combine(tempDir, "cue.log.1");
            var archive2 = Path.Combine(tempDir, "cue.log.2");
            var archive3 = Path.Combine(tempDir, "cue.log.3");

            Assert.True(File.Exists(activeLog));
            Assert.True(File.Exists(archive1));
            Assert.True(File.Exists(archive2));
            Assert.False(File.Exists(archive3));

            var activeText = File.ReadAllText(activeLog);
            Assert.Contains("entry-8", activeText, StringComparison.Ordinal);
        }
        finally
        {
            DeleteDirectory(tempDir);
        }
    }

    [Fact(DisplayName = "CueLogger prunes oldest session traces while preserving the active session")]
    public void CueLoggerSessionPruning()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), $"cue-logger-sessions-{Guid.NewGuid()}");
        var sessionsDir = Path.Combine(tempDir, "sessions");
        try
        {
            Directory.CreateDirectory(sessionsDir);

            // Seed 5 older session files with distinct modification timestamps
            var baseDate = DateTime.UtcNow.AddSeconds(-3600);
            for (var index = 1; index <= 5; index++)
            {
                var filePath = Path.Combine(sessionsDir, $"2026-01-0{index}_00-00-00_seed000{index}.jsonl");
                File.WriteAllText(filePath, $"{{\"stage\":\"seed\",\"n\":{index}}}\n");
                File.SetLastWriteTimeUtc(filePath, baseDate.AddSeconds(index * 60.0));
            }

            var logger = new CueLogger(
                tempDir,
                maxLogFileBytes: 1024 * 1024,
                maxArchivedLogs: 2,
                maxSessionFiles: 3);
            logger.StartSessionTrace(label: "Northwind Planning", backend: "claude");
            logger.RecordMetric(stage: "tier1.coach", durationMs: 145);
            logger.Flush();

            var remaining = Directory.GetFiles(sessionsDir)
                .Select(Path.GetFileName)
                .Where(name => name!.EndsWith(".jsonl", StringComparison.Ordinal))
                .ToList();
            Assert.Equal(3, remaining.Count);
            // Oldest 3 seeded sessions should have been pruned; newest 2 seeds + active session remain
            Assert.DoesNotContain("2026-01-01_00-00-00_seed0001.jsonl", remaining);
            Assert.DoesNotContain("2026-01-02_00-00-00_seed0002.jsonl", remaining);
            Assert.DoesNotContain("2026-01-03_00-00-00_seed0003.jsonl", remaining);
            Assert.Contains("2026-01-04_00-00-00_seed0004.jsonl", remaining);
            Assert.Contains("2026-01-05_00-00-00_seed0005.jsonl", remaining);

            logger.EndSessionTrace();
            logger.Flush();

            var latestContent = File.ReadAllText(logger.LatestSessionTracePath);
            Assert.Contains("Northwind Planning", latestContent, StringComparison.Ordinal);
            Assert.Contains("session.summary", latestContent, StringComparison.Ordinal);
        }
        finally
        {
            DeleteDirectory(tempDir);
        }
    }

    [Fact(DisplayName = "CueLogger LLM prompt trace is opt-in, deduplicates system prompts, sets 0600 permissions, bounds tool output, and prunes independently")]
    public void CueLoggerLLMTraceCaptureAndPruning()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), $"cue-logger-llm-{Guid.NewGuid()}");
        var sessionsDir = Path.Combine(tempDir, "sessions");
        try
        {
            Directory.CreateDirectory(sessionsDir);

            // Seed 3 older LLM traces + 1 regular session trace
            var baseDate = DateTime.UtcNow.AddSeconds(-3600);
            for (var index = 1; index <= 3; index++)
            {
                var llmSeed = Path.Combine(sessionsDir, $"2026-01-0{index}_00-00-00_seed000{index}-llm.jsonl");
                File.WriteAllText(llmSeed, "{\"stage\":\"seed\"}\n");
                File.SetLastWriteTimeUtc(llmSeed, baseDate.AddSeconds(index * 60.0));
            }
            var regularSeed = Path.Combine(sessionsDir, "2026-01-01_00-00-00_reg0001.jsonl");
            File.WriteAllText(regularSeed, "{\"stage\":\"seed\"}\n");

            // Windows: owner-only files come from the CreateOwnerOnlyFile hook (Swift sets POSIX 0600).
            var ownerOnlyPaths = new ConcurrentBag<string>();
            var logger = new CueLogger(
                tempDir,
                maxLogFileBytes: 1024 * 1024,
                maxArchivedLogs: 2,
                maxSessionFiles: 5,
                maxLLMTraceFiles: 2,
                createOwnerOnlyFile: path =>
                {
                    ownerOnlyPaths.Add(Path.GetFullPath(path));
                    return new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete);
                });

            // 1. Disabled by default: recording an exchange writes nothing
            Assert.False(logger.IsLLMTraceEnabled);
            logger.StartSessionTrace(label: "Northwind Q4", backend: "claude");
            logger.RecordLLMExchange(
                role: "researchWorker",
                backend: "claude",
                model: "sonnet",
                systemPrompt: "SYS_PROMPT_A",
                prompt: "Should not be written",
                response: "{\"found\":false}",
                durationMs: 120);
            logger.Flush();
            Assert.False(File.Exists(logger.LatestLLMTracePath));

            // 2. Enable tracing: system prompt is deduplicated across exchanges, tool output is bounded, permissions are 0600
            logger.SetLLMTraceEnabled(true);
            const string sharedSystem = "You are a generic call research assistant for Northwind Labs.";
            var giantOutput = new string('x', CueLogger.DefaultMaxToolOutputChars + 250);
            logger.RecordLLMExchange(
                role: "researchWorker",
                backend: "claude",
                model: "sonnet",
                systemPrompt: sharedSystem,
                prompt: "QUERY: Northwind Q4 ARR",
                response: "{\"found\":true,\"title\":\"$4.2M ARR\"}",
                durationMs: 420,
                toolCalls:
                [
                    new LLMToolTraceEntry(
                        Tool: "Bash",
                        Input: "cat metrics.json",
                        Output: giantOutput,
                        DurationMs: 35,
                        IsError: false),
                ],
                metadata: new Dictionary<string, string> { ["turns"] = "2" });
            logger.RecordLLMExchange(
                role: "researchWorker",
                backend: "claude",
                model: "sonnet",
                systemPrompt: sharedSystem,
                prompt: "QUERY: Northwind renewal date",
                response: "{\"found\":false}",
                durationMs: 190);
            logger.EndSessionTrace();

            // 3. Post-call sync after endSessionTrace still appends to the same session's LLM trace
            logger.RecordLLMExchange(
                role: "postCallSync",
                backend: "claude",
                model: "sonnet",
                systemPrompt: "Post-call sync system",
                prompt: "Sync Northwind Q4 report",
                response: "Synced cleanly.",
                durationMs: 310);
            logger.Flush();

            Assert.True(File.Exists(logger.LatestLLMTracePath));
            // Swift: let perms = (attrs[.posixPermissions] as? NSNumber)?.intValue; #expect(perms == 0o600)
            // Windows: the trace files were created through the owner-only hook.
            Assert.Contains(Path.GetFullPath(logger.LatestLLMTracePath), ownerOnlyPaths);
            Assert.Contains(ownerOnlyPaths, path => path.EndsWith("-llm.jsonl", StringComparison.Ordinal)
                && Path.GetDirectoryName(path) == Path.GetFullPath(sessionsDir));

            var rawLines = File.ReadAllText(logger.LatestLLMTracePath)
                .Split('\n', StringSplitOptions.RemoveEmptyEntries);
            var events = rawLines
                .Select(line =>
                {
                    try
                    {
                        return JsonElement.Parse(line);
                    }
                    catch (JsonException)
                    {
                        return (JsonElement?)null;
                    }
                })
                .Where(e => e is { ValueKind: JsonValueKind.Object })
                .Select(e => e!.Value)
                .ToList();

            var sysPromptEvents = events.Where(e => Str(e, "stage") == "llm.system_prompt").ToList();
            var exchangeEvents = events.Where(e => Str(e, "stage") == "llm.exchange").ToList();
            // Two distinct system prompts (sharedSystem logged once, post-call sync once)
            Assert.Equal(2, sysPromptEvents.Count);
            Assert.Equal(3, exchangeEvents.Count);

            var expectedHash = CueLogger.Sha256Prefix(sharedSystem);
            Assert.Equal(expectedHash, Str(exchangeEvents[0], "system_prompt_hash"));
            Assert.Equal(expectedHash, Str(exchangeEvents[1], "system_prompt_hash"));
            Assert.Equal("QUERY: Northwind Q4 ARR", Str(exchangeEvents[0], "prompt"));
            Assert.Equal("postCallSync", Str(exchangeEvents[2], "role"));

            var loggedTools = exchangeEvents[0].TryGetProperty("tool_calls", out var tools) && tools.ValueKind == JsonValueKind.Array
                ? tools.EnumerateArray().ToList()
                : null;
            Assert.Equal(1, loggedTools?.Count);
            var loggedOutput = loggedTools is [var first, ..] ? Str(first, "output") ?? "" : "";
            Assert.Contains("[truncated 250 chars]", loggedOutput, StringComparison.Ordinal);

            // 4. LLM traces pruned to maxLLMTraceFiles (2) without evicting regular session traces
            var names = Directory.GetFiles(sessionsDir).Select(p => Path.GetFileName(p)!).ToList();
            var remainingLLM = names.Where(n => n.EndsWith("-llm.jsonl", StringComparison.Ordinal)).ToList();
            var remainingRegular = names
                .Where(n => n.EndsWith(".jsonl", StringComparison.Ordinal) && !n.EndsWith("-llm.jsonl", StringComparison.Ordinal))
                .ToList();
            Assert.Equal(2, remainingLLM.Count);
            Assert.DoesNotContain("2026-01-01_00-00-00_seed0001-llm.jsonl", remainingLLM);
            Assert.DoesNotContain("2026-01-02_00-00-00_seed0002-llm.jsonl", remainingLLM);
            Assert.Contains("2026-01-01_00-00-00_reg0001.jsonl", remainingRegular);
        }
        finally
        {
            DeleteDirectory(tempDir);
        }
    }

    private static string? Str(JsonElement element, string key) =>
        element.TryGetProperty(key, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    private static void DeleteDirectory(string path)
    {
        if (Directory.Exists(path))
        {
            Directory.Delete(path, recursive: true);
        }
    }
}
