using System.Diagnostics;
using System.IO;
using System.Text;
using System.Windows.Automation;
using Clipboard_ = System.Windows.Clipboard;

namespace StealthSpike;

internal static class Classifier
{
    public static string Classify((byte R, byte G, byte B) p)
    {
        if (p.R > 200 && p.G < 60 && p.B > 200) return "Visible";
        if (p.R < 40 && p.G > 150 && p.B < 40) return "Hidden";
        if (p.R < 25 && p.G < 25 && p.B < 25) return "Black box";
        return "Unknown";
    }

    public static string Describe(Frame f, Native.POINT pt)
    {
        if (!f.Contains(pt.X, pt.Y)) return "OutOfFrame";
        var p = f.Pixel(pt.X, pt.Y);
        return $"{Classify(p)} rgb({p.R},{p.G},{p.B})";
    }
}

internal static class SelfTest
{
    private static readonly StringBuilder Log = new();
    private static string _out = "";

    private static void W(string s)
    {
        Log.AppendLine(s);
        File.WriteAllText(Path.Combine(_out, "selftest.txt"), Log.ToString());
    }

    private static string ModeName(uint m) => m switch { Native.WDA_NONE => "WDA_NONE", Native.WDA_MONITOR => "WDA_MONITOR", _ => "WDA_EXCLUDEFROMCAPTURE" };

    public static void Run(TestContext c, string sections = "all", int focusRounds = 1)
    {
        bool On(string name) => sections == "all" || sections.Split(',').Contains(name);
        _out = c.OutDir;
        W($"# StealthSpike self-test  {DateTime.Now:yyyy-MM-dd HH:mm:ss}");
        W($"OS: {Environment.OSVersion.VersionString}  build={Environment.OSVersion.Version.Build}");
        W($"Primary: {Native.GetSystemMetrics(0)}x{Native.GetSystemMetrics(1)} px; virtual: {Native.GetSystemMetrics(78)}x{Native.GetSystemMetrics(79)}");
        foreach (var h in c.Huds)
            W($"{h.Kind}: hwnd=0x{h.Hwnd.ToInt64():X} rect={h.ScreenRect()} exstyle={c.Ui(h.ExStyleSummary)} marker=({c.Ui(h.MarkerCenter).X},{c.Ui(h.MarkerCenter).Y})");

        if (On("capture")) CaptureMatrix(c);
        if (On("persist")) Persistence(c);
        if (On("focus")) FocusAndAltTab(c, focusRounds);
        if (On("edge")) TopmostEdge(c);
        if (On("ppt")) TopmostPowerPoint(c);
        W("\nDONE");
    }

    // ------------------------------------------------------------------ capture matrix
    private static void CaptureMatrix(TestContext c)
    {
        W("\n## Capture matrix (API level)");
        foreach (uint mode in new[] { Native.WDA_NONE, Native.WDA_EXCLUDEFROMCAPTURE, Native.WDA_MONITOR, Native.WDA_NONE })
        {
            W($"\n### {ModeName(mode)}");
            foreach (var h in c.Huds)
            {
                var r = c.Ui(() => h.SetAffinity(mode));
                W($"- {h.Kind}: SetWindowDisplayAffinity(0x{mode:X2}) ok={r.Ok} err={r.Win32Error} readback=0x{r.Readback:X2}");
            }
            Thread.Sleep(800);
            IntPtr bdHwnd = c.Ui(() => new System.Windows.Interop.WindowInteropHelper(c.Backdrop).Handle);
            Native.GetWindowRect(bdHwnd, out var bdr);
            string tag = $"{ModeName(mode)}";

            void Row(string method, Func<Frame> cap)
            {
                try
                {
                    var f = cap();
                    var cells = c.Huds.Select(h => $"{h.Kind}={Classifier.Describe(f, c.Ui(h.MarkerCenter))}");
                    W($"- {method}: {string.Join("; ", cells)}");
                    f.SaveCrop(Path.Combine(_out, "captures", $"{tag}_{method}.png"), bdr.Left, bdr.Top, bdr.Width, bdr.Height);
                }
                catch (Exception ex) { W($"- {method}: ERROR {ex.GetType().Name}: {ex.Message}"); }
            }

            Row("GDI_BitBlt_ScreenDC", () => Capture.GdiScreen(0, 0, Native.GetSystemMetrics(0), Native.GetSystemMetrics(1)));
            Row("DXGI_DesktopDuplication", Capture.DxgiDuplication);
            Row("WGC_Monitor", Capture.WgcMonitor);
            foreach (var h in c.Huds)
            {
                try
                {
                    var f = Capture.PrintWindowOf(h.Hwnd);
                    W($"- PrintWindow({h.Kind} hwnd, PW_RENDERFULLCONTENT): {Classifier.Describe(f, c.Ui(h.MarkerCenter))}");
                    f.SaveCrop(Path.Combine(_out, "captures", $"{tag}_PrintWindow_{h.Kind}.png"), f.OriginX, f.OriginY, f.Width, f.Height);
                }
                catch (Exception ex) { W($"- PrintWindow({h.Kind}): ERROR {ex.Message}"); }
            }
        }
    }

