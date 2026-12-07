using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Shapes;

namespace StealthSpike;

/// <summary>
/// A HUD-like test window. OPAQUE = WindowStyle=None, solid background.
/// TRANSPARENT = AllowsTransparency=True (WS_EX_LAYERED), rounded translucent background.
/// Both get WS_EX_TOOLWINDOW | WS_EX_NOACTIVATE | WS_EX_TOPMOST in SourceInitialized.
/// A 40x40 opaque magenta marker is the pixel the capture classifier samples.
/// </summary>
internal sealed class HudWindow : Window
{
    public static readonly Color MarkerColor = Color.FromRgb(255, 0, 255);

    public string Kind { get; }
    public IntPtr Hwnd { get; private set; }
    public uint CurrentMode { get; private set; } = Native.WDA_NONE;

    private readonly Rectangle _marker;
    private readonly Button _toggle;
    private readonly TextBlock _readback;
    private readonly TextBlock _styles;

    public HudWindow(string kind, bool transparent, double left, double top)
    {
        Kind = kind;
        Title = $"StealthSpike {kind}";
        WindowStyle = WindowStyle.None;
        ResizeMode = ResizeMode.NoResize;
        Topmost = true;
        ShowInTaskbar = false;
        ShowActivated = false;
        WindowStartupLocation = WindowStartupLocation.Manual;
        Left = left; Top = top; Width = 420; Height = 260;

        _marker = new Rectangle { Width = 40, Height = 40, Fill = new SolidColorBrush(MarkerColor), HorizontalAlignment = HorizontalAlignment.Left };
        _toggle = new Button { Content = "Stealth: OFF", Margin = new Thickness(0, 10, 0, 0), Padding = new Thickness(8, 4, 8, 4), HorizontalAlignment = HorizontalAlignment.Left };
        _toggle.Click += (_, _) => SetAffinity(CurrentMode == Native.WDA_NONE ? Native.WDA_EXCLUDEFROMCAPTURE : Native.WDA_NONE);
        _readback = new TextBlock { Foreground = Brushes.White, Margin = new Thickness(0, 8, 0, 0), FontFamily = new FontFamily("Consolas"), Text = "readback: -" };
        _styles = new TextBlock { Foreground = Brushes.LightGray, Margin = new Thickness(0, 4, 0, 0), FontFamily = new FontFamily("Consolas"), FontSize = 11 };

        var stack = new StackPanel { Margin = new Thickness(20) };
        stack.Children.Add(_marker);
        stack.Children.Add(new TextBlock { Text = kind, Foreground = Brushes.White, FontSize = 22, FontWeight = FontWeights.Bold, Margin = new Thickness(0, 8, 0, 0) });
        stack.Children.Add(_toggle);
        stack.Children.Add(_readback);
        stack.Children.Add(_styles);

        var hudBrush = new SolidColorBrush(Color.FromArgb(transparent ? (byte)0xCC : (byte)0xFF, 0x1E, 0x1E, 0x1E));
        if (transparent)
        {
            AllowsTransparency = true;
            Background = Brushes.Transparent;
            Content = new Border { CornerRadius = new CornerRadius(14), Background = hudBrush, Child = stack };
        }
        else
        {
            Background = hudBrush;
            Content = stack;
        }

        SourceInitialized += OnSourceInitialized;
    }

    private void OnSourceInitialized(object? sender, EventArgs e)
    {
        Hwnd = new WindowInteropHelper(this).Handle;
        long ex = Native.GetWindowLongPtr(Hwnd, Native.GWL_EXSTYLE).ToInt64();
        ex |= Native.WS_EX_TOOLWINDOW | Native.WS_EX_NOACTIVATE | Native.WS_EX_TOPMOST;
        ex &= ~Native.WS_EX_APPWINDOW;
        Native.SetWindowLongPtr(Hwnd, Native.GWL_EXSTYLE, new IntPtr(ex));
        Native.SetWindowPos(Hwnd, Native.HWND_TOPMOST, 0, 0, 0, 0,
            Native.SWP_NOMOVE | Native.SWP_NOSIZE | Native.SWP_NOACTIVATE | Native.SWP_FRAMECHANGED);
        UpdateStyleLabel();
    }

    public string ExStyleSummary()
    {
        long ex = Native.GetWindowLongPtr(Hwnd, Native.GWL_EXSTYLE).ToInt64();
        var flags = new List<string>();
        if ((ex & Native.WS_EX_TOOLWINDOW) != 0) flags.Add("TOOLWINDOW");
        if ((ex & Native.WS_EX_NOACTIVATE) != 0) flags.Add("NOACTIVATE");
        if ((ex & Native.WS_EX_TOPMOST) != 0) flags.Add("TOPMOST");
        if ((ex & Native.WS_EX_LAYERED) != 0) flags.Add("LAYERED");
        if ((ex & Native.WS_EX_APPWINDOW) != 0) flags.Add("APPWINDOW");
        return $"0x{ex:X8} [{string.Join('|', flags)}]";
    }

    private void UpdateStyleLabel() => _styles.Text = "exstyle " + ExStyleSummary();

    public record AffinityResult(uint Requested, bool Ok, int Win32Error, uint Readback);

    public AffinityResult SetAffinity(uint mode)
    {
        bool ok = Native.SetWindowDisplayAffinity(Hwnd, mode);
        int err = ok ? 0 : Marshal.GetLastPInvokeError();
        Native.GetWindowDisplayAffinity(Hwnd, out uint rb);
        if (ok) CurrentMode = mode;
        _toggle.Content = CurrentMode == Native.WDA_NONE ? "Stealth: OFF" : "Stealth: ON";
        _readback.Text = $"readback: 0x{rb:X2}" + (ok ? "" : $"  SetWindowDisplayAffinity FAILED err={err}");
        return new AffinityResult(mode, ok, err, rb);
    }

    /// <summary>Screen-pixel center of the magenta marker (physical px; process is PerMonitorV2).</summary>
    public Native.POINT MarkerCenter()
    {
        var p = _marker.PointToScreen(new Point(20, 20));
        return new Native.POINT((int)Math.Round(p.X), (int)Math.Round(p.Y));
    }

    /// <summary>Screen-pixel center of the toggle button (for the focus test click).</summary>
    public Native.POINT ToggleCenter()
    {
        var p = _toggle.PointToScreen(new Point(_toggle.ActualWidth / 2, _toggle.ActualHeight / 2));
        return new Native.POINT((int)Math.Round(p.X), (int)Math.Round(p.Y));
    }

    /// <summary>A point inside the HUD body background, away from text.</summary>
    public Native.POINT BodyPoint()
    {
        var p = PointToScreen(new Point(ActualWidth - 30, ActualHeight - 30));
        return new Native.POINT((int)Math.Round(p.X), (int)Math.Round(p.Y));
    }

    public Native.RECT ScreenRect() { Native.GetWindowRect(Hwnd, out var r); return r; }
}

/// <summary>Plain, non-stealth, solid-green window placed behind both HUDs so "Hidden" is unambiguous.</summary>
internal sealed class BackdropWindow : Window
{
    public static readonly Color Green = Color.FromRgb(0, 200, 0);

    public BackdropWindow(double left, double top, double width, double height)
    {
        Title = "StealthSpike BACKDROP";
        WindowStyle = WindowStyle.None;
        ResizeMode = ResizeMode.NoResize;
        Topmost = true;
        ShowInTaskbar = false;
        ShowActivated = false;
        WindowStartupLocation = WindowStartupLocation.Manual;
        Left = left; Top = top; Width = width; Height = height;
        Background = new SolidColorBrush(Green);
    }
}
