// Ported from macos/Sources/CueApp/HUDPanel.swift @ upstream 3c93cab (initial frame, ensurePanelOnScreen,
// bestTargetScreenFrame). Windows: everything is in physical pixels, scaled per monitor.

namespace Cue.Platform.Windows.Windowing;

public readonly record struct PixelRect(int X, int Y, int Width, int Height)
{
    public int Right => X + Width;

    public int Bottom => Y + Height;
}

/// <summary>One display: its full bounds, its work area (without the taskbar) and its scale (1.0 = 96 DPI).</summary>
public readonly record struct MonitorArea(PixelRect Bounds, PixelRect Work, double Scale, bool IsPrimary);

public static class ScreenPlacement
{
    /// <summary>Margin from the work-area edge, DIPs.</summary>
    private const double EdgeMargin = 18;

    public static unsafe IReadOnlyList<MonitorArea> Monitors()
    {
        var found = new List<nint>();
        var handle = System.Runtime.InteropServices.GCHandle.Alloc(found);
        try
        {
            NativeMethods.EnumDisplayMonitors(0, 0, &Collect, System.Runtime.InteropServices.GCHandle.ToIntPtr(handle));
        }
        finally
        {
            handle.Free();
        }

        var areas = new List<MonitorArea>(found.Count);
        foreach (var monitor in found)
        {
            var info = new NativeMethods.MonitorInfo { Size = sizeof(NativeMethods.MonitorInfo) };
            if (!NativeMethods.GetMonitorInfo(monitor, ref info))
            {
                continue;
            }
            var scale = NativeMethods.GetDpiForMonitor(monitor, NativeMethods.MdtEffectiveDpi, out var dpi, out _) == 0
                ? dpi / 96.0
                : 1.0;
            areas.Add(new MonitorArea(
                ToPixels(info.Monitor),
                ToPixels(info.Work),
                scale,
                (info.Flags & NativeMethods.MonitorInfoPrimary) != 0));
        }
        return areas;
    }

    /// <summary>Identifies a monitor arrangement, so a saved position is only reused on the same one.</summary>
    public static string ConfigurationKey(IReadOnlyList<MonitorArea> monitors)
    {
        ArgumentNullException.ThrowIfNull(monitors);
        return string.Join(
            ';',
            monitors
                .OrderBy(m => m.Bounds.X)
                .ThenBy(m => m.Bounds.Y)
                .Select(m => FormattableString.Invariant(
                    $"{m.Bounds.X},{m.Bounds.Y},{m.Bounds.Width}x{m.Bounds.Height}@{m.Scale:0.##}")));
    }

    /// <summary>The primary monitor, else the first one.</summary>
    public static MonitorArea Target(IReadOnlyList<MonitorArea> monitors)
    {
        ArgumentNullException.ThrowIfNull(monitors);
        if (monitors.Count == 0)
        {
            return new MonitorArea(new PixelRect(0, 0, 1440, 900), new PixelRect(0, 0, 1440, 860), 1.0, true);
        }
        foreach (var monitor in monitors)
        {
            if (monitor.IsPrimary)
            {
                return monitor;
            }
        }
        return monitors[0];
    }

    /// <summary>HUD size in DIPs for a monitor: upstream's 340–400 wide and 420–660 tall.</summary>
    public static (double Width, double Height) HudSize(MonitorArea monitor)
    {
        var width = monitor.Work.Width / monitor.Scale;
        var height = monitor.Work.Height / monitor.Scale;
        return (
            Math.Min(400, Math.Max(340, width - 36)),
            Math.Min(660, Math.Min(Math.Max(420, height - 24), Math.Max(420, height - 60))));
    }

    public static PixelRect TopRight(MonitorArea monitor, double widthDip, double heightDip) =>
        Corner(monitor, widthDip, heightDip, bottom: false);

    /// <summary>Next to the notification area; <paramref name="offsetDip"/> stacks a second banner above.</summary>
    public static PixelRect BottomRight(MonitorArea monitor, double widthDip, double heightDip, double offsetDip = 0)
    {
        var rect = Corner(monitor, widthDip, heightDip, bottom: true);
        return rect with { Y = rect.Y - (int)Math.Round(offsetDip * monitor.Scale) };
    }

    /// <summary>
    /// Keeps a window reachable after a display change: unchanged while at least 80×60 DIPs of it are inside some
    /// work area, otherwise moved to the top right of the target monitor.
    /// </summary>
    public static PixelRect EnsureOnScreen(PixelRect window, IReadOnlyList<MonitorArea> monitors)
    {
        ArgumentNullException.ThrowIfNull(monitors);
        foreach (var monitor in monitors)
        {
            var width = Math.Min(window.Right, monitor.Work.Right) - Math.Max(window.X, monitor.Work.X);
            var height = Math.Min(window.Bottom, monitor.Work.Bottom) - Math.Max(window.Y, monitor.Work.Y);
            if (width >= 80 * monitor.Scale && height >= 60 * monitor.Scale)
            {
                return window;
            }
        }
        var target = Target(monitors);
        var (hudWidth, hudHeight) = HudSize(target);
        return TopRight(target, hudWidth, hudHeight);
    }

    private static PixelRect Corner(MonitorArea monitor, double widthDip, double heightDip, bool bottom)
    {
        var scale = monitor.Scale;
        var width = (int)Math.Round(widthDip * scale);
        var height = (int)Math.Round(heightDip * scale);
        var margin = (int)Math.Round(EdgeMargin * scale);
        var minimum = (int)Math.Round(12 * scale);
        var work = monitor.Work;
        var x = Math.Max(work.X + minimum, work.Right - width - margin);
        var y = bottom
            ? Math.Max(work.Y + minimum, work.Bottom - height - margin)
            : Math.Max(work.Y + minimum, Math.Min(work.Y + margin, work.Bottom - height - minimum));
        return new PixelRect(x, y, width, height);
    }

    private static PixelRect ToPixels(NativeMethods.Rect r) => new(r.Left, r.Top, r.Right - r.Left, r.Bottom - r.Top);

    [System.Runtime.InteropServices.UnmanagedCallersOnly(CallConvs = [typeof(System.Runtime.CompilerServices.CallConvStdcall)])]
    private static unsafe int Collect(nint monitor, nint hdc, NativeMethods.Rect* rect, nint data)
    {
        try
        {
            if (System.Runtime.InteropServices.GCHandle.FromIntPtr(data).Target is not List<nint> list)
            {
                return 0;
            }

            list.Add(monitor);
            return 1;
        }
#pragma warning disable CA1031 // Managed exceptions must never cross an [UnmanagedCallersOnly] boundary (CLR FailFast).
        catch
#pragma warning restore CA1031
        {
            return 0;
        }
    }
}
