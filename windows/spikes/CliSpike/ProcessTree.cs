using Windows.Win32;
using Windows.Win32.Foundation;
using Windows.Win32.System.Diagnostics.ToolHelp;

namespace CliSpike;

public sealed record ProcInfo(int Pid, int ParentPid, string Exe);

public static unsafe class ProcessTree
{
    public static List<ProcInfo> Snapshot()
    {
        var list = new List<ProcInfo>();
        HANDLE snap = PInvoke.CreateToolhelp32Snapshot(CREATE_TOOLHELP_SNAPSHOT_FLAGS.TH32CS_SNAPPROCESS, 0);
        if (snap.Value == (void*)-1 || snap.IsNull) return list;
        try
        {
            var e = new PROCESSENTRY32W { dwSize = (uint)sizeof(PROCESSENTRY32W) };
            if (!PInvoke.Process32FirstW(snap, &e)) return list;
            do
            {
                list.Add(new ProcInfo((int)e.th32ProcessID, (int)e.th32ParentProcessID, new string((char*)&e.szExeFile)));
            } while (PInvoke.Process32NextW(snap, &e));
        }
        finally { PInvoke.CloseHandle(snap); }
        return list;
    }

    /// <summary>All descendants of root (breadth-first), excluding root itself.</summary>
    public static List<ProcInfo> Descendants(int rootPid)
    {
        var all = Snapshot();
        var byParent = all.ToLookup(p => p.ParentPid);
        var result = new List<ProcInfo>();
        var queue = new Queue<int>([rootPid]);
        var seen = new HashSet<int> { rootPid };
        while (queue.Count > 0)
        {
            foreach (var child in byParent[queue.Dequeue()])
            {
                if (!seen.Add(child.Pid)) continue;
                result.Add(child);
                queue.Enqueue(child.Pid);
            }
        }
        return result;
    }
}
