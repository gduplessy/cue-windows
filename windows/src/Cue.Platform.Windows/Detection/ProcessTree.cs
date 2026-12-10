// Windows: process identity and ancestry for call detection, hardened from the plan-006 spike's ProcInfo
// (QueryFullProcessImageName + Toolhelp32 parent pids instead of WMI).

namespace Cue.Platform.Windows.Detection;

/// <summary>One process as seen by the ancestry walk.</summary>
/// <param name="ParentPid">Toolhelp32 parent pid (0 when unknown). May be stale: pids are reused.</param>
/// <param name="ExeName">Lower-cased exe file name.</param>
/// <param name="CreationTime">FILETIME ticks; used to reject a reused parent pid.</param>
internal readonly record struct ProcessNode(int ParentPid, string ExeName, long CreationTime);

/// <summary>Pure ancestry rules over a pid lookup.</summary>
internal static class ProcessAncestry
{
    public const string WebViewExe = "msedgewebview2.exe";

    private const int MaxDepth = 32;

    /// <summary>
    /// For a WebView2 process, the nearest ancestor that is not itself WebView2; <c>null</c> when
    /// <paramref name="pid"/> is not WebView2 or no such ancestor is known.
    /// </summary>
    public static (int Pid, string ExeName)? FindWebViewHost(int pid, Func<int, ProcessNode?> lookup)
    {
        if (lookup(pid) is not { } node || node.ExeName != WebViewExe)
        {
            return null;
        }

        for (var depth = 0; depth < MaxDepth; depth++)
        {
            if (Parent(node, lookup) is not { } parent)
            {
                return null;
            }

            if (parent.Node.ExeName != WebViewExe)
            {
                return (parent.Pid, parent.Node.ExeName);
            }

            node = parent.Node;
        }

        return null;
    }

    /// <summary>
    /// The application root of <paramref name="pid"/>: the topmost ancestor with the same exe name (for WebView2,
    /// starting from the host process). Returns <paramref name="pid"/> when nothing better is known.
    /// </summary>
    public static int FindRoot(int pid, Func<int, ProcessNode?> lookup)
    {
        var current = FindWebViewHost(pid, lookup)?.Pid ?? pid;
        if (lookup(current) is not { } node)
        {
            return current;
        }

        for (var depth = 0; depth < MaxDepth; depth++)
        {
            if (Parent(node, lookup) is not { } parent || parent.Node.ExeName != node.ExeName)
            {
                break;
            }

            current = parent.Pid;
            node = parent.Node;
        }

        return current;
    }

    private static (int Pid, ProcessNode Node)? Parent(ProcessNode child, Func<int, ProcessNode?> lookup)
    {
        // A real parent was created before its child; a later creation time means the pid was reused.
        if (child.ParentPid <= 0 || lookup(child.ParentPid) is not { } parent || parent.CreationTime > child.CreationTime)
        {
            return null;
        }

        return (child.ParentPid, parent);
    }
}

/// <summary>Live process queries.</summary>
internal static unsafe class ProcessTree
{
    private const int MaxPath = 32768;

    /// <summary>Lower-cased exe file name (never the path), or <c>null</c> when the process cannot be opened.</summary>
    public static string? ImageName(int pid) => Query(pid)?.ExeName;

    /// <summary>A lookup for <see cref="ProcessAncestry"/> over one Toolhelp32 snapshot of parent pids.</summary>
    public static Func<int, ProcessNode?> CreateLookup()
    {
        var parents = ParentPids();
        return pid => Query(pid) is { } info
            ? new ProcessNode(parents.GetValueOrDefault(pid), info.ExeName, info.CreationTime)
            : null;
    }

    private static (string ExeName, long CreationTime)? Query(int pid)
    {
        if (pid <= 0)
        {
            return null;
        }

        using var process = DetectionNative.OpenProcess(DetectionNative.ProcessQueryLimitedInformation, false, pid);
        if (process.IsInvalid)
        {
            return null;
        }

        var buffer = new char[MaxPath];
        var length = (uint)buffer.Length;
        fixed (char* path = buffer)
        {
            if (!DetectionNative.QueryFullProcessImageName(process, 0, path, ref length))
            {
                return null;
            }
        }

        var name = Path.GetFileName(new string(buffer, 0, (int)length)).ToLowerInvariant();
        var created = DetectionNative.GetProcessTimes(process, out var creation, out _, out _, out _) ? creation : 0;
        return name.Length == 0 ? null : (name, created);
    }

    private static Dictionary<int, int> ParentPids()
    {
        var parents = new Dictionary<int, int>();
        var snapshot = DetectionNative.CreateToolhelp32Snapshot(DetectionNative.Th32csSnapProcess, 0);
        if (snapshot == -1)
        {
            return parents;
        }

        try
        {
            var entry = new DetectionNative.ProcessEntry32 { Size = (uint)sizeof(DetectionNative.ProcessEntry32) };
            for (var more = DetectionNative.Process32First(snapshot, ref entry); more; more = DetectionNative.Process32Next(snapshot, ref entry))
            {
                parents[(int)entry.ProcessId] = (int)entry.ParentProcessId;
            }
        }
        finally
        {
            DetectionNative.CloseHandle(snapshot);
        }

        return parents;
    }
}
