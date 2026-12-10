// Ported from macos/Sources/CueCore/Agents/Claude/ClaudeStreamParser.swift @ upstream 3c93cab
// Windows: Swift JSONSerialization dictionaries become JsonElement lookups (helpers in JsonLookup below).
// Types are public (Swift internal + @testable) because plan 018's process host lives in another assembly.

using System.Text;
using System.Text.Json;
using Cue.Core.Models;

namespace Cue.Core.Agents.Claude;

/// <summary>
/// Stream-JSON NDJSON parsing and bounded line-buffering utilities shared by
/// one-shot <c>ClaudeCLIBackend</c> runs and long-lived <c>ClaudePersistentSession</c> turns.
/// </summary>
public static class ClaudeStreamParser
{
    /// <summary>Decodes a single <c>stream-json</c> NDJSON line into its top-level JSON object and event type.</summary>
    public static (JsonElement Object, string Type)? DecodeJSONLine(string line)
    {
        ArgumentNullException.ThrowIfNull(line);
        var trimmed = SwiftText.TrimWhitespaceAndNewlines(line);
        if (!trimmed.StartsWith('{'))
        {
            return null;
        }
        JsonElement obj;
        try
        {
            obj = JsonElement.Parse(trimmed);
        }
        catch (JsonException)
        {
            return null;
        }
        if (obj.ValueKind != JsonValueKind.Object || JsonLookup.String(obj, "type") is not { } type)
        {
            return null;
        }
        return (obj, type);
    }

    /// <summary>Extracts concatenated non-empty assistant text blocks from an <c>"assistant"</c> event payload.</summary>
    public static EquatableArray<string> ExtractAssistantTexts(JsonElement obj)
    {
        if (JsonLookup.Object(obj, "message") is not { } message
            || JsonLookup.ObjectArray(message, "content") is not { } content)
        {
            return default;
        }
        var texts = new List<string>();
        foreach (var block in content)
        {
            if (JsonLookup.String(block, "type") == "text"
                && JsonLookup.String(block, "text") is { Length: > 0 } text)
            {
                texts.Add(text);
            }
        }
        return texts;
    }

