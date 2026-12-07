using System.Collections.Concurrent;
using System.Text;
using Cue.Core.Agents;
using Cue.Core.Logging;

namespace Cue.Core.Tests;

/// <summary>Blocking read side of a fake pipe: reads wait for data until the pipe is completed.</summary>
internal sealed class FakePipe : Stream
{
    private readonly BlockingCollection<byte[]> _chunks = [];
    private byte[] _current = [];
    private int _offset;

    public void Push(string text)
    {
        try
        {
            _chunks.Add(Encoding.UTF8.GetBytes(text));
        }
        catch (InvalidOperationException)
        {
        }
    }

    public void Complete() => _chunks.CompleteAdding();

    public override int Read(byte[] buffer, int offset, int count)
    {
        if (_offset >= _current.Length)
        {
            if (!_chunks.TryTake(out var next, Timeout.Infinite))
            {
                return 0;
            }
            _current = next;
            _offset = 0;
        }
        var copied = Math.Min(count, _current.Length - _offset);
        Array.Copy(_current, _offset, buffer, offset, copied);
        _offset += copied;
        return copied;
    }

    public override bool CanRead => true;
    public override bool CanSeek => false;
    public override bool CanWrite => false;
    public override long Length => throw new NotSupportedException();
    public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
    public override void Flush() { }
    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
    public override void SetLength(long value) => throw new NotSupportedException();
    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
}

/// <summary>Records what is written to a fake child's stdin and reports completed lines and the close.</summary>
internal sealed class FakeStdin : Stream
{
    private readonly MemoryStream _all = new();
    private int _reported;

    public Action<string>? OnLine { get; set; }
    public Action? OnClosed { get; set; }
    public bool IsClosed { get; private set; }
    public byte[] Bytes { get { lock (_all) { return _all.ToArray(); } } }
    public string Text => Encoding.UTF8.GetString(Bytes);

    public override void Write(byte[] buffer, int offset, int count)
    {
        ObjectDisposedException.ThrowIf(IsClosed, this);
        var lines = new List<string>();
        lock (_all)
        {
            _all.Write(buffer, offset, count);
            var bytes = _all.ToArray();
            int newline;
            while ((newline = Array.IndexOf(bytes, (byte)'\n', _reported)) >= 0)
            {
                lines.Add(Encoding.UTF8.GetString(bytes, _reported, newline - _reported));
                _reported = newline + 1;
            }
        }
        foreach (var line in lines)
        {
            OnLine?.Invoke(line);
        }
    }

    protected override void Dispose(bool disposing)
    {
        if (!IsClosed)
        {
            IsClosed = true;
            OnClosed?.Invoke();
        }
        base.Dispose(disposing);
    }

    public override bool CanRead => false;
    public override bool CanSeek => false;
    public override bool CanWrite => true;
    public override long Length => throw new NotSupportedException();
    public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
    public override void Flush() { }
    public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
    public override void SetLength(long value) => throw new NotSupportedException();
}

internal sealed class FakeProcess(ProcessLaunchSpec spec) : IManagedProcess
{
    private readonly TaskCompletionSource<int> _exit = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly FakePipe _stdout = new();
    private readonly FakePipe _stderr = new();

    public ProcessLaunchSpec Spec { get; } = spec;
    public FakeStdin Stdin { get; } = new();
    public int Id => 4242;
    public Stream StandardInput => Stdin;
    public Stream StandardOutput => _stdout;
    public Stream StandardError => _stderr;
    public bool Killed { get; private set; }
    public bool Disposed { get; private set; }

    public void Emit(string line) => _stdout.Push(line + "\n");

    public void EmitError(string text) => _stderr.Push(text);

    public void Exit(int code)
    {
        _stdout.Complete();
        _stderr.Complete();
        _exit.TrySetResult(code);
    }

    public Task<int> WaitForExitAsync(CancellationToken cancellationToken = default) => _exit.Task.WaitAsync(cancellationToken);

    public void Kill()
    {
        if (!_exit.Task.IsCompleted)
        {
            Killed = true;
            Exit(1);
        }
    }

    public ValueTask DisposeAsync()
    {
        Kill();
        Disposed = true;
        return ValueTask.CompletedTask;
    }
}

internal sealed class FakeProcessLauncher : IProcessLauncher
{
    public List<FakeProcess> Processes { get; } = [];

    /// <summary>Scripts each new child before the caller sees it.</summary>
    public Action<FakeProcess>? OnStart { get; set; }

    public IManagedProcess Start(ProcessLaunchSpec spec)
    {
        var process = new FakeProcess(spec);
        OnStart?.Invoke(process);
        lock (Processes)
        {
            Processes.Add(process);
        }
        return process;
    }
}

internal sealed class FakeCliLocator : ICliLocator
{
    public ResolvedCli? Resolve(string name, string overridePath = "") =>
        overridePath == "missing" ? null : new ResolvedCli($@"C:\fake\{name}.exe", default, $@"C:\fake\{name}.exe");
}

/// <summary>Fires every timer after a few milliseconds and records the requested due times.</summary>
internal sealed class FastTimeProvider : TimeProvider
{
    public ConcurrentQueue<TimeSpan> DueTimes { get; } = new();

    public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
    {
        DueTimes.Enqueue(dueTime);
        return System.CreateTimer(callback, state, TimeSpan.FromMilliseconds(100), period);
    }
}

/// <summary>A <see cref="CliHost"/> over fakes, with its own temp folder, logger and registry.</summary>
internal sealed class FakeCliHost : IDisposable
{
    public FakeCliHost()
    {
        Root = Path.Combine(Path.GetTempPath(), $"cue-cli-{Guid.NewGuid():N}");
        Directory.CreateDirectory(Root);
        Logger = new CueLogger(Path.Combine(Root, "logs"));
        Host = new CliHost(Launcher, new FakeCliLocator())
        {
            Logger = Logger,
            Registry = new ManagedProcessRegistry(),
            PromptTempDirectory = Path.Combine(Root, "prompts"),
            ParentEnvironment = () => new Dictionary<string, string>
            {
                ["PATH"] = @"C:\Windows",
                ["CLAUDECODE"] = "1",
                ["CLAUDE_CODE_ENTRYPOINT"] = "cli",
                ["MAX_THINKING_TOKENS"] = "999",
            },
        };
    }

    public string Root { get; }
    public CueLogger Logger { get; }
    public CliHost Host { get; init; }
    public FakeProcessLauncher Launcher { get; } = new();

    public string[] PromptFiles =>
        Directory.Exists(Host.PromptTempDirectory) ? Directory.GetFiles(Host.PromptTempDirectory) : [];

    public void Dispose()
    {
        Logger.Flush();
        try
        {
            Directory.Delete(Root, recursive: true);
        }
        catch (IOException)
        {
        }
    }

    public const string Init = """{"type":"system","subtype":"init","session_id":"s1"}""";

    public static string Result(string text, bool isError = false) =>
        $$"""{"type":"result","subtype":"success","is_error":{{(isError ? "true" : "false")}},"result":"{{text}}","session_id":"s1"}""";

    public static async Task WaitUntilAsync(Func<bool> condition)
    {
        var deadline = DateTime.UtcNow.AddSeconds(10);
        while (!condition())
        {
            Assert.True(DateTime.UtcNow < deadline, "condition not met within 10s");
            await Task.Delay(10);
        }
    }
}
