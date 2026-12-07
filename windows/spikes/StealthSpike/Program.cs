using System.IO;
using System.Windows;

namespace StealthSpike;

/// <summary>
/// Modes:
///   --typing-target &lt;file&gt;      separate-process stand-in for the call app (focus test).
///   (no args)                       interactive: OPAQUE + TRANSPARENT HUDs with Stealth toggles.
///   --selftest &lt;outdir&gt; [sections] [focusRounds]  sections = all | capture,persist,focus,edge,ppt;
///                                   automated: affinity readback, API capture matrix, focus, Alt+Tab, topmost.
///   --hold &lt;outdir&gt; &lt;sec&gt; [mode] [actions: altprtsc,prtsc,esc]   backdrop + HUDs with stealth set (exclude|monitor|none); every new clipboard
///                                   image (PrintScreen, Win+Shift+S, ...) is classified and saved.
/// </summary>
internal static class Program
{
    [STAThread]
    public static int Main(string[] args)
    {
        var app = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
        string mode = args.Length > 0 ? args[0] : "";
        int exit = 0;

        if (mode == "--typing-target")
        {
            var tb = new System.Windows.Controls.TextBox { FontSize = 18, AcceptsReturn = true };
            tb.TextChanged += (_, _) => File.WriteAllText(args[1], tb.Text);
            var w = new Window
            {
                Title = "StealthSpike TYPING TARGET", Width = 600, Height = 200, Left = 100, Top = 520,
                WindowStartupLocation = WindowStartupLocation.Manual, Content = tb,
            };
            w.Loaded += (_, _) => tb.Focus();
            w.Closed += (_, _) => app.Shutdown();
            w.Show();
            app.Run();
            return 0;
        }

        var opaque = new HudWindow("OPAQUE", transparent: false, 140, 140);
        var transparent = new HudWindow("TRANSPARENT", transparent: true, 640, 140);

        if (mode == "--selftest" || mode == "--hold")
        {
            string outDir = Path.GetFullPath(args.Length > 1 ? args[1] : "spike-out");
            Directory.CreateDirectory(outDir);
            var backdrop = new BackdropWindow(100, 100, 1000, 380);
            backdrop.Show();
            opaque.Show();
            transparent.Show();
            var ctx = new TestContext(app, outDir, backdrop, [opaque, transparent]);

            Task.Run(() =>
            {
                try
                {
                    Thread.Sleep(1500); // let WPF render
                    if (mode == "--selftest") SelfTest.Run(ctx, args.Length > 2 ? args[2] : "all", args.Length > 3 ? int.Parse(args[3]) : 1);
                    else
                    {
                        int seconds = args.Length > 2 ? int.Parse(args[2]) : 120;
                        string aff = args.Length > 3 ? args[3] : "exclude";
                        HoldMode.Run(ctx, seconds, aff, args.Length > 4 ? args[4] : "");
                    }
                }
                catch (Exception ex)
                {
                    File.AppendAllText(Path.Combine(outDir, "error.txt"), ex.ToString());
                    exit = 1;
                }
                finally
                {
                    app.Dispatcher.Invoke(app.Shutdown);
                }
            });
        }
        else
        {
            opaque.Show();
            transparent.Show();
            opaque.Closed += (_, _) => app.Shutdown();
            transparent.Closed += (_, _) => app.Shutdown();
        }

        app.Run();
        return exit;
    }
}

internal sealed record TestContext(Application App, string OutDir, BackdropWindow Backdrop, HudWindow[] Huds)
{
    public T Ui<T>(Func<T> f) => App.Dispatcher.Invoke(f);
    public void Ui(Action a) => App.Dispatcher.Invoke(a);
}