    /// <summary>
    /// Parses Claude Code <c>stream-json</c> NDJSON lines into final assistant text, session ID, tool trace,
    /// and speed/token telemetry.
    /// </summary>
    public static (string FinalText, string? SessionID, EquatableArray<string> ToolActivity, AgentTelemetry Telemetry)
        ParseStreamJSONLines(IEnumerable<string> lines)
    {
        ArgumentNullException.ThrowIfNull(lines);
        string? resultText = null;
        var assistantTexts = new List<string>();
        string? sessionID = null;
        var tools = new List<string>();
        var toolErrors = new List<string>();
        int? apiMs = null;
        int? ttftMs = null;
        var numTurns = 0;
        var inputTokens = 0;
        var cacheReadTokens = 0;
        var cacheCreationTokens = 0;
        var outputTokens = 0;
        var permissionDenials = new List<string>();
        string? modelName = null;
        string? resultSubtype = null;

        foreach (var line in lines)
        {
            if (DecodeJSONLine(line) is not var (obj, type))
            {
                continue;
            }

            if (sessionID is null && JsonLookup.String(obj, "session_id") is { } sid)
            {
                sessionID = sid;
            }

            switch (type)
            {
                case "result":
                    if (JsonLookup.String(obj, "subtype") is { Length: > 0 } sub)
                    {
                        resultSubtype = sub;
                    }
                    if (JsonLookup.String(obj, "result") is { Length: > 0 } res)
                    {
                        resultText = res;
                    }
                    if (JsonLookup.Int(obj, "duration_api_ms") is { } api) { apiMs = api; }
                    if (JsonLookup.Int(obj, "ttft_ms") is { } ttft) { ttftMs = ttft; }
                    if (JsonLookup.Int(obj, "num_turns") is { } turns) { numTurns = turns; }
                    if (JsonLookup.Object(obj, "usage") is { } usage)
                    {
                        inputTokens = JsonLookup.Int(usage, "input_tokens") ?? inputTokens;
                        cacheReadTokens = JsonLookup.Int(usage, "cache_read_input_tokens") ?? cacheReadTokens;
                        cacheCreationTokens = JsonLookup.Int(usage, "cache_creation_input_tokens") ?? cacheCreationTokens;
                        outputTokens = JsonLookup.Int(usage, "output_tokens") ?? outputTokens;
                    }
                    if (JsonLookup.Object(obj, "modelUsage") is { } modelUsage)
                    {
                        foreach (var property in modelUsage.EnumerateObject())
                        {
                            modelName = property.Name;
                            break;
                        }
                    }
                    if (JsonLookup.ObjectArray(obj, "permission_denials") is { } denials)
                    {
                        foreach (var d in denials)
                        {
                            var tool = JsonLookup.String(d, "tool_name") ?? "tool";
                            var cmd = (JsonLookup.Object(d, "tool_input") is { } input ? JsonLookup.String(input, "command") : null) ?? "";
                            permissionDenials.Add(cmd.Length == 0 ? tool : $"{tool}({SwiftText.PrefixCharacters(cmd, 60)})");
                        }
                    }
                    break;
                case "assistant":
                    if (JsonLookup.Object(obj, "message") is { } message)
                    {
                        if (modelName is null && JsonLookup.String(message, "model") is { } m)
                        {
                            modelName = m;
                        }
                        if (JsonLookup.ObjectArray(message, "content") is { } content)
                        {
                            foreach (var block in content)
                            {
                                var blockType = JsonLookup.String(block, "type");
                                if (blockType == "text" && JsonLookup.String(block, "text") is { Length: > 0 } text)
                                {
                                    assistantTexts.Add(text);
                                }
                                else if (blockType == "tool_use" && JsonLookup.String(block, "name") is { } name)
                                {
                                    tools.Add(name);
                                }
                            }
                        }
                    }
                    break;
                case "user":
                    if (JsonLookup.Object(obj, "message") is { } userMessage
                        && JsonLookup.ObjectArray(userMessage, "content") is { } userContent)
                    {
                        foreach (var block in userContent)
                        {
                            if (JsonLookup.String(block, "type") != "tool_result")
                            {
                                continue;
                            }
                            if (JsonLookup.Bool(block, "is_error") == true)
                            {
                                var snippet = (JsonLookup.String(block, "content") ?? "error").Replace("\n", " ", StringComparison.Ordinal);
                                toolErrors.Add(SwiftText.PrefixCharacters(snippet, 120));
                            }
                        }
                    }
                    break;
                default:
                    break;
            }
        }

        var finalText = SwiftText.TrimWhitespaceAndNewlines(resultText ?? string.Join("\n", assistantTexts));
        var telemetry = new AgentTelemetry(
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
            resultSubtype: resultSubtype);
        return (finalText, sessionID, tools, telemetry);
    }
}

/// <summary>
/// Thread-safe, bounded newline framer for long-lived <c>stream-json</c> pipes.
/// Protects against unbounded memory growth if a child emits an oversized line without <c>\n</c>.
/// </summary>
public sealed class ClaudeStreamLineBuffer(int maxLineBytes = SubprocessLimits.MaxStdoutBytes)
{
    private readonly Lock _lock = new();
    private readonly List<byte> _data = [];
    private bool _droppingOversizedLine;

    public EquatableArray<string> Append(ReadOnlySpan<byte> chunk)
    {
        lock (_lock)
        {
            var emitted = new List<string>();
            var cursor = 0;

            while (cursor < chunk.Length)
            {
                var rest = chunk[cursor..];
                var nl = rest.IndexOf((byte)0x0A);
                if (nl >= 0)
                {
                    if (!_droppingOversizedLine)
                    {
                        var slice = rest[..nl];
                        if (_data.Count + slice.Length <= maxLineBytes)
                        {
                            _data.AddRange(slice);
                            if (Utf8Text.TryDecode(System.Runtime.InteropServices.CollectionsMarshal.AsSpan(_data)) is { } str)
                            {
                                emitted.Add(str);
                            }
                        }
                    }
                    _data.Clear();
                    _droppingOversizedLine = false;
                    cursor += nl + 1;
                }
                else
                {
                    if (!_droppingOversizedLine)
                    {
                        if (_data.Count + rest.Length <= maxLineBytes)
                        {
                            _data.AddRange(rest);
                        }
                        else
                        {
                            _data.Clear();
                            _droppingOversizedLine = true;
                        }
                    }
                    break;
                }
            }

            return emitted;
        }
    }
}

