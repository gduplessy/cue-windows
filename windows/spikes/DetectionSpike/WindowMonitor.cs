using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;

namespace DetectionSpike;

/// <summary>
/// Logs visible top-level window titles for the processes that matter right now
/// (PIDs with an Active audio session, their same-exe root, and exes holding the mic/camera),
/// via EnumWindows + GetWindowThreadProcessId + GetWindowTextW.
/// With --redact-titles, titles are replaced by a short hash and length.
/// </summary>
internal sealed class WindowMonitor
{
    private readonly Timeline _timeline;
    private readonly bool _redact;
    private readonly Dictionary<int, string> _last = new();

    public WindowMonitor(Timeline timeline, bool redact)
    {
        _timeline = timeline;
        _redact = redact;
    }

    private delegate bool EnumWindowsProc(IntPtr hWnd, IntPtr lParam);
    [DllImport("user32.dll")] private static extern bool EnumWindows(EnumWindowsProc cb, IntPtr lParam);
    [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint pid);
    [DllImport("user32.dll")] private static extern bool IsWindowVisible(IntPtr hWnd);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern int GetWindowTextW(IntPtr hWnd, StringBuilder sb, int max);
    [DllImport("user32.dll")] private static extern int GetWindowTextLengthW(IntPtr hWnd);

    public void Poll(IEnumerable<int> sessionPids, IEnumerable<string> consentExes)
    {
        var pids = new HashSet<int>();
        foreach (var pid in sessionPids)
        {
            if (pid <= 0) continue;
            pids.Add(pid);
            var d = ProcInfo.Get(pid);
            pids.Add(d.RootPid);
        }
        var exes = new HashSet<string>(consentExes, StringComparer.OrdinalIgnoreCase);

        var titles = new Dictionary<int, List<string>>();
        EnumWindows((h, _) =>
        {
            if (!IsWindowVisible(h)) return true;
            GetWindowThreadProcessId(h, out var wpid);
            var pid = (int)wpid;
            if (!pids.Contains(pid) && !(exes.Count > 0 && exes.Contains(ProcInfo.Get(pid).Exe))) return true;
            var len = GetWindowTextLengthW(h);
            if (len <= 0) return true;
            var sb = new StringBuilder(len + 1);
            GetWindowTextW(h, sb, sb.Capacity);
            if (!titles.TryGetValue(pid, out var list)) titles[pid] = list = new();
            list.Add(sb.ToString());
            return true;
        }, IntPtr.Zero);

        foreach (var (pid, list) in titles)
        {
            list.Sort(StringComparer.Ordinal);
            var joined = string.Join(" || ", list.Select(Show));
            if (_last.TryGetValue(pid, out var prev) && prev == joined) continue;
            _last[pid] = joined;
            var d = ProcInfo.Get(pid);
            _timeline.Write("window", "", pid, d.Exe, d.ParentExe, "Titles", joined);
        }
    }

    private string Show(string title)
    {
        if (!_redact) return title;
        var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(title)))[..8];
        return $"<redacted {hash} len={title.Length}>";
    }
}
