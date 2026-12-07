// Windows-only (ported from windows/spikes/CliSpike/ProcessTree.cs). Used by the process host tests to prove that
// nothing survives; Cue itself never sweeps processes (the job object does the killing).

using Windows.Win32;
using Windows.Win32.System.Diagnostics.ToolHelp;

namespace Cue.Platform.Windows.Processes;

internal static class ProcessTree
{
    internal sealed record Entry(int Pid, int ParentPid);

    internal static unsafe List<Entry> Snapshot()
    {
        var entries = new List<Entry>();
        using var snapshot = PInvoke.CreateToolhelp32Snapshot_SafeHandle(CREATE_TOOLHELP_SNAPSHOT_FLAGS.TH32CS_SNAPPROCESS, 0);
        if (snapshot.IsInvalid)
        {
            return entries;
        }
        var entry = new PROCESSENTRY32W { dwSize = (uint)sizeof(PROCESSENTRY32W) };
        var handle = (global::Windows.Win32.Foundation.HANDLE)snapshot.DangerousGetHandle();
        if (!PInvoke.Process32FirstW(handle, &entry))
        {
            return entries;
        }
        do
        {
            entries.Add(new Entry((int)entry.th32ProcessID, (int)entry.th32ParentProcessID));
        }
        while (PInvoke.Process32NextW(handle, &entry));
        return entries;
    }

    /// <summary>All descendants of <paramref name="rootPid"/>, breadth-first, excluding the root.</summary>
    internal static List<int> Descendants(int rootPid)
    {
        var byParent = Snapshot().ToLookup(entry => entry.ParentPid);
        var result = new List<int>();
        var queue = new Queue<int>([rootPid]);
        var seen = new HashSet<int> { rootPid };
        while (queue.Count > 0)
        {
            foreach (var child in byParent[queue.Dequeue()])
            {
                if (seen.Add(child.Pid))
                {
                    result.Add(child.Pid);
                    queue.Enqueue(child.Pid);
                }
            }
        }
        return result;
    }
}
