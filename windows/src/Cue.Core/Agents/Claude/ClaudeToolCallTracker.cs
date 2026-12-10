// Ported from macos/Sources/CueCore/Agents/Claude/ClaudeToolCallTracker.swift @ upstream 3c93cab

using System.Text.Encodings.Web;
using System.Text.Json;
using Cue.Core.Logging;
using Cue.Core.Models;

namespace Cue.Core.Agents.Claude;

/// <summary>
/// Tracks individual <c>tool_use</c> -> <c>tool_result</c> durations and errors from Claude <c>stream-json</c> lines
/// so every slow command or failing CLI (e.g. exitCode 4, timeout, auth error) is immediately visible in <c>cue.log</c>.
/// When <see cref="CueLogger.IsLLMTraceEnabled"/> is <c>true</c>, also captures full bounded tool inputs and outputs
/// for per-session LLM retro traces.
/// </summary>
public sealed class ClaudeToolCallTracker
{
    private static readonly JsonWriterOptions SortedJsonOptions = new()
    {
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    private readonly string _label;
    private readonly CueLogger _logger;
    private readonly Lock _lock = new();
    private readonly Dictionary<string, (string Name, string Summary, string FullInput, DateTimeOffset StartedAt)> _inFlight =
        new(StringComparer.Ordinal);
    private readonly List<LLMToolTraceEntry> _completedTraceEntries = [];

    /// <param name="label">Owner label written into every log line.</param>
    /// <param name="logger">Windows: injectable for tests; Swift always uses <c>CueLogger.shared</c>.</param>
    public ClaudeToolCallTracker(string label, CueLogger? logger = null)
    {
        _label = label;
        _logger = logger ?? CueLogger.Shared;
    }

    public EquatableArray<LLMToolTraceEntry> SnapshotTraceEntries()
    {
        lock (_lock)
        {
            return _completedTraceEntries.ToArray();
        }
    }

    public string? ObserveLine(string line)
    {
        if (ClaudeStreamParser.DecodeJSONLine(line) is not var (obj, type))
        {
            return null;
        }

        if (type == "assistant"
            && JsonLookup.Object(obj, "message") is { } message
            && JsonLookup.ObjectArray(message, "content") is { } content)
        {
            var captureFull = _logger.IsLLMTraceEnabled;
            string? latestStatus = null;
            foreach (var block in content)
            {
                if (JsonLookup.String(block, "type") != "tool_use")
                {
                    continue;
                }
                var id = JsonLookup.String(block, "id") ?? Guid.NewGuid().ToString().ToUpperInvariant();
                var name = JsonLookup.String(block, "name") ?? "tool";
                var inputObj = JsonLookup.Object(block, "input");
                var summary = SummarizeInput(inputObj);
                var fullInput = captureFull ? FormatFullInput(inputObj) : "";
                lock (_lock)
                {
                    _inFlight[id] = (name, summary, fullInput, DateTimeOffset.UtcNow);
                }
                _logger.Info("tool", $"[{_label}] start {name}{(summary.Length == 0 ? "" : $"({summary})")}");
                latestStatus = $"Using {name}…";
            }
            return latestStatus;
        }

        if (type == "user"
            && JsonLookup.Object(obj, "message") is { } userMessage
            && JsonLookup.ObjectArray(userMessage, "content") is { } userContent)
        {
            var captureFull = _logger.IsLLMTraceEnabled;
            foreach (var block in userContent)
            {
                if (JsonLookup.String(block, "type") != "tool_result")
                {
                    continue;
                }
                var id = JsonLookup.String(block, "tool_use_id") ?? "";
                var isError = JsonLookup.Bool(block, "is_error") == true;
                (string Name, string Summary, string FullInput, DateTimeOffset StartedAt)? meta;
                lock (_lock)
                {
                    meta = _inFlight.Remove(id, out var found) ? found : null;
                }
                var durationMs = meta is { } started ? (int)((DateTimeOffset.UtcNow - started.StartedAt).TotalSeconds * 1000) : 0;
                var toolDesc = meta is { } m ? $"{m.Name}{(m.Summary.Length == 0 ? "" : $"({m.Summary})")}" : "tool";
                block.TryGetProperty("content", out var rawContent);
                var rawOutputText = (isError || captureFull) ? ExtractResultText(rawContent, preserveNewlines: captureFull) : "";

                if (isError)
                {
                    var errPreview = SwiftText.PrefixCharacters(rawOutputText.Replace("\n", " ", StringComparison.Ordinal), 160);
                    _logger.Warn("tool", $"[{_label}] FAIL {toolDesc} in {durationMs}ms: {errPreview}");
                }
                else
                {
                    _logger.Info("tool", $"[{_label}] done {toolDesc} in {durationMs}ms");
                }

                if (captureFull)
                {
                    var entry = new LLMToolTraceEntry(
                        Tool: meta?.Name ?? "unknown",
                        Input: meta is { FullInput.Length: > 0 } withInput ? withInput.FullInput : (meta?.Summary ?? ""),
                        Output: SwiftText.PrefixCharacters(rawOutputText, CueLogger.DefaultMaxToolOutputChars),
                        DurationMs: durationMs,
                        IsError: isError);
                    lock (_lock)
                    {
                        _completedTraceEntries.Add(entry);
                    }
                }

                _logger.RecordMetric(
                    stage: "tool.result",
                    durationMs: durationMs,
                    toolErrors: isError ? 1 : 0,
                    fields: new Dictionary<string, string>(StringComparer.Ordinal)
                    {
                        ["owner"] = _label,
                        ["tool"] = meta?.Name ?? "unknown",
                        ["summary"] = meta?.Summary ?? "",
                        ["is_error"] = isError ? "true" : "false",
                    });
            }
        }
        return null;
    }

    private static string SummarizeInput(JsonElement? input)
    {
        if (input is not { } obj)
        {
            return "";
        }
        if (JsonLookup.String(obj, "command") is { } cmd)
        {
            return SwiftText.PrefixCharacters(cmd.Replace("\n", " ", StringComparison.Ordinal), 80);
        }
        if (JsonLookup.String(obj, "query") is { } query)
        {
            return SwiftText.PrefixCharacters(query, 60);
        }
        if (JsonLookup.String(obj, "pattern") is { } pattern)
        {
            return SwiftText.PrefixCharacters(pattern, 50);
        }
        if ((JsonLookup.String(obj, "file_path") ?? JsonLookup.String(obj, "path")) is { } path)
        {
            // Swift URL.lastPathComponent ignores trailing separators.
            return Path.GetFileName(path.TrimEnd('/', '\\'));
        }
        if (JsonLookup.String(obj, "skill") is { } skill)
        {
            return skill;
        }
        return "";
    }

    private static string FormatFullInput(JsonElement? input)
    {
        if (input is not { } obj || !obj.EnumerateObject().Any())
        {
            return "";
        }
        if (JsonLookup.String(obj, "command") is { } cmd)
        {
            return SwiftText.PrefixCharacters(cmd, CueLogger.DefaultMaxToolInputChars);
        }
        // Windows: sorted top-level keys like Swift's .sortedKeys; slashes are not escaped as "\/".
        var sorted = new SortedDictionary<string, JsonElement>(StringComparer.Ordinal);
        foreach (var property in obj.EnumerateObject())
        {
            sorted[property.Name] = property.Value;
        }
        using var buffer = new MemoryStream();
        using (var writer = new Utf8JsonWriter(buffer, SortedJsonOptions))
        {
            writer.WriteStartObject();
            foreach (var (key, value) in sorted)
            {
                writer.WritePropertyName(key);
                value.WriteTo(writer);
            }
            writer.WriteEndObject();
        }
        var json = System.Text.Encoding.UTF8.GetString(buffer.ToArray());
        return SwiftText.PrefixCharacters(json, CueLogger.DefaultMaxToolInputChars);
    }

    private static string ExtractResultText(JsonElement raw, bool preserveNewlines = false)
    {
        string joined;
        if (raw.ValueKind == JsonValueKind.String)
        {
            joined = raw.GetString() ?? "";
        }
        else if (raw.ValueKind == JsonValueKind.Array && raw.EnumerateArray().All(e => e.ValueKind == JsonValueKind.Object))
        {
            joined = string.Join("\n", raw.EnumerateArray().Select(e => JsonLookup.String(e, "text")).OfType<string>());
        }
        else
        {
            return "";
        }
        return preserveNewlines ? joined : joined.Replace("\n", " ", StringComparison.Ordinal);
    }
}
