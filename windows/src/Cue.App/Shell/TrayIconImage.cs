// Windows: the notification-area images from windows/brand/tray, one per state and taskbar theme.

using System.Drawing;
using System.Runtime.InteropServices;
using Cue.Core.Agents.Orchestrator;
using Microsoft.Win32;

namespace Cue.App.Shell;

public enum TrayState
{
    Idle,
    Listening,
    Ending,
    Attention,
}

internal static class TrayIconImage
{
    private const int SmallIconWidthMetric = 49; // SM_CXSMICON
    private const int SmallIconHeightMetric = 50; // SM_CYSMICON

    /// <summary>A pending or running end wins over a problem, and a problem over listening.</summary>
    public static TrayState StateFor(CallSessionState session, bool autoEndPending, bool needsAttention)
    {
        if (session == CallSessionState.Finishing || (session != CallSessionState.Idle && autoEndPending))
        {
            return TrayState.Ending;
        }
        if (needsAttention)
        {
            return TrayState.Attention;
        }
        return session == CallSessionState.Idle ? TrayState.Idle : TrayState.Listening;
    }

    public static string ResourceName(TrayState state, bool lightTaskbar)
    {
        var name = state switch
        {
            TrayState.Listening => "listening",
            TrayState.Ending => "ending",
            TrayState.Attention => "attention",
            _ => "idle",
        };
        return $"Cue.App.Tray.tray-{name}-{(lightTaskbar ? "light" : "dark")}-taskbar.ico";
    }

    /// <summary>The frame closest to the notification area's size at the system DPI.</summary>
    public static Icon Load(TrayState state, bool lightTaskbar)
    {
        var resource = ResourceName(state, lightTaskbar);
        using var stream = typeof(TrayIconImage).Assembly.GetManifestResourceStream(resource)
            ?? throw new InvalidOperationException($"Missing tray icon resource {resource}");
        return new Icon(stream, GetSystemMetrics(SmallIconWidthMetric), GetSystemMetrics(SmallIconHeightMetric));
    }

    /// <summary>The taskbar follows the "Windows mode" theme, which is separate from the app theme.</summary>
    public static bool IsTaskbarLight() =>
        Registry.GetValue(
            @"HKEY_CURRENT_USER\Software\Microsoft\Windows\CurrentVersion\Themes\Personalize",
            "SystemUsesLightTheme",
            0) is int value && value != 0;

    [DllImport("user32.dll")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern int GetSystemMetrics(int index);
}
