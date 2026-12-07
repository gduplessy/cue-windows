using System.Collections.Concurrent;
using System.Management;
using System.Text.RegularExpressions;

namespace DetectionSpike;

internal sealed record ProcessDetails(
    int Pid,
    string Exe,
    string? Path,
    int ParentPid,
    string ParentExe,
    string Marker,
    int RootPid,
    string RootExe);

/// <summary>
/// Resolves exe, parent exe and Chromium/Electron command-line markers
/// (<c>--type=utility --utility-sub-type=audio.mojom.AudioService</c>) for a PID.
/// One WMI query per new PID, cached for the life of the run.
/// </summary>
internal static partial class ProcInfo
{
    private static readonly ConcurrentDictionary<int, ProcessDetails> Cache = new();

    [GeneratedRegex(@"--type=(?<t>[^\s""]+)")]
    private static partial Regex TypeRx();

    [GeneratedRegex(@"--utility-sub-type=(?<t>[^\s""]+)")]
    private static partial Regex SubTypeRx();

    public static ProcessDetails Get(int pid)
    {
        if (pid <= 0) return new ProcessDetails(pid, pid == 0 ? "<system>" : "<unknown>", null, -1, "", "", pid, "");
        return Cache.GetOrAdd(pid, Resolve);
    }

    private static (string exe, string? path, int ppid, string cmd)? Query(int pid)
    {
        try
        {
            using var searcher = new ManagementObjectSearcher(
                $"SELECT Name, ExecutablePath, ParentProcessId, CommandLine FROM Win32_Process WHERE ProcessId = {pid}");
            foreach (ManagementObject mo in searcher.Get())
            {
                using (mo)
                {
                    return ((string?)mo["Name"] ?? "?", (string?)mo["ExecutablePath"],
                        Convert.ToInt32(mo["ParentProcessId"] ?? 0), (string?)mo["CommandLine"] ?? "");
                }
            }
        }
        catch (ManagementException) { }
        return null;
    }

    private static ProcessDetails Resolve(int pid)
    {
        var self = Query(pid);
        if (self is null) return new ProcessDetails(pid, "<exited>", null, -1, "", "", pid, "<exited>");
        var (exe, path, ppid, cmd) = self.Value;

        var marker = "";
        var t = TypeRx().Match(cmd);
        if (t.Success)
        {
            marker = "--type=" + t.Groups["t"].Value;
            var st = SubTypeRx().Match(cmd);
            if (st.Success) marker += " --utility-sub-type=" + st.Groups["t"].Value;
        }

        var parent = ppid > 0 ? Query(ppid) : null;
        var parentExe = parent?.exe ?? "";

        // Walk up while the parent has the same exe name (chrome.exe -> chrome.exe browser process).
        int rootPid = pid; string rootExe = exe;
        int cursor = ppid; var guard = 0;
        var curParent = parent;
        while (curParent is not null && string.Equals(curParent.Value.exe, exe, StringComparison.OrdinalIgnoreCase) && guard++ < 8)
        {
            rootPid = cursor; rootExe = curParent.Value.exe;
            cursor = curParent.Value.ppid;
            curParent = cursor > 0 ? Query(cursor) : null;
        }

        return new ProcessDetails(pid, exe, path, ppid, parentExe, marker, rootPid, rootExe);
    }
}
