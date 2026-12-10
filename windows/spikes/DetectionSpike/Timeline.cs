using System.Globalization;
using System.Text;

namespace DetectionSpike;

/// <summary>
/// Append-only CSV writer for signal changes. Thread-safe; flushes each row so a
/// Ctrl+C or crash never loses the tail of a scenario.
/// Columns: utc, source (session|consent|window), endpoint, pid, exe, parentExe, state, detail.
/// </summary>
internal sealed class Timeline : IDisposable
{
    private readonly StreamWriter _writer;
    private readonly object _gate = new();
    private readonly bool _echo;
    public int Rows { get; private set; }

    public Timeline(string path, bool echo)
    {
        _writer = new StreamWriter(path, append: false, new UTF8Encoding(false)) { AutoFlush = true };
        _writer.WriteLine("utc,source,endpoint,pid,exe,parentExe,state,detail");
        _echo = echo;
    }

    public void Write(string source, string endpoint, int pid, string exe, string parentExe, string state, string detail, DateTime? at = null)
    {
        var utc = (at ?? DateTime.UtcNow).ToString("yyyy-MM-ddTHH:mm:ss.fffZ", CultureInfo.InvariantCulture);
        var line = string.Join(',', utc, Esc(source), Esc(endpoint), pid.ToString(CultureInfo.InvariantCulture),
            Esc(exe), Esc(parentExe), Esc(state), Esc(detail));
        lock (_gate)
        {
            _writer.WriteLine(line);
            Rows++;
            if (_echo)
            {
                Console.WriteLine($"{utc[11..]} {source,-7} {state,-9} {exe} (pid {pid}) {endpoint} {detail}");
            }
        }
    }

    private static string Esc(string s)
    {
        if (s.IndexOfAny([',', '"', '\n', '\r']) < 0) return s;
        return "\"" + s.Replace("\"", "\"\"").Replace('\n', ' ').Replace('\r', ' ') + "\"";
    }

    public void Dispose()
    {
        lock (_gate) _writer.Dispose();
    }
}
