// Windows: process identity and ancestry for call detection, hardened from the plan-006 spike's ProcInfo
// (QueryFullProcessImageName + Toolhelp32 parent pids instead of WMI).

using System.Buffers;
using System.Runtime.InteropServices;
using Cue.Core.Audio;
using Microsoft.Win32.SafeHandles;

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
    /// The application root of <paramref name="pid"/>: the topmost ancestor with the same exe name or app family
    /// (for WebView2, starting from the host process). Returns <paramref name="pid"/> when nothing better is known.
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
            if (Parent(node, lookup) is not { } parent || !IsSameApplication(node.ExeName, parent.Node.ExeName))
            {
                break;
            }

            current = parent.Pid;
            node = parent.Node;
        }

        return current;
    }

    private static bool IsSameApplication(string childExe, string parentExe) =>
        string.Equals(parentExe, childExe, StringComparison.Ordinal)
        || (AppFamilies.Match(childExe) is { } family
            && string.Equals(AppFamilies.Match(parentExe)?.Id, family.Id, StringComparison.Ordinal));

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
    private const int InitialPathCapacity = 512;
    private const int MaxPath = 32768;
    private const int ErrorInsufficientBuffer = 122;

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

        var name = ReadImageName(process);
        if (string.IsNullOrEmpty(name))
        {
            return null;
        }

        var created = DetectionNative.GetProcessTimes(process, out var creation, out _, out _, out _) ? creation : 0;
        return (name, created);
    }

    private static string? ReadImageName(SafeProcessHandle process)
    {
        char* initial = stackalloc char[InitialPathCapacity];
        var length = (uint)InitialPathCapacity;
        if (DetectionNative.QueryFullProcessImageName(process, 0, initial, ref length))
        {
            return Path.GetFileName(new ReadOnlySpan<char>(initial, (int)length)).ToString().ToLowerInvariant();
        }

        if (Marshal.GetLastPInvokeError() != ErrorInsufficientBuffer)
        {
            return null;
        }

        var rented = ArrayPool<char>.Shared.Rent(MaxPath);
        try
        {
            length = (uint)rented.Length;
            fixed (char* path = rented)
            {
                if (!DetectionNative.QueryFullProcessImageName(process, 0, path, ref length))
                {
                    return null;
                }
            }

            return Path.GetFileName(rented.AsSpan(0, (int)length)).ToString().ToLowerInvariant();
        }
        finally
        {
            ArrayPool<char>.Shared.Return(rented);
        }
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