/// <summary>
/// Thread-safe rolling tail buffer for retaining recent stderr diagnostics in persistent sessions
/// without unbounded memory accumulation.
/// </summary>
public sealed class BoundedStderrTailBuffer(int maxBytes = 8 * 1024)
{
    private readonly Lock _lock = new();
    private byte[] _buffer = [];

    public void Append(ReadOnlySpan<byte> chunk)
    {
        lock (_lock)
        {
            if (chunk.IsEmpty)
            {
                return;
            }
            if (chunk.Length >= maxBytes)
            {
                _buffer = chunk[^maxBytes..].ToArray();
                return;
            }
            var combined = new byte[_buffer.Length + chunk.Length];
            _buffer.CopyTo(combined, 0);
            chunk.CopyTo(combined.AsSpan(_buffer.Length));
            _buffer = combined.Length > maxBytes ? combined[^maxBytes..] : combined;
        }
    }

    public string Snapshot()
    {
        lock (_lock)
        {
            // Swift: String(data:encoding:.utf8) is nil (→ "") when the tail starts mid-sequence.
            return SwiftText.TrimWhitespaceAndNewlines(Utf8Text.TryDecode(_buffer) ?? "");
        }
    }
}

/// <summary>Swift <c>extension ClaudeCLIBackend</c> (parser entry point).</summary>
public sealed partial class ClaudeCLIBackend
{
    /// <summary>Parses Claude Code <c>stream-json</c> NDJSON lines into final assistant text, session ID, tool trace, and rich speed telemetry.</summary>
    public static (string FinalText, string? SessionID, EquatableArray<string> ToolActivity, AgentTelemetry Telemetry)
        ParseStreamJSONLines(IEnumerable<string> lines) => ClaudeStreamParser.ParseStreamJSONLines(lines);
}

/// <summary>Support helper (not a ported file): strict UTF-8 decoding with Swift's nil-on-invalid semantics.</summary>
internal static class Utf8Text
{
    private static readonly UTF8Encoding Strict = new(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);

    public static string? TryDecode(ReadOnlySpan<byte> bytes)
    {
        try
        {
            return Strict.GetString(bytes);
        }
        catch (DecoderFallbackException)
        {
            return null;
        }
    }
}

/// <summary>Support helper (not a ported file): Swift <c>dict["k"] as? T</c> lookups over <see cref="JsonElement"/>.</summary>
internal static class JsonLookup
{
    public static string? String(JsonElement obj, string key) =>
        obj.ValueKind == JsonValueKind.Object && obj.TryGetProperty(key, out var v) && v.ValueKind == JsonValueKind.String
            ? v.GetString()
            : null;

    public static int? Int(JsonElement obj, string key) =>
        obj.ValueKind == JsonValueKind.Object && obj.TryGetProperty(key, out var v)
            && v.ValueKind == JsonValueKind.Number && v.TryGetInt32(out var i)
            ? i
            : null;

    public static bool? Bool(JsonElement obj, string key) =>
        obj.ValueKind == JsonValueKind.Object && obj.TryGetProperty(key, out var v)
            && v.ValueKind is JsonValueKind.True or JsonValueKind.False
            ? v.GetBoolean()
            : null;

    public static JsonElement? Object(JsonElement obj, string key) =>
        obj.ValueKind == JsonValueKind.Object && obj.TryGetProperty(key, out var v) && v.ValueKind == JsonValueKind.Object
            ? v
            : null;

    /// <summary>Swift <c>as? [[String: Any]]</c>: an array whose elements are all objects, else nil.</summary>
    public static IReadOnlyList<JsonElement>? ObjectArray(JsonElement obj, string key)
    {
        if (obj.ValueKind != JsonValueKind.Object || !obj.TryGetProperty(key, out var v) || v.ValueKind != JsonValueKind.Array)
        {
            return null;
        }
        var items = new List<JsonElement>();
        foreach (var item in v.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.Object)
            {
                return null;
            }
            items.Add(item);
        }
        return items;
    }
}
