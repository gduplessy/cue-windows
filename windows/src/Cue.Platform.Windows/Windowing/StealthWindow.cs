// Windows replacement for NSPanel's non-activating style and `sharingType = .none` (macos/Sources/CueApp/HUDPanel.swift,
// plan 022). Recipe and fallback chain from windows/spikes/StealthSpike/FINDINGS.md (plan 003). This is the single
// place that sets window styles and display affinity: every always-on-top surface must go through it.

using System.Runtime.InteropServices;

namespace Cue.Platform.Windows.Windowing;

/// <summary>Display affinity values (winuser.h).</summary>
public static class DisplayAffinity
{
    public const uint None = 0x00;
    public const uint Monitor = 0x01;
    public const uint ExcludeFromCapture = 0x11;
}

/// <summary>
/// Outcome of one Stealth application. <paramref name="Readback"/> (what Windows reports) is the truth;
/// <paramref name="AppliedMode"/> is the last value Cue asked for after the fallbacks.
/// </summary>
public sealed record StealthResult(uint RequestedMode, uint AppliedMode, uint Readback, int Win32Error)
{
    public const string LimitedWarning = "Stealth limited: HUD may appear as a black box in screen shares";
    public const string UnavailableWarning = "Stealth unavailable: HUD is visible in screen shares";

    /// <summary>Nothing requested yet.</summary>
    public static StealthResult Off { get; } = new(DisplayAffinity.None, DisplayAffinity.None, DisplayAffinity.None, 0);

    public bool IsHidden => Readback == DisplayAffinity.ExcludeFromCapture;

    /// <summary>The header warning, or null when Windows reports what was asked for.</summary>
    public string? Warning
    {
        get
        {
            if (RequestedMode == DisplayAffinity.None || Readback == RequestedMode)
            {
                return null;
            }
            return Readback == DisplayAffinity.Monitor ? LimitedWarning : UnavailableWarning;
        }
    }
}

/// <summary>The two affinity calls, so the fallback chain can be tested without a window.</summary>
public interface IDisplayAffinityApi
{
    /// <summary>Returns 0 on success, otherwise the Win32 error.</summary>
    int SetMode(uint mode);

    /// <summary>The mode Windows reports, or null when it cannot be read.</summary>
    uint? ReadMode();
}

public static class StealthWindow
{
    private const int ErrorInvalidParameter = 87;

    /// <summary>
    /// Tool window (out of Alt+Tab), never activated, topmost. Call in <c>SourceInitialized</c>, before the first
    /// paint.
    /// </summary>
    public static void ApplyToolWindowStyles(nint hwnd)
    {
        var style = ExtendedStyle(hwnd);
        style |= NativeMethods.WsExToolWindow | NativeMethods.WsExNoActivate | NativeMethods.WsExTopmost;
        style &= ~NativeMethods.WsExAppWindow;
        SetExtendedStyle(hwnd, style);
    }

    /// <summary>
    /// Clears <c>WS_EX_NOACTIVATE</c> while a text box needs the keyboard, and restores it afterwards. The tool
    /// window style is never touched. Callers re-apply Stealth afterwards and check the result.
    /// </summary>
    public static void SetNoActivate(nint hwnd, bool noActivate)
    {
        var style = ExtendedStyle(hwnd);
        SetExtendedStyle(
            hwnd,
            noActivate ? style | NativeMethods.WsExNoActivate : style & ~NativeMethods.WsExNoActivate);
    }

    public static long ExtendedStyle(nint hwnd) => NativeMethods.GetWindowLongPtr(hwnd, NativeMethods.GwlExStyle);

    public static StealthResult ApplyStealth(nint hwnd, bool enabled) => Apply(new Win32Affinity(hwnd), enabled);

    /// <summary>
    /// Fallback chain: exclude-from-capture; on ERROR_INVALID_PARAMETER (builds before 19041) the black-box
    /// <c>WDA_MONITOR</c>; otherwise none. Never reports Stealth that Windows does not confirm.
    /// </summary>
    public static StealthResult Apply(IDisplayAffinityApi api, bool enabled)
    {
        ArgumentNullException.ThrowIfNull(api);
        var requested = enabled ? DisplayAffinity.ExcludeFromCapture : DisplayAffinity.None;
        var error = api.SetMode(requested);
        var readback = api.ReadMode() ?? DisplayAffinity.None;
        if (!enabled || (error == 0 && readback == requested))
        {
            return new StealthResult(requested, requested, readback, error);
        }

        if (error == ErrorInvalidParameter)
        {
            var monitorError = api.SetMode(DisplayAffinity.Monitor);
            var monitorReadback = api.ReadMode() ?? DisplayAffinity.None;
            if (monitorError == 0 && monitorReadback == DisplayAffinity.Monitor)
            {
                return new StealthResult(requested, DisplayAffinity.Monitor, monitorReadback, error);
            }
        }

        _ = api.SetMode(DisplayAffinity.None);
        return new StealthResult(requested, DisplayAffinity.None, api.ReadMode() ?? DisplayAffinity.None, error);
    }

    public static nint ForegroundWindow() => NativeMethods.GetForegroundWindow();

    public static bool SetForeground(nint hwnd) => hwnd != 0 && NativeMethods.SetForegroundWindow(hwnd);

    /// <summary>Raises the window to the top of the topmost band without activating it.</summary>
    public static void BringToTop(nint hwnd) => NativeMethods.SetWindowPos(
        hwnd,
        NativeMethods.HwndTopmost,
        0,
        0,
        0,
        0,
        NativeMethods.SwpNoMove | NativeMethods.SwpNoSize | NativeMethods.SwpNoActivate);

    /// <summary>Window bounds in physical pixels.</summary>
    public static PixelRect Bounds(nint hwnd) =>
        NativeMethods.GetWindowRect(hwnd, out var r)
            ? new PixelRect(r.Left, r.Top, r.Right - r.Left, r.Bottom - r.Top)
            : default;

    /// <summary>Moves without resizing or activating; physical pixels.</summary>
    public static void Move(nint hwnd, int x, int y) => NativeMethods.SetWindowPos(
        hwnd,
        NativeMethods.HwndTopmost,
        x,
        y,
        0,
        0,
        NativeMethods.SwpNoSize | NativeMethods.SwpNoActivate);

    public static (int X, int Y) CursorPosition() =>
        NativeMethods.GetCursorPos(out var p) ? (p.X, p.Y) : (0, 0);

    private static void SetExtendedStyle(nint hwnd, long style)
    {
        NativeMethods.SetWindowLongPtr(hwnd, NativeMethods.GwlExStyle, (nint)style);

        // SWP_FRAMECHANGED makes the style change take effect.
        NativeMethods.SetWindowPos(
            hwnd,
            NativeMethods.HwndTopmost,
            0,
            0,
            0,
            0,
            NativeMethods.SwpNoMove | NativeMethods.SwpNoSize | NativeMethods.SwpNoActivate
                | NativeMethods.SwpFrameChanged);
    }

    private sealed class Win32Affinity(nint hwnd) : IDisplayAffinityApi
    {
        public int SetMode(uint mode) =>
            NativeMethods.SetWindowDisplayAffinity(hwnd, mode) ? 0 : Marshal.GetLastPInvokeError();

        public uint? ReadMode() => NativeMethods.GetWindowDisplayAffinity(hwnd, out var mode) ? mode : null;
    }
}
