// Windows replacement for the NSPanel configuration in macos/Sources/CueApp/HUDPanel.swift @ upstream 3c93cab: the base of
// every always-on-top surface (HUD and banners). Styles and display affinity go through StealthWindow only.

using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;
using Cue.Core.Logging;
using Cue.Platform.Windows.Windowing;

namespace Cue.App.Hud;

/// <summary>The latest Stealth result of each surface, so one header can report a failure of any of them.</summary>
internal sealed class StealthStatus
{
    internal const string HudSurface = "hud";

    private readonly Dictionary<string, StealthResult> _results = [];

    public event Action? Changed;

    /// <summary>The HUD's result, unless another surface failed: then that failure.</summary>
    public StealthResult Current
    {
        get
        {
            var hud = _results.GetValueOrDefault(HudSurface) ?? StealthResult.Off;
            return hud.Warning is not null
                ? hud
                : _results.Values.FirstOrDefault(r => r.Warning is not null) ?? hud;
        }
    }

    public void Report(string surface, StealthResult result)
    {
        if (_results.TryGetValue(surface, out var previous) && previous == result)
        {
            return;
        }
        _results[surface] = result;
        Changed?.Invoke();
    }

    public void Clear(string surface)
    {
        if (_results.Remove(surface))
        {
            Changed?.Invoke();
        }
    }
}

/// <summary>What every surface needs to apply Stealth and report the outcome.</summary>
internal sealed record StealthContext(Func<bool> Enabled, StealthStatus Status, CueLogger? Log = null);

/// <summary>A translucent, topmost tool window that never takes focus and follows the Stealth setting.</summary>
internal class StealthHostWindow : Window
{
    private const int WmMouseActivate = 0x0021;
    private const int WmDisplayChange = 0x007E;
    private const int WmDpiChanged = 0x02E0;
    private const int MaNoActivate = 3;

    private readonly StealthContext _stealth;
    private readonly string _surface;

    public StealthHostWindow(StealthContext stealth, string surface, string title)
    {
        _stealth = stealth;
        _surface = surface;
        Title = title;
        WindowStyle = WindowStyle.None;
        AllowsTransparency = true;
        Background = Brushes.Transparent;
        ResizeMode = ResizeMode.NoResize;
        Topmost = true;
        ShowInTaskbar = false;
        ShowActivated = false;
        WindowStartupLocation = WindowStartupLocation.Manual;

        // Popups are separate windows that display affinity does not cover.
        AddHandler(ContextMenuOpeningEvent, new ContextMenuEventHandler((_, e) => e.Handled = true), true);
        AddHandler(ToolTipOpeningEvent, new ToolTipEventHandler((_, e) => e.Handled = true), true);
    }

    public nint Handle { get; private set; }

    public StealthResult Stealth { get; private set; } = StealthResult.Off;

    /// <summary>False while a text box has been given the keyboard.</summary>
    protected bool RefusesActivation { get; set; } = true;

    /// <summary>Re-applies the current setting and reads back what Windows reports.</summary>
    public void ApplyStealth()
    {
        if (Handle == 0)
        {
            return;
        }
        var result = StealthWindow.ApplyStealth(Handle, _stealth.Enabled());
        if (result.Warning is not null && result != Stealth)
        {
            _stealth.Log?.Warn(
                "stealth",
                $"{_surface}: requested 0x{result.RequestedMode:X2}, readback 0x{result.Readback:X2}, error {result.Win32Error}");
        }
        Stealth = result;
        _stealth.Status.Report(_surface, result);
    }

    /// <summary>Shows above other windows without taking focus from the call.</summary>
    public void ShowWithoutActivating()
    {
        Show();
        ApplyStealth();
        KeepOnScreen();
        StealthWindow.BringToTop(Handle);
    }

    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);
        Handle = new WindowInteropHelper(this).Handle;
        // Before the first paint: no frame of this window is ever capturable.
        StealthWindow.ApplyToolWindowStyles(Handle);
        ApplyStealth();
        Place();
        HwndSource.FromHwnd(Handle)?.AddHook(WndProc);
    }

    protected override void OnClosed(EventArgs e)
    {
        base.OnClosed(e);
        Handle = 0;
        _stealth.Status.Clear(_surface);
    }

    /// <summary>First placement, in physical pixels.</summary>
    protected virtual void Place()
    {
    }

    /// <summary>Moves the window back when the monitor it was on is gone.</summary>
    protected virtual void KeepOnScreen()
    {
        if (Handle == 0)
        {
            return;
        }
        var bounds = StealthWindow.Bounds(Handle);
        var visible = ScreenPlacement.EnsureOnScreen(bounds, ScreenPlacement.Monitors());
        if (visible != bounds)
        {
            StealthWindow.Move(Handle, visible.X, visible.Y);
        }
    }

    private nint WndProc(nint hwnd, int message, nint wParam, nint lParam, ref bool handled)
    {
        if (message == WmMouseActivate && RefusesActivation)
        {
            handled = true;
            return MaNoActivate;
        }
        if (message is WmDisplayChange or WmDpiChanged)
        {
            // After WPF has resized for the new DPI.
            Dispatcher.BeginInvoke(KeepOnScreen);
        }
        return 0;
    }
}
