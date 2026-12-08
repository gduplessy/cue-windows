// Windows-only (plan 024): the entry point exists so Velopack runs before any WPF code. During install, update and
// uninstall the installer starts this executable with its own arguments, and Run() handles them and exits.

using System.IO;
using System.Security;
using Cue.Platform.Windows.Startup;
using Velopack;
using Velopack.Locators;

namespace Cue.App;

public static class Program
{
    [STAThread]
    public static void Main()
    {
        VelopackApp.Build()
            // Only a package this app has just verified may be applied, never one found on disk at start-up.
            .SetAutoApplyOnStartup(false)
            .OnBeforeUninstallFastCallback(_ => RemoveStartWithWindows())
            .Run();

        using var app = new App();
        app.InitializeComponent();
        app.Run();
    }

    private static void RemoveStartWithWindows()
    {
        try
        {
            if (VelopackLocator.Current.RootAppDir is { Length: > 0 } root)
            {
                new StartupRegistration(Environment.ProcessPath!).RemoveIfUnder(root);
            }
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or SecurityException)
        {
            // Uninstall must carry on; a stale Run value only points at a file that no longer exists.
        }
    }
}
