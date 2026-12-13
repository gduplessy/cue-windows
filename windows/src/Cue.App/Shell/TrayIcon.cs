// Ported from macos/Sources/CueApp/CueApp.swift @ upstream 3c93cab (menu bar item). Windows: a notification-area icon. It raises no
// Windows notifications: those show in screen shares (see Banners).

using System.Windows;
using System.Windows.Controls;
using Cue.App.Settings;
using H.NotifyIcon;
using Microsoft.Win32;

namespace Cue.App.Shell;

/// <summary>What the menu items do; the shell supplies them.</summary>
public sealed record TrayCommands(
    Action ShowHud,
    Action OpenExports,
    Action OpenMemory,
    Action OpenLog,
    Action OpenLogsFolder,
    Action OpenSettings,
    Action CheckForUpdates,
    Func<string?> AvailableUpdate,
    Action About,
    Action Quit)
{
    public Action? OpenVision { get; init; }

    /// <summary>Debug builds only: fills the HUD with sample cards.</summary>
    public Action? InjectDemoCards { get; init; }
}

public sealed class TrayIcon : IDisposable
{
    private readonly TaskbarIcon _icon;
    private readonly ContextMenu _menu = new();
    private CallController? _controller;
    private WindowsSettingsStore? _windows;
    private TrayCommands? _commands;
    private bool _disposed;
    private TrayState _state = TrayState.Idle;
    private System.Drawing.Icon? _image;

    public TrayIcon()
    {
        _icon = new TaskbarIcon
        {
            ToolTipText = "Cue",
            ContextMenu = _menu,
        };
        ApplyImage();
        SystemEvents.UserPreferenceChanged += OnUserPreferenceChanged;
    }

    public void Attach(CallController controller, WindowsSettingsStore windows, TrayCommands commands)
    {
        _controller = controller;
        _windows = windows;
        _commands = commands;
        _menu.Opened += (_, _) => Rebuild();
        _icon.TrayMouseDoubleClick += (_, _) => commands.ShowHud();
        Rebuild();
        // Efficiency mode would throttle the whole process, including audio capture.
        _icon.ForceCreate(enablesEfficiencyMode: false);
    }

    /// <summary>UI thread only.</summary>
    public void SetStatus(string status, TrayState state)
    {
        if (_disposed)
        {
            return;
        }
        _icon.ToolTipText = status;
        if (_state != state)
        {
            _state = state;
            ApplyImage();
        }
    }

    /// <summary>UI thread only. A repeated call (the service provider's) does nothing.</summary>
    public void Dispose()
    {
        if (!_disposed)
        {
            _disposed = true;
            // A static event: it would otherwise keep this object alive.
            SystemEvents.UserPreferenceChanged -= OnUserPreferenceChanged;
            _icon.Dispose();
            _image?.Dispose();
        }
    }

    private void OnUserPreferenceChanged(object sender, UserPreferenceChangedEventArgs e)
    {
        if (!_disposed && e.Category == UserPreferenceCategory.General)
        {
            // Raised on a system thread; the taskbar theme may have flipped.
            _icon.Dispatcher.BeginInvoke(ApplyImage);
        }
    }

    private void ApplyImage()
    {
        if (_disposed)
        {
            return;
        }
        var previous = _image;
        _image = TrayIconImage.Load(_state, TrayIconImage.IsTaskbarLight());
        _icon.Icon = _image;
        previous?.Dispose();
    }

    private void Rebuild()
    {
        if (_disposed || _controller is not { } controller || _windows is not { } windows || _commands is not { } commands)
        {
            return;
        }
        var keys = windows.Current;
        _menu.Items.Clear();
        Add("Show / Focus Cue HUD", commands.ShowHud, gesture: keys.ShowHudHotkey);
        Add("Start Live Call Assist", controller.StartLive, controller.CanStart, keys.StartSessionHotkey);
        Add("End Call & Export Markdown", controller.EndCall, controller.CanEndCall, keys.EndAndExportHotkey);
        Add("Clear HUD", controller.ClearHud, gesture: keys.ClearHudHotkey);
        if (controller.DetectedCall is { } detected)
        {
            Add($"Dismiss Detected {detected.AppName} Call", controller.DismissDetectedCall);
        }
        if (controller.IsAutoEndPending)
        {
            Add("Keep Listening", controller.KeepListening);
            Add("End Now", controller.EndCall);
        }
        _menu.Items.Add(new Separator());
        if (commands.OpenVision is { } vision)
        {
            Add("Visual Intelligence…", vision);
        }
        Add("Open Saved Call Notes Folder", commands.OpenExports);
        Add("Open Memory Folder", commands.OpenMemory);
        Add("Open Diagnostic Log (cue.log)", commands.OpenLog);
        Add("Open Logs & Traces Folder", commands.OpenLogsFolder);
        Add("Settings…", commands.OpenSettings);
        Add(commands.AvailableUpdate() ?? "Check for Updates…", commands.CheckForUpdates);
        Add("About Cue", commands.About);
        if (commands.InjectDemoCards is { } inject)
        {
            Add("Debug: Inject Demo Cards", inject);
        }
        _menu.Items.Add(new Separator());
        Add("Quit Cue", commands.Quit);
    }

    private void Add(string header, Action action, bool enabled = true, string gesture = "")
    {
        // A TextBlock header keeps "_" in app names from becoming an access key.
        var item = new MenuItem { Header = new TextBlock { Text = header }, IsEnabled = enabled, InputGestureText = gesture };
        System.Windows.Automation.AutomationProperties.SetName(item, header);
        item.Click += (_, _) => Application.Current.Dispatcher.BeginInvoke(action);
        _menu.Items.Add(item);
    }
}
