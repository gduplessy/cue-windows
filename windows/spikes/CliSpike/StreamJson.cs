using System.Diagnostics;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace CliSpike;

/// <summary>Reads a child's stdout as JSON lines on a background thread; drains stderr.</summary>
public sealed class JsonLineReader
{
    readonly List<(TimeSpan at, JsonElement ev, string raw)> _events = [];
    readonly object _gate = new();
    readonly Stopwatch _clock;
    readonly StringBuilder _stderr = new();
    public event Action<TimeSpan, JsonElement>? OnEvent;
    public Task Completion { get; }
    public Task StderrCompletion { get; }

    public JsonLineReader(LaunchedProcess p, Stopwatch clock)
    {
        _clock = clock;
        Completion = Task.Run(() =>
        {
            using var r = new StreamReader(p.StdOut, Utf8.NoBom);
            string? line;
            while ((line = r.ReadLine()) is not null)
            {
                if (line.Length == 0) continue;
                JsonElement ev;
                try { ev = JsonDocument.Parse(line).RootElement.Clone(); }
                catch { Console.WriteLine($"  [non-json stdout] {Trunc(line, 200)}"); continue; }
                var at = _clock.Elapsed;
                lock (_gate) _events.Add((at, ev, line));
                OnEvent?.Invoke(at, ev);
            }
        });
        StderrCompletion = Task.Run(() =>
        {
            using var r = new StreamReader(p.StdErr, Utf8.NoBom);
            var s = r.ReadToEnd();
            lock (_gate) _stderr.Append(s);
        });
    }

    public string Stderr { get { lock (_gate) return _stderr.ToString(); } }
    public IReadOnlyList<(TimeSpan at, JsonElement ev, string raw)> Events { get { lock (_gate) return _events.ToList(); } }

    public static string Type(JsonElement e) => e.TryGetProperty("type", out var t) && t.ValueKind == JsonValueKind.String ? t.GetString()! : "?";
    public static string Sub(JsonElement e) => e.TryGetProperty("subtype", out var t) && t.ValueKind == JsonValueKind.String ? t.GetString()! : "";

    public static string Trunc(string s, int n) => s.Length <= n ? s : s[..n] + "…";

    /// <summary>The upstream turn format: {"type":"user","message":{"role":"user","content":...}}\n</summary>
    public static void WriteUserTurn(Stream stdin, string text)
    {
        var payload = new JsonObject
        {
            ["type"] = "user",
            ["message"] = new JsonObject { ["role"] = "user", ["content"] = text },
        };
        var bytes = Utf8.NoBom.GetBytes(payload.ToJsonString(new JsonSerializerOptions { Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping }) + "\n");
        stdin.Write(bytes);
        stdin.Flush();
    }
}