    // ------------------------------------------------------------------ affinity persistence
    private static void Persistence(TestContext c)
    {
        W("\n## Affinity persistence across Hide/Show");
        foreach (var h in c.Huds)
        {
            c.Ui(() => h.SetAffinity(Native.WDA_EXCLUDEFROMCAPTURE));
            c.Ui(h.Hide);
            Thread.Sleep(300);
            c.Ui(h.Show);
            Thread.Sleep(500);
            Native.GetWindowDisplayAffinity(h.Hwnd, out uint rb);
            bool fgSelf = Native.GetForegroundWindow() == h.Hwnd;
            W($"- {h.Kind}: after Hide/Show readback=0x{rb:X2}; Show() activated it={fgSelf}; exstyle={c.Ui(h.ExStyleSummary)}");
        }
    }

    // ------------------------------------------------------------------ focus + Alt+Tab
    private static void FocusAndAltTab(TestContext c, int rounds)
    {
        W("\n## Focus (click HUD while a separate-process 'call app' window is foreground and receiving typing)");
        // A dedicated target process (this exe in --typing-target mode) instead of Notepad: Notepad restores
        // previous-session tabs, so typing into it could edit the user's documents.
        string typedFile = Path.Combine(_out, "typed.txt");
        File.Delete(typedFile);
        var exe = Environment.ProcessPath!;
        using var target = Process.Start(new ProcessStartInfo(exe, $"--typing-target \"{typedFile}\"") { UseShellExecute = false })!;
        IntPtr np = IntPtr.Zero;
        for (int i = 0; i < 40 && np == IntPtr.Zero; i++)
        {
            Thread.Sleep(250);
            np = Native.TopLevelWindows(h => Native.TitleOf(h) == "StealthSpike TYPING TARGET" && Native.IsWindowVisible(h)).FirstOrDefault();
        }
        if (np == IntPtr.Zero) { W("- typing target window not found; focus test SKIPPED"); return; }
        Thread.Sleep(800);
        bool fgOk = Native.ForceForeground(np);
        W($"- target {Native.Describe(np)} foreground={fgOk}");
        Native.TypeText("start ");

        var expected = new StringBuilder("start ");
        for (int round = 1; round <= rounds; round++)
        foreach (var h in c.Huds)
        {
            foreach (var (what, pt) in new[] { ("toggle button", c.Ui(h.ToggleCenter)), ("body", c.Ui(h.BodyPoint)) })
            {
                Native.ForceForeground(np);
                uint before = h.CurrentMode;
                // trace every foreground transition during the click
                var trace = new List<IntPtr> { Native.GetForegroundWindow() };
                bool tracing = true;
                var tr = new Thread(() => { while (tracing) { var f = Native.GetForegroundWindow(); if (f != trace[^1]) lock (trace) trace.Add(f); Thread.Sleep(2); } });
                tr.Start();
                var at = Native.ClickAt(pt.X, pt.Y);
                Thread.Sleep(400);
                IntPtr fg1 = Native.GetForegroundWindow();
                tracing = false; tr.Join();
                string cursorNote = (at.X == pt.X && at.Y == pt.Y) ? "cursor on target" : $"CURSOR MOVED BY USER to ({at.X},{at.Y})";
                string traceStr = string.Join(" -> ", trace.Select(x => x == np ? "target" : x == h.Hwnd ? "HUD" : Native.ClassOf(x)));
                bool active = c.Ui(() => h.IsActive);
                string token = $"{h.Kind[0]}{what[0]}{round} ";
                expected.Append(token);
                Native.TypeText(token);
                Thread.Sleep(200);
                IntPtr fg2 = Native.GetForegroundWindow();
                W($"- click {h.Kind} {what} @({pt.X},{pt.Y}): foreground after click = {(fg1 == np ? "target (OK)" : Native.Describe(fg1))}; " +
                  $"after typing '{token.Trim()}' = {(fg2 == np ? "target (OK)" : Native.Describe(fg2))}; WPF IsActive={active}; " +
                  $"click handled: stealth {ModeName(before)} -> {ModeName(h.CurrentMode)}; {cursorNote}; fg trace: {traceStr}");
            }
            c.Ui(() => h.SetAffinity(Native.WDA_EXCLUDEFROMCAPTURE));
        }
        Thread.Sleep(300);
        string typed = File.Exists(typedFile) ? File.ReadAllText(typedFile) : "<none>";
        W($"- text received by target process: '{typed}' (expected '{expected}'); match={typed == expected.ToString()}");

        W("\n## Alt+Tab");
        Native.ForceForeground(np);
        Native.Send(Native.Key(Native.VK_MENU, false));
        Thread.Sleep(80);
        Native.Send(Native.Key(Native.VK_TAB, false), Native.Key(Native.VK_TAB, true));
        Thread.Sleep(1500);
        var names = new List<string>();
        string switcher = "";
        var t = new Thread(() =>
        {
            try
            {
                foreach (AutomationElement win in AutomationElement.RootElement.FindAll(TreeScope.Children, Condition.TrueCondition))
                {
                    string cls = win.Current.ClassName, nm = win.Current.Name;
                    if (cls is "XamlExplorerHostIslandWindow" or "MultitaskingViewFrame" or "TaskSwitcherWnd" || nm.Contains("Task Switching") || nm.Contains("Task switching"))
                    {
                        var items = win.FindAll(TreeScope.Descendants, new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.ListItem));
                        if (items.Count == 0) continue;
                        switcher = $"{cls} '{nm}'";
                        foreach (AutomationElement it in items) names.Add(it.Current.Name);
                    }
                }
            }
            catch (Exception ex) { names.Add("UIA error: " + ex.Message); }
        });
        t.SetApartmentState(ApartmentState.MTA);
        t.Start(); t.Join(10000);
        Native.Send(Native.Key(Native.VK_ESCAPE, false), Native.Key(Native.VK_ESCAPE, true));
        Thread.Sleep(80);
        Native.Send(Native.Key(Native.VK_MENU, true));
        W($"- switcher window: {(switcher == "" ? "<not found>" : switcher)}; {names.Count} items (titles of other apps redacted)");
        foreach (var n in names.Where(n => n.Contains("StealthSpike"))) W($"  - {n}");
        foreach (var h in c.Huds) W($"- {h.Kind} HUD listed in Alt+Tab: {names.Any(n => n.Contains("StealthSpike " + h.Kind))}");
        W($"- positive controls listed: TYPING TARGET={names.Any(n => n.Contains("TYPING TARGET"))}, BACKDROP (WPF ShowInTaskbar=false, no TOOLWINDOW)={names.Any(n => n.Contains("BACKDROP"))}");

