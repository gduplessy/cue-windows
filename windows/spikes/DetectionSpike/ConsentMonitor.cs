using System.Runtime.InteropServices;
using Microsoft.Win32;
using Microsoft.Win32.SafeHandles;

namespace DetectionSpike;

/// <summary>
/// Read-only watcher for the CapabilityAccessManager consent store
/// (HKCU\...\ConsentStore\{microphone,webcam}). Never writes to the registry.
/// "In use" == LastUsedTimeStart != 0 &amp;&amp; LastUsedTimeStop == 0.
/// Push: RegNotifyChangeKeyValue(subtree) on a dedicated thread. Poll: re-scan every tick.
/// </summary>
internal sealed class ConsentMonitor : IDisposable
{
    private const string Root = @"Software\Microsoft\Windows\CurrentVersion\CapabilityAccessManager\ConsentStore";
    private static readonly string[] Capabilities = ["microphone", "webcam"];

    private readonly Timeline _timeline;
    private readonly object _gate = new();
    private readonly Dictionary<string, bool> _inUse = new();
    private readonly CancellationTokenSource _cts = new();
    private Thread? _pushThread;

    public ConsentMonitor(Timeline timeline) => _timeline = timeline;

    public IReadOnlyList<string> InUse(string capability)
    {
        lock (_gate)
        {
            return _inUse.Where(kv => kv.Value && kv.Key.StartsWith(capability + "|", StringComparison.Ordinal))
                .Select(kv => kv.Key.Split('|')[2]).Distinct().ToList();
        }
    }

    /// <summary>Exe file names currently holding the mic (non-packaged entries only).</summary>
    public IReadOnlyList<string> InUseExeNames()
    {
        lock (_gate)
        {
            return _inUse.Where(kv => kv.Value).Select(kv => kv.Key.Split('|'))
                .Where(p => p[1] == "nonpackaged").Select(p => p[2]).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        }
    }

    public void StartPush()
    {
        _pushThread = new Thread(PushLoop) { IsBackground = true, Name = "consent-push" };
        _pushThread.Start();
    }

    public void Poll(bool initial) => Scan(initial ? "via=initial" : "via=poll", initial);

    private void Scan(string via, bool initial)
    {
        lock (_gate)
        {
            foreach (var cap in Capabilities)
            {
                using var capKey = Registry.CurrentUser.OpenSubKey($@"{Root}\{cap}", writable: false);
                if (capKey is null) continue;
                foreach (var sub in capKey.GetSubKeyNames())
                {
                    if (sub == "NonPackaged")
                    {
                        using var np = capKey.OpenSubKey(sub, writable: false);
                        if (np is null) continue;
                        foreach (var app in np.GetSubKeyNames())
                        {
                            using var k = np.OpenSubKey(app, writable: false);
                            if (k is not null) Check(cap, "nonpackaged", app, k, via, initial);
                        }
                    }
                    else
                    {
                        using var k = capKey.OpenSubKey(sub, writable: false);
                        if (k is not null) Check(cap, "packaged", sub, k, via, initial);
                    }
                }
            }
        }
    }

    private void Check(string cap, string kind, string keyName, RegistryKey k, string via, bool initial)
    {
        var start = ReadQword(k, "LastUsedTimeStart");
        var stop = ReadQword(k, "LastUsedTimeStop");
        var inUse = start != 0 && stop == 0;
        // keyName for non-packaged is the full exe path with '\' -> '#'. Identity = exe file name + path hash.
        var exe = kind == "nonpackaged" ? keyName[(keyName.LastIndexOf('#') + 1)..] : keyName;
        var id = $"{cap}|{kind}|{exe}|{(uint)keyName.GetHashCode(StringComparison.OrdinalIgnoreCase):x8}";
        var had = _inUse.TryGetValue(id, out var prev);
        _inUse[id] = inUse;
        if (initial ? inUse : (had ? prev != inUse : inUse))
        {
            var detail = $"{via} {kind} start={Fmt(start)} stop={Fmt(stop)} path={Redact(keyName, kind)}";
            var pid = -1; var parent = "";
            _timeline.Write("consent", cap, pid, exe, parent, inUse ? "InUse" : "Released", detail);
        }
    }

    private static string Redact(string keyName, string kind)
    {
        if (kind != "nonpackaged") return keyName;
        var path = keyName.Replace('#', '\\');
        var profile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        return path.Replace(profile, "%USERPROFILE%", StringComparison.OrdinalIgnoreCase);
    }

    private static long ReadQword(RegistryKey k, string name)
    {
        try { return k.GetValue(name) is long l ? l : 0; } catch { return 0; }
    }

    private static string Fmt(long ft) =>
        ft <= 0 ? "0" : DateTime.FromFileTimeUtc(ft).ToString("HH:mm:ss.fff", System.Globalization.CultureInfo.InvariantCulture);

    // ---- push via RegNotifyChangeKeyValue ----

    [DllImport("advapi32.dll")]
    private static extern int RegOpenKeyEx(IntPtr hKey, string subKey, int options, int samDesired, out SafeRegistryHandle result);

    [DllImport("advapi32.dll")]
    private static extern int RegNotifyChangeKeyValue(SafeRegistryHandle hKey, bool watchSubtree, int notifyFilter, SafeWaitHandle hEvent, bool asynchronous);

    private static readonly IntPtr HKEY_CURRENT_USER = unchecked((IntPtr)(int)0x80000001);
    private const int KEY_NOTIFY = 0x0010;
    private const int REG_NOTIFY_CHANGE_NAME = 0x1;
    private const int REG_NOTIFY_CHANGE_LAST_SET = 0x4;

    private void PushLoop()
    {
        if (RegOpenKeyEx(HKEY_CURRENT_USER, Root, 0, KEY_NOTIFY, out var h) != 0)
        {
            _timeline.Write("consent", "", -1, "", "", "PushError", "RegOpenKeyEx failed");
            return;
        }
        using (h)
        using (var ev = new AutoResetEvent(false))
        {
            while (!_cts.IsCancellationRequested)
            {
                var rc = RegNotifyChangeKeyValue(h, true, REG_NOTIFY_CHANGE_NAME | REG_NOTIFY_CHANGE_LAST_SET, ev.SafeWaitHandle, true);
                if (rc != 0)
                {
                    _timeline.Write("consent", "", -1, "", "", "PushError", "RegNotifyChangeKeyValue rc=" + rc);
                    return;
                }
                if (WaitHandle.WaitAny([ev, _cts.Token.WaitHandle]) == 1) return;
                Scan("via=push RegNotifyChangeKeyValue", initial: false);
            }
        }
    }

    public void Dispose() => _cts.Cancel();
}
