using System.Runtime.ExceptionServices;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;
using Cue.Platform.Windows.Windowing;
using Xunit.Abstractions;

namespace Cue.Platform.Tests.Windowing;

/// <summary>
/// The real window recipe against real screen capture (plan 022): a green backdrop, and over it a Stealth window
/// filled with magenta. Capture must show green with Stealth on and magenta with it off. Shows two small windows for
/// a few seconds; needs an unlocked desktop.
/// </summary>
[Trait("Category", "Device")]
public sealed class StealthWindowTests(ITestOutputHelper output)
{
    private const long WsExTopmost = 0x08;
    private const long WsExToolWindow = 0x80;
    private const long WsExAppWindow = 0x00040000;
    private const long WsExNoActivate = 0x08000000;

    [DllImport("user32.dll")]
    private static extern IntPtr SetThreadDpiAwarenessContext(IntPtr context);

    [Fact]
    public void CaptureCannotSeeAStealthWindow() => OnStaThread(() =>
    {
        SetThreadDpiAwarenessContext(-4); // per monitor v2: window positions and captured pixels both physical
        var work = ScreenPlacement.Target(ScreenPlacement.Monitors()).Work;
        var backdrop = Solid(Color.FromRgb(0, 200, 0), 360, layered: false);
        var hud = Solid(Color.FromRgb(255, 0, 255), 180, layered: true);
        try
        {
            var hwnd = new WindowInteropHelper(hud).EnsureHandle();
            StealthWindow.ApplyToolWindowStyles(hwnd);
            backdrop.Show();
            var behind = new WindowInteropHelper(backdrop).Handle;
            StealthWindow.Move(behind, work.X + 80, work.Y + 80);
            hud.Show();
            StealthWindow.Move(hwnd, work.X + 140, work.Y + 140);
            StealthWindow.BringToTop(hwnd);

            var style = StealthWindow.ExtendedStyle(hwnd);
            Assert.Equal(
                WsExToolWindow | WsExNoActivate | WsExTopmost,
                style & (WsExToolWindow | WsExNoActivate | WsExTopmost | WsExAppWindow));

            var off = StealthWindow.ApplyStealth(hwnd, enabled: false);
            Assert.Equal(DisplayAffinity.None, off.Readback);
            AssertCaptured(hwnd, "Visible");

            var on = StealthWindow.ApplyStealth(hwnd, enabled: true);
            output.WriteLine($"Build {Environment.OSVersion.Version.Build}, readback 0x{on.Readback:X2}, error {on.Win32Error}");
            Assert.Equal(DisplayAffinity.ExcludeFromCapture, on.Readback);
            Assert.Null(on.Warning);
            AssertCaptured(hwnd, "Hidden");

            hud.Hide();
            hud.Show();
            Assert.Equal(DisplayAffinity.ExcludeFromCapture, ReadBack(hwnd));

            // The Ask box flip: the tool window style stays, Stealth stays.
            StealthWindow.SetNoActivate(hwnd, noActivate: false);
            Assert.Equal(DisplayAffinity.ExcludeFromCapture, ReadBack(hwnd));
            Assert.Equal(WsExToolWindow, StealthWindow.ExtendedStyle(hwnd) & (WsExToolWindow | WsExNoActivate | WsExAppWindow));
            StealthWindow.SetNoActivate(hwnd, noActivate: true);
            Assert.Equal(DisplayAffinity.ExcludeFromCapture, ReadBack(hwnd));
            Assert.Equal(WsExNoActivate, StealthWindow.ExtendedStyle(hwnd) & WsExNoActivate);
            StealthWindow.BringToTop(hwnd);
            AssertCaptured(hwnd, "Hidden");

            Assert.Equal(DisplayAffinity.None, StealthWindow.ApplyStealth(hwnd, enabled: false).Readback);
            AssertCaptured(hwnd, "Visible");
        }
        finally
        {
            hud.Close();
            backdrop.Close();
        }
    });

    [DllImport("user32.dll")]
    private static extern bool GetWindowDisplayAffinity(IntPtr window, out uint affinity);

    private static uint ReadBack(IntPtr hwnd)
    {
        Assert.True(GetWindowDisplayAffinity(hwnd, out var mode));
        return mode;
    }

    private void AssertCaptured(IntPtr hwnd, string expected)
    {
        Pump(TimeSpan.FromMilliseconds(600));
        var bounds = StealthWindow.Bounds(hwnd);
        int x = bounds.X + bounds.Width / 2, y = bounds.Y + bounds.Height / 2;
        var gdi = Classify(ScreenCapture.GdiScreen(x - 2, y - 2, 4, 4).Pixel(x, y));
        var primary = ScreenPlacement.Target(ScreenPlacement.Monitors()).Bounds;
        var wgc = Classify(ScreenCapture.WgcMonitor().Pixel(x - primary.X, y - primary.Y));
        output.WriteLine($"Expected {expected}: GDI {gdi}, Windows.Graphics.Capture {wgc}");
        Assert.Equal(expected, gdi);
        Assert.Equal(expected, wgc);
    }

    private static string Classify((byte R, byte G, byte B) p) => p switch
    {
        { R: > 200, G: < 60, B: > 200 } => "Visible",
        { R: < 40, G: > 150, B: < 40 } => "Hidden",
        { R: < 25, G: < 25, B: < 25 } => "Black box",
        _ => $"Other ({p.R},{p.G},{p.B})",
    };

    private static Window Solid(Color color, double size, bool layered)
    {
        var window = new Window
        {
            WindowStyle = WindowStyle.None,
            ResizeMode = ResizeMode.NoResize,
            Topmost = true,
            ShowInTaskbar = false,
            ShowActivated = false,
            AllowsTransparency = layered,
            Width = size,
            Height = size,
        };
        window.Background = layered ? Brushes.Transparent : new SolidColorBrush(color);
        if (layered)
        {
            window.Content = new Border { Background = new SolidColorBrush(color) };
        }
        return window;
    }

    private static void Pump(TimeSpan duration)
    {
        var frame = new DispatcherFrame();
        var timer = new DispatcherTimer { Interval = duration };
        timer.Tick += (_, _) =>
        {
            timer.Stop();
            frame.Continue = false;
        };
        timer.Start();
        Dispatcher.PushFrame(frame);
    }

    private static void OnStaThread(Action test)
    {
        ExceptionDispatchInfo? failure = null;
        var thread = new Thread(() =>
        {
            try
            {
                test();
            }
#pragma warning disable CA1031 // Rethrown on the test thread.
            catch (Exception error)
#pragma warning restore CA1031
            {
                failure = ExceptionDispatchInfo.Capture(error);
            }
            finally
            {
                Dispatcher.CurrentDispatcher.InvokeShutdown();
            }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        Assert.True(thread.Join(TimeSpan.FromSeconds(90)), "The window test hung.");
        failure?.Throw();
    }
}
