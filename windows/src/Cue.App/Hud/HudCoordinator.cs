// Ported from macos/Sources/CueApp/{CueApp.swift (showHUD), HUD/HUDView.swift (environment)} @ upstream 3c93cab. Owns the
// HUD window and feeds the view what does not come from the orchestrator: detection, readiness, audio route, the
// meeting's window title, Stealth results and link actions.

using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Threading;
using Cue.App.Readiness;
using Cue.App.Services;
using Cue.App.Settings;
using Cue.Core.Agents.Orchestrator;
using Cue.Core.Audio;
using Cue.Core.Logging;
using Cue.Core.Models;
using Cue.Platform.Windows.Detection;
using Cue.Platform.Windows.Shell;

namespace Cue.App.Hud;

internal sealed class HudCoordinator : IDisposable
{
    private readonly CallOrchestrator _orchestrator;
    private readonly SettingsStore _settings;
    private readonly WindowsSettingsStore _windows;
    private readonly CallController _controller;
    private readonly ReadinessService _readiness;
    private readonly IAudioOutputRouteMonitor _route;
    private readonly StealthContext _stealth;
    private readonly CueLogger _log;
    private readonly LinkLauncher _links = new();
    private readonly Dispatcher _dispatcher = Dispatcher.CurrentDispatcher;

    private HudView? _view;
    private HudWindow? _window;
    private AppSettings _lastSettings;
    private CancellationTokenSource? _readinessCts;
    private int _readinessVersion;
    private int _meetingTitleVersion;
    private bool _disposed;

    public HudCoordinator(
        CallOrchestrator orchestrator,
        SettingsStore settings,
        WindowsSettingsStore windows,
        CallController controller,
        ReadinessService readiness,
        IAudioOutputRouteMonitor route,
        StealthContext stealth,
        CueLogger log)
    {
        _orchestrator = orchestrator;
        _settings = settings;
        _windows = windows;
        _controller = controller;
        _readiness = readiness;
        _route = route;
        _stealth = stealth;
        _log = log;
        _lastSettings = settings.Settings;
    }

    public Action OpenSettings { get; set; } = static () => { };

    public Action OpenMemoryFolder { get; set; } = static () => { };

    /// <summary>Raised when the user shows or hides the HUD.</summary>
    public event Action? VisibilityChanged;

    internal void SetVision(string? text, Action stop) => _view?.SetVision(text, stop);

    public bool IsVisible => _window?.IsVisible == true;

    internal Func<int, Task<IReadOnlyList<string>>> ReadWindowTitlesAsync { get; set; } =
        static pid => Task.Run(() => WindowTitleReader.ReadTitles(pid));

    internal string? MeetingTitle { get; private set; }

    public void Start()
    {
        _settings.PropertyChanged += OnSettingsChanged;
        _orchestrator.PropertyChanged += OnOrchestratorChanged;
        _controller.DetectedCallChanged += OnDetectedCallChanged;
        _controller.HudCleared += OnHudCleared;
        _stealth.Status.Changed += OnStealthChanged;
        try
        {
            _route.Start(route => _dispatcher.BeginInvoke(() =>
            {
                if (!_disposed)
                {
                    _view?.SetBluetoothHandsFree(route.IsBluetoothHandsFree);
                }
            }));
        }
#pragma warning disable CA1031 // Only the headset hint depends on this; the HUD must still come up.
        catch (Exception error)
#pragma warning restore CA1031
        {
            _log.Warn("hud", $"Output route monitor unavailable: {error.Message}");
        }
    }

    /// <summary>Shows or raises the HUD without taking focus.</summary>
    public void Show()
    {
        if (_disposed)
        {
            return;
        }
        var window = _window ?? Create();
        window.ShowWithoutActivating();
    }

    /// <summary>Re-runs System Readiness for the setup card.</summary>
    public void RefreshSetup() => _ = RefreshReadinessAsync();

