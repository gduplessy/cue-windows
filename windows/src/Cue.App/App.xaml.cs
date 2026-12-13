// Ported from macos/Sources/CueApp/CueApp.swift @ upstream 3c93cab (application lifecycle). Windows: a tray application
// with no main window; the composition root is Composition/CompositionRoot.cs.

using System.ComponentModel;
using System.IO;
using System.Windows;
using System.Windows.Threading;
using Cue.App.About;
using Cue.App.Banners;
using Cue.App.Composition;
using Cue.App.Hud;
using Cue.App.Services;
using Cue.App.Settings;
using Cue.App.Shell;
using Cue.App.Updates;
using Cue.Core.Agents;
using Cue.Core.Agents.Orchestrator;
using Cue.Core.Audio;
using Cue.Core.Logging;
using Cue.Core.Memory;
using Cue.Core.Models;
using Cue.Core.Platform;
using Cue.Platform.Windows.Hotkeys;
using Cue.Platform.Windows.Security;
using Cue.Platform.Windows.Startup;
using Cue.Speech;
using Microsoft.Extensions.DependencyInjection;

namespace Cue.App;

public partial class App : Application, IDisposable
{
    /// <summary>
    /// QA switch: <c>--data-root &lt;folder&gt;</c> keeps settings, logs, models and notes under that folder, so a
    /// test run never touches the real profile.
    /// </summary>
    private const string DataRootSwitch = "--data-root";

    private SingleInstance? _instance;
    private ServiceProvider? _services;
    private CueLogger? _log;
    private TrayIcon? _tray;
    private Vision.ReviewWindow? _review;
    private CallController? _controller;
    private HotkeyWindow? _hotkeys;
    private SettingsViewModel? _settingsModel;
    private SettingsWindow? _settingsWindow;
    private HudCoordinator? _hud;
    private CallOrchestrator? _orchestrator;
    private ClaudeAuthState? _auth;
    private WindowsSettingsStore? _windows;
    private PropertyChangedEventHandler? _orchestratorChanged;
    private Action? _authChanged;
    private Action? _windowsChanged;
    private bool _unhandledExceptionAttached;
    private bool _shuttingDown;
    private bool _disposed;

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        ApplyDataRoot(e.Args);

        _instance = SingleInstance.Acquire();
        if (_instance is null)
        {
            // The running instance was asked to show itself.
            Shutdown(0);
            return;
        }

        // Before settings load: they can switch LLM tracing on, and traces must be owner-only.
        var log = CueLogger.Shared;
        log.CreateOwnerOnlyFile = OwnerOnlyFile.Create;
        _log = log;
        AppDomain.CurrentDomain.UnhandledException += OnUnhandledException;
        _unhandledExceptionAttached = true;
        log.Info("app", "Starting Cue");

        var services = new ServiceCollection().AddCue(log).AddCueUpdates(e.Args);
        services.AddSingleton<TrayIcon>();
        services.AddCueHud(log);
        services.AddSingleton<SettingsViewModel>();
        services.AddSingleton(p => new CallController(
            p.GetRequiredService<SettingsStore>(),
            p.GetRequiredService<CallOrchestrator>(),
            p.GetRequiredService<CallDetector>(),
            p.GetRequiredService<INotifier>(),
            log,
            SynchronizationContext.Current!));
        _services = services.BuildServiceProvider();

