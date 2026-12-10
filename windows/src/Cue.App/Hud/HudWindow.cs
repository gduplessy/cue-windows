// Ported from macos/Sources/CueApp/HUDPanel.swift @ upstream 3c93cab. Windows: a non-activating panel is a tool window with
// WS_EX_NOACTIVATE, cleared only while the Ask box has the keyboard; moved by dragging the header; not resizable.

using System.ComponentModel;
using System.Windows;
using System.Windows.Input;
using Cue.Platform.Windows.Windowing;

namespace Cue.App.Hud;

internal sealed class HudWindow : StealthHostWindow
{
    private readonly HudView _view;
    private readonly HudPlacementStore? _placement;
    private (int X, int Y)? _dragStart;
    private PixelRect _dragOrigin;
    private nint _previousForeground;
    private bool _typing;

    public HudWindow(HudView view, StealthContext stealth, HudPlacementStore? placement = null)
        : base(stealth, StealthStatus.HudSurface, "Cue HUD")
    {
        _view = view;
        _placement = placement;
        var (width, height) = ScreenPlacement.HudSize(ScreenPlacement.Target(ScreenPlacement.Monitors()));
        Width = width;
        Height = height;
        Content = view;

        view.Header.MouseLeftButtonDown += OnDragStart;
        view.Header.MouseMove += OnDrag;
        view.Header.MouseLeftButtonUp += (_, _) => view.Header.ReleaseMouseCapture();
        view.Header.LostMouseCapture += (_, _) => EndDrag();

        view.AskBox.PreviewMouseDown += (_, _) => BeginTyping();
        view.AskBox.LostKeyboardFocus += (_, _) => EndTyping(restoreForeground: false);
        view.AskFinished += () => EndTyping(restoreForeground: true);
        Deactivated += (_, _) => EndTyping(restoreForeground: false);
    }

    /// <summary>Set before the application exits; otherwise closing only hides the HUD.</summary>
    public bool AllowClose { get; set; }

    internal bool IsTyping => _typing;

    /// <summary>Lets the Ask box take the keyboard. Only ever called from the user's click in it.</summary>
    internal void BeginTyping()
    {
        if (_typing || Handle == 0)
        {
            return;
        }
        var foreground = StealthWindow.ForegroundWindow();
        _previousForeground = foreground == Handle ? 0 : foreground;
        _typing = true;
        RefusesActivation = false;
        StealthWindow.SetNoActivate(Handle, noActivate: false);
        Activate();
        _view.AskBox.Focus();
        Keyboard.Focus(_view.AskBox);
        ApplyStealth();
    }

    internal void EndTyping(bool restoreForeground)
    {
        if (!_typing)
        {
            return;
        }
        _typing = false;
        RefusesActivation = true;
        StealthWindow.SetNoActivate(Handle, noActivate: true);
        // While Cue is still the foreground process, which Windows requires for handing it back.
        if (restoreForeground)
        {
            StealthWindow.SetForeground(_previousForeground);
        }
        _previousForeground = 0;
        Keyboard.ClearFocus();
        ApplyStealth();
    }

    protected override void OnClosing(CancelEventArgs e)
    {
        base.OnClosing(e);
        if (!AllowClose)
        {
            e.Cancel = true;
            EndTyping(restoreForeground: true);
            Hide();
        }
    }

    protected override void Place()
    {
        var monitors = ScreenPlacement.Monitors();
        if (monitors.Count == 0)
        {
            return;
        }
        var target = ScreenPlacement.Target(monitors);
        var initial = ScreenPlacement.TopRight(target, Width, Height);
        if (_placement?.Load(ScreenPlacement.ConfigurationKey(monitors)) is { } saved)
        {
            initial = ScreenPlacement.EnsureOnScreen(initial with { X = saved.X, Y = saved.Y }, monitors);
        }
        StealthWindow.Move(Handle, initial.X, initial.Y);
    }

    private void OnDragStart(object sender, MouseButtonEventArgs e)
    {
        if (Handle == 0)
        {
            return;
        }
        // Not DragMove: it activates the window.
        _dragStart = StealthWindow.CursorPosition();
        _dragOrigin = StealthWindow.Bounds(Handle);
        _view.Header.CaptureMouse();
        e.Handled = true;
    }

    private void OnDrag(object sender, MouseEventArgs e)
    {
        if (_dragStart is not { } start)
        {
            return;
        }
        var (x, y) = StealthWindow.CursorPosition();
        StealthWindow.Move(Handle, _dragOrigin.X + x - start.X, _dragOrigin.Y + y - start.Y);
    }

    private void EndDrag()
    {
        if (_dragStart is null)
        {
            return;
        }
        _dragStart = null;
        KeepOnScreen();
        var bounds = StealthWindow.Bounds(Handle);
        if (bounds != _dragOrigin)
        {
            _placement?.Save(
                ScreenPlacement.ConfigurationKey(ScreenPlacement.Monitors()), new HudPosition(bounds.X, bounds.Y));
        }
    }
}