    public void Hide()
    {
        if (_window is not { IsVisible: true } window)
        {
            return;
        }
        window.Close();
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }
        _disposed = true;
        _settings.PropertyChanged -= OnSettingsChanged;
        _orchestrator.PropertyChanged -= OnOrchestratorChanged;
        _controller.DetectedCallChanged -= OnDetectedCallChanged;
        _controller.HudCleared -= OnHudCleared;
        _stealth.Status.Changed -= OnStealthChanged;
        if (_readinessCts is { } readinessCts)
        {
            _readinessCts = null;
            readinessCts.Cancel();
            readinessCts.Dispose();
        }
        _route.Stop();
        _view?.Detach();
        if (_window is { } window)
        {
            window.IsVisibleChanged -= OnWindowVisibilityChanged;
            window.AllowClose = true;
            window.Close();
        }
    }

    private HudWindow Create()
    {
        var view = new HudView(_orchestrator, _settings, Actions(), _log);
        _view = view;
        view.SetStealth(_stealth.Status.Current);
        view.SetDetectedCall(_controller.DetectedCall);
        view.SetBluetoothHandsFree(_route.Current.IsBluetoothHandsFree);
        view.SetVisible(false);
        _window = new HudWindow(view, _stealth, HudPlacementStore.CreateDefault(_log));
        _window.IsVisibleChanged += OnWindowVisibilityChanged;
        _ = RefreshMeetingTitleAsync();
        return _window;
    }

    private void OnWindowVisibilityChanged(object sender, DependencyPropertyChangedEventArgs e)
    {
        if (_disposed)
        {
            return;
        }
        var visible = _window?.IsVisible == true;
        _view?.SetVisible(visible);
        if (visible)
        {
            RefreshSetup();
        }
        VisibilityChanged?.Invoke();
    }

    private HudActions Actions() => new()
    {
        StartListening = _controller.StartLive,
        StopListening = _controller.EndCall,
        // StartLive picks up the detected call.
        StartDetected = _ => _controller.StartLive(),
        DismissDetected = _controller.DismissDetectedCall,
        OpenSettings = () => OpenSettings(),
        OpenMicrophonePrivacy = () => ShellOpener.OpenAddress("ms-settings:privacy-microphone"),
        Close = Hide,
        OpenLink = OpenLink,
        CopyLink = link => Copy(link, "Link copied"),
        OpenDocument = ShellOpener.OpenDocument,
        OpenMemoryFolder = () => OpenMemoryFolder(),
    };

    private void OpenLink(CardLink link)
    {
        // The launcher decides: web and mail open, local files are revealed, everything else is only copied.
        if (_links.Launch(link.UrlString) == LinkAction.CopyOnly)
        {
            Copy(link, "Not opened for safety: link copied");
        }
    }

    private void Copy(CardLink link, string confirmation)
    {
        try
        {
            Clipboard.SetText(link.UrlString);
            _view?.ShowToast(confirmation);
        }
        catch (COMException)
        {
            // Another process is holding the clipboard.
            _view?.ShowToast("Could not copy the link");
        }
    }

    private void OnSettingsChanged(object? sender, PropertyChangedEventArgs e)
    {
        var previous = _lastSettings;
        var current = _settings.Settings;
        _lastSettings = current;
        if (previous.StealthModeEnabled != current.StealthModeEnabled)
        {
            _window?.ApplyStealth();
        }
        if (previous.BackendChoice != current.BackendChoice
            || previous.ClaudeCLIPath != current.ClaudeCLIPath
            || previous.CodexCLIPath != current.CodexCLIPath)
        {
            _ = RefreshReadinessAsync();
        }
    }

    private void OnOrchestratorChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(CallOrchestrator.State))
        {
            _ = RefreshMeetingTitleAsync();
            if (_orchestrator.State == CallSessionState.Idle)
            {
                RefreshSetup();
            }
        }
    }

    private void OnDetectedCallChanged() => _view?.SetDetectedCall(_controller.DetectedCall);

    private void OnHudCleared() => _view?.ResetViewState();

    private void OnStealthChanged() => _view?.SetStealth(_stealth.Status.Current);

    private async Task RefreshReadinessAsync()
    {
        if (_disposed)
        {
            return;
        }
        var version = ++_readinessVersion;
        var previous = _readinessCts;
        var current = new CancellationTokenSource();
        _readinessCts = current;
        var token = current.Token;
        if (previous is not null)
        {
            previous.Cancel();
            previous.Dispose();
        }
        try
        {
            var settings = _settings.Settings;
            var mode = _windows.Current.TranscriptionMode;
            var rows = await Task.Run(() => _readiness.EvaluateAsync(settings, mode, token), token);
            if (!_disposed && version == _readinessVersion && !token.IsCancellationRequested)
            {
                _view?.SetSetup(SetupFrom(rows));
            }
        }
        catch (OperationCanceledException)
        {
        }
#pragma warning disable CA1031 // The setup card is advice; System Readiness in Settings shows the same checks.
        catch (Exception error)
#pragma warning restore CA1031
        {
            _log.Warn("hud", $"Readiness check failed: {error.Message}");
        }
    }

    internal static HudSetupState SetupFrom(IEnumerable<ReadinessRow> rows)
    {
        var problems = rows.Where(r => r.Status == ReadinessStatus.NeedsAttention).ToList();
        return new HudSetupState(
            [.. problems.Select(r => $"{r.Title}: {r.Summary}")],
            problems.Any(r => r.Fix == ReadinessFix.MicrophonePrivacy));
    }

    /// <summary>Shown in the header only: a window title can name people, so it is never stored or logged.</summary>
    internal async Task RefreshMeetingTitleAsync()
    {
        var version = ++_meetingTitleVersion;
        var pid = _orchestrator.State == CallSessionState.Idle ? 0 : _controller.SessionCallPid;
        string? title = null;
        if (pid > 0)
        {
            try
            {
                var titles = await ReadWindowTitlesAsync(pid);
                title = SingleTitle(titles);
            }
#pragma warning disable CA1031 // The window title is decorative; never fail a state transition.
            catch (Exception error)
#pragma warning restore CA1031
            {
                _log.Warn("hud", $"Could not read meeting window title: {error.Message}");
                return;
            }
        }
        if (version == _meetingTitleVersion && !_disposed)
        {
            MeetingTitle = title;
            _view?.SetMeetingTitle(title);
        }
    }

    /// <summary>With several windows (a browser), no title is better than a wrong one.</summary>
    internal static string? SingleTitle(IEnumerable<string> titles)
    {
        var distinct = HudFormat.NonBlank(titles).Distinct(StringComparer.Ordinal).Take(2).ToList();
        return distinct.Count == 1 ? distinct[0] : null;
    }
}