        Compose(_services);
    }

    protected override void OnExit(ExitEventArgs e)
    {
        Dispose();
        base.OnExit(e);
    }

    /// <summary>Quit order: stop inputs, dispose the orchestrator, kill CLI children, release the rest, flush.</summary>
    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }
        _disposed = true;
        _shuttingDown = true;
        _log?.Info("app", "Terminating Cue");
        if (_unhandledExceptionAttached)
        {
            AppDomain.CurrentDomain.UnhandledException -= OnUnhandledException;
            _unhandledExceptionAttached = false;
        }
        if (_orchestrator is not null && _orchestratorChanged is not null)
        {
            _orchestrator.PropertyChanged -= _orchestratorChanged;
            _orchestratorChanged = null;
        }
        if (_auth is not null && _authChanged is not null)
        {
            _auth.Changed -= _authChanged;
            _authChanged = null;
        }
        if (_windows is not null && _windowsChanged is not null)
        {
            _windows.Changed -= _windowsChanged;
            _windowsChanged = null;
        }
        if (_hud is not null && _controller is not null)
        {
            _hud.VisibilityChanged -= _controller.SyncAutoEndBanner;
        }
        _review?.Close();
        _hotkeys?.Dispose();
        _controller?.Dispose();
        _hud?.Dispose();
        _services?.GetService<BannerController>()?.Dispose();
        _services?.GetService<CallOrchestrator>()?.Dispose();
        ManagedProcessRegistry.Shared.TerminateAll();
        // WPF objects must be released on this thread, before the provider is disposed off it.
        _tray?.Dispose();
        if (_services is { } services)
        {
            // The speech engine is async-disposable only; its teardown must not hang the exit.
            if (!Task.Run(async () => await services.DisposeAsync()).Wait(TimeSpan.FromSeconds(5)))
            {
                _log?.Warn("app", "Service shutdown timed out");
            }
        }
        _instance?.Dispose();
        _log?.Flush();
        GC.SuppressFinalize(this);
    }

    private static void ApplyDataRoot(string[] args)
    {
        var index = Array.IndexOf(args, DataRootSwitch);
        if (index < 0 || index + 1 >= args.Length)
        {
            return;
        }
        var root = Path.GetFullPath(args[index + 1]);
        CuePaths.AppData = () => Path.Combine(root, "Roaming");
        CuePaths.LocalAppData = () => Path.Combine(root, "Local");
        CuePaths.Documents = () => Path.Combine(root, "Documents");
    }

    private void Compose(ServiceProvider services)
    {
        var log = services.GetRequiredService<CueLogger>();
        var settings = services.GetRequiredService<SettingsStore>();
        var windows = services.GetRequiredService<WindowsSettingsStore>();
        var orchestrator = services.GetRequiredService<CallOrchestrator>();
        var auth = services.GetRequiredService<ClaudeAuthState>();
        var notifier = services.GetRequiredService<INotifier>();
        var updates = services.GetRequiredService<UpdateViewModel>();
        _orchestrator = orchestrator;
        _auth = auth;
        _windows = windows;
        _tray = services.GetRequiredService<TrayIcon>();
        _controller = services.GetRequiredService<CallController>();
        _settingsModel = services.GetRequiredService<SettingsViewModel>();

        _hud = services.GetRequiredService<HudCoordinator>();
        _hud.OpenSettings = () => ShowSettings(readiness: false);
        _hud.OpenMemoryFolder = () => _ = OpenMemoryFolderAsync(settings.Settings, log);
        _hud.VisibilityChanged += _controller.SyncAutoEndBanner;
        _controller.IsHudVisible = () => _hud.IsVisible;
        _controller.ShowHud = ShowHud;
        _controller.OpenExports = () => ShellOpener.OpenFolder(settings.Settings.ExportDirectory);
        _tray.Attach(_controller, windows, new TrayCommands(
            ShowHud: ShowHud,
            OpenExports: _controller.OpenExports,
            OpenMemory: () => _ = OpenMemoryFolderAsync(settings.Settings, log),
            OpenLog: () => OpenDiagnosticLog(log),
            OpenLogsFolder: () => ShellOpener.OpenFolder(log.LogsDirectoryPath),
            OpenSettings: () => ShowSettings(readiness: false),
            CheckForUpdates: () =>
            {
                if (_disposed)
                {
                    return;
                }
                ShowSettings(readiness: false, selectGeneral: true);
                updates.CheckNowCommand.Execute(null);
            },
            AvailableUpdate: () => _disposed ? null : updates.AvailableTitle,
            About: () => new AboutWindow().Show(),
            Quit: () =>
            {
                _shuttingDown = true;
                Shutdown(0);
            })
        {
            OpenVision = () =>
            {
                if (_review is null)
                {
                    _review = new Vision.ReviewWindow(orchestrator, _hud, services.GetRequiredService<SherpaTranscriptionEngine>().RemotePitch);
                    _review.Closed += (_, _) => _review = null;
                    _review.Show();
                }
                if (_review.WindowState == WindowState.Minimized) _review.WindowState = WindowState.Normal;
                _review.Activate();
            },
#if DEBUG
            InjectDemoCards = () =>
            {
                orchestrator.InjectDemoRichCards();
                ShowHud();
            },
#endif
        });

        _hotkeys = new HotkeyWindow(OnHotkey);
        ApplyHotkeys(windows);
        _windowsChanged = () => ApplyHotkeys(windows);
        windows.Changed += _windowsChanged;

        _orchestratorChanged = (_, change) => OnOrchestratorChanged(orchestrator, auth, change);
        orchestrator.PropertyChanged += _orchestratorChanged;
        _authChanged = () => Dispatcher.BeginInvoke(() =>
        {
            if (_disposed)
            {
                return;
            }
            UpdateTray(orchestrator, auth);
            if (auth.Failed)
            {
                notifier.Show("Cue", ClaudeAuthState.Hint);
            }
        });
        auth.Changed += _authChanged;

        _hud.Start();
        _controller.Start();
        // Upstream opens the HUD at launch.
        ShowHud();
        _instance?.Listen(() => Dispatcher.BeginInvoke(() =>
        {
            if (!_disposed)
            {
                ShowHud();
            }
        }));
        _ = LoadSpeechAsync(services.GetRequiredService<SherpaTranscriptionEngine>(), log);
        // Upstream checks only when running as the packaged app.
        if (VelopackUpdateInstaller.IsInstalled)
        {
            _ = updates.CheckInBackgroundAsync(
                () => !_disposed && settings.Settings.AutoCheckForUpdates,
                title =>
                {
                    if (!_disposed)
                    {
                        notifier.Show("Cue", title, () => ShowSettings(readiness: false, selectGeneral: true));
                    }
                });
        }

        if (!windows.Current.FirstRunCompleted)
        {
            Dispatcher.BeginInvoke(
                () =>
                {
                    if (!_disposed)
                    {
                        ShowSettings(readiness: true);
                    }
                },
                DispatcherPriority.ApplicationIdle);
        }
    }

    private static async Task LoadSpeechAsync(SherpaTranscriptionEngine engine, CueLogger log)
    {
        try
        {
            await engine.LoadAsync();
        }
#pragma warning disable CA1031 // A missing model is reported by System Readiness and again when a session starts.
        catch (Exception error)
#pragma warning restore CA1031
        {
            log.Warn("speech", $"Speech model not loaded at start-up: {error.Message}");
        }
    }

    private static async Task OpenMemoryFolderAsync(AppSettings settings, CueLogger log)
    {
        try
        {
            var path = await Task.Run(() =>
            {
                var store = MarkdownMemoryStore.Shared(settings.MemoryDirectory);
                store.EnsureVaultInitialized(settings.UserDisplayName, settings.UserContext);
                return Path.GetDirectoryName(store.VaultStats().MemoryFilePath)!;
            });
            ShellOpener.OpenFolder(path, createIfMissing: false);
        }
#pragma warning disable CA1031 // Upstream ignores vault errors here (`try?`).
        catch (Exception error)
#pragma warning restore CA1031
        {
            log.Warn("memory", $"Could not open the memory folder: {error.Message}");
        }
    }

    private static void OpenDiagnosticLog(CueLogger log)
    {
        if (!File.Exists(log.LogPath))
        {
            log.Info("app", "Opened diagnostic log");
        }
        log.Flush();
        ShellOpener.OpenDocument(log.LogPath);
    }

    private void OnHotkey(HotkeyAction action)
    {
        switch (action)
        {
            case HotkeyAction.ShowHud:
                ShowHud();
                break;
            case HotkeyAction.StartSession:
                _controller?.StartLive();
                break;
            case HotkeyAction.ClearHud:
                _controller?.ClearHud();
                break;
            case HotkeyAction.EndAndExport:
                _controller?.EndCall();
                break;
            default:
                break;
        }
    }

    private void ApplyHotkeys(WindowsSettingsStore windows)
    {
        if (_hotkeys is not { } hotkeys)
        {
            return;
        }
        var statuses = hotkeys.Apply(windows.Current.Hotkeys());
        foreach (var status in statuses.Where(s => s.State is HotkeyState.Conflict or HotkeyState.Failed or HotkeyState.Invalid))
        {
            _log?.Warn("app", $"Hotkey {status.Action} ({status.Gesture}) not registered: {status.State} {status.Win32Error}");
        }
        _settingsModel?.SetHotkeyStatuses(statuses);
    }

    private void OnOrchestratorChanged(CallOrchestrator orchestrator, ClaudeAuthState auth, PropertyChangedEventArgs change)
    {
        if (_disposed)
        {
            return;
        }
        if (change.PropertyName is nameof(CallOrchestrator.State) or nameof(CallOrchestrator.PendingAutoEnd))
        {
            UpdateTray(orchestrator, auth);
        }
    }

    private void UpdateTray(CallOrchestrator orchestrator, ClaudeAuthState auth)
    {
        if (_disposed)
        {
            return;
        }
        _tray?.SetStatus(
            orchestrator.State == CallSessionState.Idle ? "Cue" : $"Cue: {orchestrator.State}",
            TrayIconImage.StateFor(orchestrator.State, orchestrator.PendingAutoEnd is not null, auth.Failed));
    }

    private void ShowHud()
    {
        if (!_disposed)
        {
            _hud?.Show();
        }
    }

    private void ShowSettings(bool readiness, bool selectGeneral = false)
    {
        if (_disposed || _shuttingDown)
        {
            return;
        }
        if (_settingsWindow is null)
        {
            _settingsWindow = new SettingsWindow(_settingsModel!);
            _settingsWindow.Closed += (_, _) =>
            {
                _settingsWindow = null;
                // A model or CLI may have been set up there.
                if (!_disposed && !_shuttingDown && !Dispatcher.HasShutdownStarted && !Dispatcher.HasShutdownFinished)
                {
                    _hud?.RefreshSetup();
                }
            };
        }
        if (readiness)
        {
            _settingsWindow.ShowReadiness();
        }
        else if (selectGeneral)
        {
            _settingsWindow.ShowGeneral();
        }
        _settingsWindow.Show();
        _settingsWindow.WindowState = WindowState.Normal;
        _settingsWindow.Activate();
    }

    private void OnUnhandledException(object sender, UnhandledExceptionEventArgs e)
    {
        ManagedProcessRegistry.Shared.TerminateAll();
        _log?.Error("app", $"Unhandled exception: {e.ExceptionObject}");
        _log?.Flush();
    }
}
