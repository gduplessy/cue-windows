namespace AudioCaptureSpike;

/// <summary>Thread-safe timestamped log written to events.log and echoed to the console.</summary>
internal sealed class EventLog : IDisposable
{
    private readonly StreamWriter _writer;
    private readonly object _gate = new();
    private readonly DateTime _start = DateTime.UtcNow;

    public EventLog(string path)
    {
        _writer = new StreamWriter(path, append: false) { AutoFlush = true };
    }

    public void Write(string category, string message)
    {
        var now = DateTime.UtcNow;
        var line = $"{now:HH:mm:ss.fff} +{(now - _start).TotalSeconds,8:F3}s [{category}] {message}";
        lock (_gate)
        {
            _writer.WriteLine(line);
            Console.WriteLine(line);
        }
    }

    public void Dispose()
    {
        lock (_gate) _writer.Dispose();
    }
}
