// Ported from Sources/CueApp/CueApp.swift @ upstream 3c93cab (menu bar item). Windows: a notification-area icon;
// its notifications stand in for the banners until plan 022.

using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using Cue.App.Services;
using Cue.App.Settings;
using H.NotifyIcon;
using H.NotifyIcon.Core;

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
    Action Quit);

public sealed class TrayIcon : INotifier, IDisposable
{
    private readonly TaskbarIcon _icon;
    private readonly ContextMenu _menu = new();
    private CallController? _controller;
    private WindowsSettingsStore? _windows;
    private TrayCommands? _commands;
    private Action? _notificationClick;
    private bool _disposed;

    public TrayIcon()
    {
        _icon = new TaskbarIcon
        {
            ToolTipText = "Cue",
            ContextMenu = _menu,
            IconSource = new GeneratedIconSource
            {
                Text = "C",
                Foreground = Brushes.White,
                Background = new SolidColorBrush(Color.FromRgb(0x25, 0x63, 0xEB)),
                FontSize = 80,
            },
        };
        _icon.TrayBalloonTipClicked += (_, _) =>
        {
            var action = _notificationClick;
            _notificationClick = null;
            action?.Invoke();
        };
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

    public void Show(string title, string message, Action? onClick = null)
    {
        if (!_icon.IsCreated)
        {
            return;
        }
        _notificationClick = onClick;
        _icon.ShowNotification(title, message, NotificationIcon.Info);
    }

    public void SetStatus(string status) => _icon.ToolTipText = status;

    /// <summary>UI thread only. A repeated call (the service provider's) does nothing.</summary>
    public void Dispose()
    {
        if (!_disposed)
        {
            _disposed = true;
            _icon.Dispose();
        }
    }

    private void Rebuild()
    {
        if (_controller is not { } controller || _windows is not { } windows || _commands is not { } commands)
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
        Add("Open Saved Call Notes Folder", commands.OpenExports);
        Add("Open Memory Folder", commands.OpenMemory);
        Add("Open Diagnostic Log (cue.log)", commands.OpenLog);
        Add("Open Logs & Traces Folder", commands.OpenLogsFolder);
        Add("Settings…", commands.OpenSettings);
        Add(commands.AvailableUpdate() ?? "Check for Updates…", commands.CheckForUpdates);
        Add("About Cue", commands.About);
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