        PostMessage(np, 0x0010 /* WM_CLOSE */, IntPtr.Zero, IntPtr.Zero);
        target.WaitForExit(5000);
    }

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern bool PostMessage(IntPtr hwnd, uint msg, IntPtr w, IntPtr l);

    // ------------------------------------------------------------------ topmost
    private static void CheckOnTop(TestContext c, string label, IntPtr target, Native.RECT targetRect)
    {
        foreach (var h in c.Huds)
        {
            var hr = h.ScreenRect();
            int cx = (hr.Left + hr.Right) / 2, cy = (hr.Top + hr.Bottom) / 2;
            bool covered = cx >= targetRect.Left && cx < targetRect.Right && cy >= targetRect.Top && cy < targetRect.Bottom;
            if (!covered)
            {
                // move the HUD onto the monitor that hosts the fullscreen window
                Native.SetWindowPos(h.Hwnd, Native.HWND_TOPMOST, targetRect.Left + 200 + (h.Kind == "OPAQUE" ? 0 : 600), targetRect.Top + 200, 0, 0,
                    Native.SWP_NOSIZE | Native.SWP_NOACTIVATE);
                Thread.Sleep(400);
                hr = h.ScreenRect();
                cx = (hr.Left + hr.Right) / 2; cy = (hr.Top + hr.Bottom) / 2;
            }
            IntPtr at = Native.GetAncestor(Native.WindowFromPoint(new Native.POINT(cx, cy)), Native.GA_ROOT);
            W($"- {label}: {h.Kind} at ({cx},{cy}) -> WindowFromPoint root = {(at == h.Hwnd ? "HUD (on top: YES)" : Native.Describe(at) + " (on top: NO)")}");
        }
        IntPtr fg = Native.GetForegroundWindow();
        W($"- {label}: foreground = {(fg == target ? "the fullscreen window" : Native.Describe(fg))}");
    }

    private static void TopmostEdge(TestContext c)
    {
        W("\n## Topmost over borderless-fullscreen browser (Edge --start-fullscreen, isolated profile)");
        foreach (var h in c.Huds) c.Ui(() => h.SetAffinity(Native.WDA_NONE)); // visible in evidence screenshots
        string edge = @"C:\Program Files (x86)\Microsoft\Edge\Application\msedge.exe";
        if (!File.Exists(edge)) { W("- Edge not installed; SKIPPED"); return; }
        string profile = Path.Combine(_out, "edge-profile");
        var t0 = DateTime.Now.AddSeconds(-1);
        var psi = new ProcessStartInfo(edge,
            $"--user-data-dir=\"{profile}\" --no-first-run --no-default-browser-check --window-position=0,0 --start-fullscreen --new-window \"data:text/html,<body style='background:%2300f'></body>\"")
        { UseShellExecute = false };
        using var p = Process.Start(psi)!;
        try
        {
            IntPtr win = IntPtr.Zero;
            Native.RECT r = default;
            for (int i = 0; i < 60; i++)
            {
                Thread.Sleep(250);
                win = Native.TopLevelWindows(h =>
                {
                    if (!Native.IsWindowVisible(h) || Native.ClassOf(h) != "Chrome_WidgetWin_1") return false;
                    Native.GetWindowThreadProcessId(h, out uint pid);
                    Native.GetWindowRect(h, out var rr);
                    try
                    {
                        var wp = Process.GetProcessById((int)pid);
                        return wp.ProcessName == "msedge" && wp.StartTime >= t0 && rr.Width >= 1000;
                    }
                    catch { return false; }
                }).FirstOrDefault();
                if (win != IntPtr.Zero) { Native.GetWindowRect(win, out r); if (r.Left == 0 && r.Width == Native.GetSystemMetrics(0)) break; }
            }
            if (win == IntPtr.Zero) { W("- Edge window not found; SKIPPED"); return; }
            Thread.Sleep(1500);
            Native.ForceForeground(win);
            Thread.Sleep(800);
            Native.GetWindowRect(win, out r);
            W($"- Edge window {Native.Describe(win)} rect={r} (primary is {Native.GetSystemMetrics(0)}x{Native.GetSystemMetrics(1)})");
            CheckOnTop(c, "Edge fullscreen", win, r);
            var shot = Capture.GdiScreen(r.Left, r.Top, r.Width, r.Height);
            shot.SaveCrop(Path.Combine(_out, "captures", "topmost-edge.png"), r.Left, r.Top, r.Width, r.Height);
        }
        finally
        {
            // close only the window(s) of the isolated-profile instance; its browser process then exits
            foreach (var w in Native.TopLevelWindows(h => Native.ClassOf(h) == "Chrome_WidgetWin_1" && Native.IsWindowVisible(h)))
            {
                Native.GetWindowThreadProcessId(w, out uint pid);
                try { var wp = Process.GetProcessById((int)pid); if (wp.ProcessName == "msedge" && wp.StartTime >= t0) PostMessage(w, 0x0010, IntPtr.Zero, IntPtr.Zero); } catch { }
            }
            Thread.Sleep(500);
            ResetHudPositions(c);
        }
    }

    private static void ResetHudPositions(TestContext c) => c.Ui(() =>
    {
        c.Huds[0].Left = 140; c.Huds[0].Top = 140; c.Huds[1].Left = 640; c.Huds[1].Top = 140;
    });

    private static void TopmostPowerPoint(TestContext c)
    {
        W("\n## Topmost over PowerPoint slideshow");
        bool alreadyRunning = Process.GetProcessesByName("POWERPNT").Length > 0;
        if (alreadyRunning) { W("- PowerPoint already running; SKIPPED to avoid touching the user's session"); return; }
        var type = Type.GetTypeFromProgID("PowerPoint.Application");
        if (type == null) { W("- PowerPoint not registered; SKIPPED"); return; }
        dynamic? ppt = null; dynamic? pres = null;
        uint pptPid = 0;
        var t = new Thread(() =>
        {
            try
            {
                ppt = Activator.CreateInstance(type)!;
                ppt.Visible = -1;
                pres = ppt.Presentations.Add(-1);
                dynamic slide = pres.Slides.Add(1, 12);
                slide.FollowMasterBackground = 0;
                slide.Background.Fill.ForeColor.RGB = 0xFF0000; // BGR -> blue
                pres.SlideShowSettings.ShowPresenterView = 0;
                pres.SlideShowSettings.Run();
                Thread.Sleep(3000);

                IntPtr win = Native.TopLevelWindows(h => Native.ClassOf(h) == "screenClass" && Native.IsWindowVisible(h)).FirstOrDefault();
                if (win == IntPtr.Zero) { W("- slideshow window (screenClass) not found"); return; }
                Native.GetWindowThreadProcessId(win, out pptPid);
                Native.ForceForeground(win);
                Thread.Sleep(1000);
                Native.GetWindowRect(win, out var r);
                W($"- slideshow window {Native.Describe(win)} rect={r}");
                CheckOnTop(c, "PowerPoint slideshow", win, r);
                var shot = Capture.GdiScreen(r.Left, r.Top, r.Width, r.Height);
                shot.SaveCrop(Path.Combine(_out, "captures", "topmost-powerpoint.png"), r.Left, r.Top, r.Width, r.Height);
            }
            catch (Exception ex) { W($"- PowerPoint automation ERROR: {ex.GetType().Name}: {ex.Message}"); }
            finally
            {
                try { pres?.SlideShowWindow.View.Exit(); } catch { }
                try { if (pres != null) { pres.Saved = -1; pres.Close(); } } catch { }
                try { ppt?.Quit(); } catch { }
            }
        });
        t.SetApartmentState(ApartmentState.STA);
        t.Start();
        if (!t.Join(60000)) W("- PowerPoint test timed out");
        Thread.Sleep(2000);
        if (pptPid != 0)
        {
            try { var pp = Process.GetProcessById((int)pptPid); pp.Kill(); W("- PowerPoint instance started by the test did not exit after Quit(); killed it"); } catch { }
        }
        ResetHudPositions(c);
    }
}

internal static class HoldMode
{
    public static void Run(TestContext c, int seconds, string aff, string actions = "")
    {
        IntPtr bdHwnd = c.Ui(() => new System.Windows.Interop.WindowInteropHelper(c.Backdrop).Handle);
        Native.GetWindowRect(bdHwnd, out var bdr);
        uint mode = aff switch { "monitor" => Native.WDA_MONITOR, "none" => Native.WDA_NONE, _ => Native.WDA_EXCLUDEFROMCAPTURE };
        string log = Path.Combine(c.OutDir, "hold.txt");
        void W(string s) => File.AppendAllText(log, s + Environment.NewLine);
        foreach (var h in c.Huds)
        {
            var r = c.Ui(() => h.SetAffinity(mode));
            W($"{DateTime.Now:HH:mm:ss} {h.Kind} affinity 0x{mode:X2} ok={r.Ok} readback=0x{r.Readback:X2} marker=({c.Ui(h.MarkerCenter).X},{c.Ui(h.MarkerCenter).Y})");
        }
        W($"{DateTime.Now:HH:mm:ss} READY; watching clipboard for {seconds}s; auto actions: '{actions}'");
        uint seq = Native.GetClipboardSequenceNumber();
        int n = 0;
        var end = DateTime.UtcNow.AddSeconds(seconds);
        var pending = new Queue<string>(actions.Split(',', StringSplitOptions.RemoveEmptyEntries));
        var nextAction = DateTime.UtcNow.AddSeconds(1);
        while (DateTime.UtcNow < end)
        {
            Thread.Sleep(250);
            if (pending.Count > 0 && DateTime.UtcNow >= nextAction)
            {
                string a = pending.Dequeue();
                nextAction = DateTime.UtcNow.AddSeconds(5);
                if (a == "altprtsc")
                {
                    bool fg = Native.ForceForeground(bdHwnd);
                    W($"{DateTime.Now:HH:mm:ss} action Alt+PrintScreen with BACKDROP foreground={fg}");
                    Native.Send(Native.Key(Native.VK_MENU, false), Native.Key(0x2C, false), Native.Key(0x2C, true), Native.Key(Native.VK_MENU, true));
                }
                else if (a == "prtsc")
                {
                    W($"{DateTime.Now:HH:mm:ss} action PrintScreen key");
                    Native.Send(Native.Key(0x2C, false), Native.Key(0x2C, true));
                    Thread.Sleep(2500);
                    IntPtr fg = Native.GetForegroundWindow();
                    W($"{DateTime.Now:HH:mm:ss}   foreground 2.5s after PrintScreen: {Native.Describe(fg)}");
                }
                else if (a == "esc")
                {
                    W($"{DateTime.Now:HH:mm:ss} action Escape");
                    Native.Send(Native.Key(Native.VK_ESCAPE, false), Native.Key(Native.VK_ESCAPE, true));
                }
            }
            uint s = Native.GetClipboardSequenceNumber();
            if (s == seq) continue;
            seq = s;
            Thread.Sleep(300);
            var img = c.Ui(() =>
            {
                for (int i = 0; i < 5; i++)
                {
                    try { if (Clipboard_.ContainsImage()) { var b = Clipboard_.GetImage(); b?.Freeze(); return b; } return null; }
                    catch { Thread.Sleep(100); }
                }
                return null;
            });
            if (img == null) { W($"{DateTime.Now:HH:mm:ss} clipboard changed (no image)"); continue; }
            int vx = Native.GetSystemMetrics(76), vy = Native.GetSystemMetrics(77);
            int ox = 0, oy = 0;
            if (img.PixelWidth == Native.GetSystemMetrics(78)) { ox = vx; oy = vy; }
            else if (img.PixelWidth == bdr.Width && img.PixelHeight == bdr.Height) { ox = bdr.Left; oy = bdr.Top; }
            var f = c.Ui(() => Frame.FromBitmapSource(img, ox, oy));
            n++;
            var cells = c.Huds.Select(h => $"{h.Kind}={Classifier.Describe(f, c.Ui(h.MarkerCenter))}");
            W($"{DateTime.Now:HH:mm:ss} clip#{n} {img.PixelWidth}x{img.PixelHeight}: {string.Join("; ", cells)}");
            c.Ui(() => f.SaveCrop(Path.Combine(c.OutDir, "captures", $"clip{n}.png"), 100, 100, 1500, 700));
        }
        W($"{DateTime.Now:HH:mm:ss} END");
    }
}
