// Ported from macos/Sources/CueApp/CueApp.swift @ upstream 3c93cab (AppDelegate: session commands and call-detection
// wiring). Windows: banners go through INotifier; the update menu belongs to plan 024.

using System.ComponentModel;
using Cue.App.Services;
using Cue.Core.Agents.Orchestrator;
using Cue.Core.Audio;
using Cue.Core.Logging;
using Cue.Core.Models;

namespace Cue.App;

/// <summary>UI-thread owner of the session commands. Every public member runs on the captured context.</summary>
public sealed class CallController : IDisposable
{
    private readonly SettingsStore _settingsStore;
    private readonly CallOrchestrator _orchestrator;
    private readonly CallDetector _detector;
    private readonly INotifier _notifier;
    private readonly CueLogger _log;
    private readonly SynchronizationContext _ui;
    private AppSettings _lastSettings;
    private DetectedCall? _detectedCall;
    private Guid? _announcedReport;
    private bool _disposed;

    public CallController(
        SettingsStore settingsStore,
        CallOrchestrator orchestrator,
        CallDetector detector,
        INotifier notifier,
        CueLogger log,
        SynchronizationContext ui)
    {
        _settingsStore = settingsStore;
        _orchestrator = orchestrator;
        _detector = detector;
        _notifier = notifier;
        _log = log;
        _ui = ui;
        _lastSettings = settingsStore.Settings;
    }

    /// <summary>Set by the shell: shows or focuses the HUD.</summary>
    public Action ShowHud { get; set; } = static () => { };

    /// <summary>Set by the shell: opens the folder of saved call notes.</summary>
    public Action OpenExports { get; set; } = static () => { };

    /// <summary>Set by the shell. A visible HUD already shows what the passing banners would say.</summary>
    public Func<bool> IsHudVisible { get; set; } = static () => false;

    public event Action? DetectedCallChanged;

    public event Action? HudCleared;

    public DetectedCall? DetectedCall
    {
        get => _detectedCall;
        private set
        {
            if (_detectedCall == value)
            {
                return;
            }
            _detectedCall = value;
            if (value is null)
            {
                _notifier.DismissCallDetected();
            }
            DetectedCallChanged?.Invoke();
        }
    }

    /// <summary>Process of the detected call the current session was started for, otherwise 0.</summary>
    public int SessionCallPid { get; private set; }

    public bool CanStart => _orchestrator.State == CallSessionState.Idle;

    public bool CanEndCall => _orchestrator.State is CallSessionState.Active or CallSessionState.Starting;

    public bool IsAutoEndPending => _orchestrator.PendingAutoEnd is not null;

    public void Start()
    {
        _orchestrator.OnSessionStateChanged = HandleSessionStateChanged;
        _orchestrator.OnTrackedFamilyChanged = _detector.BindTrackedFamily;
        _orchestrator.OnPendingAutoEndChanged = HandlePendingAutoEnd;
        _orchestrator.PropertyChanged += OnOrchestratorChanged;
        _settingsStore.PropertyChanged += OnSettingsChanged;

        // Detector callbacks arrive on thread-pool threads under CallMonitoringGate: post, never send.
        _detector.OnCallDetected = detected => Post(() => HandleCallDetected(detected));
        _detector.OnCallEnded = () => Post(() => DetectedCall = null);
        _detector.OnMonitoringSnapshot = snapshot => Post(() => _orchestrator.HandleCallMonitoringSnapshot(snapshot));
        _detector.OnTrackedAppTerminated = key => Post(() => _orchestrator.HandleTrackedAppTerminated(key));
        _detector.OnSystemWillSleep = date => Post(() => _orchestrator.HandleSystemWillSleep(date));
        _detector.OnSystemDidWake = (date, sleptFor) => Post(() => _orchestrator.HandleSystemDidWake(sleptFor, date));

        _detector.SetMode(new CallDetectorMode.IdleDiscovery());
        SyncDetectorPolling();
    }

    /// <summary>Starts for the detected call when there is one, otherwise a manual session.</summary>
    public void StartLive()
    {
        if (!CanStart)
        {
            return;
        }
        if (DetectedCall is { } detected)
        {
            StartDetected(detected);
            return;
        }
        SessionCallPid = 0;
        ShowHud();
        Run(() => _orchestrator.StartSessionAsync("Live Call", new SessionOrigin.Manual(), enableAudioCapture: true));
    }

    public void EndCall() => Run(() =>
        _orchestrator.PendingAutoEnd is not null
            ? _orchestrator.ConfirmAutoEndNowAsync()
            : _orchestrator.StopSessionAndExportAsync());

    public void ClearHud()
    {
        _orchestrator.ClearUI();
        HudCleared?.Invoke();
    }

    public void KeepListening() => _orchestrator.KeepListening();

    /// <summary>The auto-end banner stands in for the HUD strip while the HUD is hidden.</summary>
    public void SyncAutoEndBanner()
    {
        if (_orchestrator.PendingAutoEnd is { } pending && !IsHudVisible())
        {
            _notifier.ShowAutoEnd(pending, KeepListening, EndCall);
        }
        else
        {
            _notifier.DismissAutoEnd();
        }
    }

    public void DismissDetectedCall()
    {
        DetectedCall = null;
        _detector.DismissCurrentDetection();
    }

    /// <summary>
    /// Which family the detector should keep treating as known after a session, so the start prompt does not
    /// reappear for a call that is still running (manual end, or auto-end on silence).
    /// </summary>
    public static string? PreservedCallKey(CallEndReason? reason, string? lastEndedFamilyKey) =>
        reason is null or CallEndReason.DeepSilence or CallEndReason.FarewellSilence ? lastEndedFamilyKey : null;

    public static bool ShouldPoll(CallSessionState state, AppSettings settings) =>
        state == CallSessionState.Idle ? settings.AutoDetectCalls : settings.AutoEndCalls;

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }
        _disposed = true;
        _orchestrator.OnSessionStateChanged = null;
        _orchestrator.OnTrackedFamilyChanged = null;
        _orchestrator.OnPendingAutoEndChanged = null;
        _orchestrator.PropertyChanged -= OnOrchestratorChanged;
        _settingsStore.PropertyChanged -= OnSettingsChanged;
        _detector.Stop();
        DetectedCall = null;
    }

    private void Post(Action action) => _ui.Post(
        _ =>
        {
            if (!_disposed)
            {
                action();
            }
        },
        null);

    private void StartDetected(DetectedCall detected)
    {
        DetectedCall = null;
        // Before the session starts: the HUD reads it when the state changes.
        SessionCallPid = detected.Pid;
        ShowHud();
        // The app name, not a window title, labels the session: the orchestrator logs the label.
        Run(() => _orchestrator.StartSessionAsync(detected.AppName, SessionOrigin.From(detected), enableAudioCapture: true));
    }

    private void HandleCallDetected(DetectedCall detected)
    {
        if (!_settingsStore.Settings.AutoDetectCalls || !CanStart)
        {
            return;
        }
        DetectedCall = detected;
        _notifier.ShowCallDetected(
            detected,
            () =>
            {
                if (DetectedCall?.Id == detected.Id && CanStart)
                {
                    StartDetected(detected);
                }
            },
            DismissDetectedCall);
    }

    private void HandleSessionStateChanged(CallSessionState state)
    {
        if (state == CallSessionState.Idle)
        {
            _detector.SetMode(
                new CallDetectorMode.IdleDiscovery(),
                PreservedCallKey(_orchestrator.LastCallEndReason, _orchestrator.LastEndedTrackedFamilyKey));
        }
        else
        {
            DetectedCall = null;
            if (state == CallSessionState.Starting || _detector.Mode is CallDetectorMode.IdleDiscovery)
            {
                _detector.SetMode(new CallDetectorMode.ActiveMonitoring(_orchestrator.TrackedFamilyKey));
            }
        }
        SyncDetectorPolling();
        AnnounceReport();
    }

    private void HandlePendingAutoEnd(PendingAutoEnd? pending) => SyncAutoEndBanner();

    private void OnOrchestratorChanged(object? sender, PropertyChangedEventArgs change)
    {
        if (change.PropertyName == nameof(CallOrchestrator.PendingAutoEnd))
        {
            // Also the countdown ticks, and the paths that clear it without the callback.
            SyncAutoEndBanner();
        }
        else if (change.PropertyName == nameof(CallOrchestrator.ErrorMessage)
            && _orchestrator.ErrorMessage is { } error
            && !IsHudVisible())
        {
            _notifier.Show("Cue", error, ShowHud);
        }
    }

    private void AnnounceReport()
    {
        if (_orchestrator.State == CallSessionState.Idle
            && _orchestrator.LastReport is { } report
            && report.Id != _announcedReport)
        {
            _announcedReport = report.Id;
            if (!IsHudVisible())
            {
                _notifier.Show("Call notes saved", "Click to open the folder.", OpenExports);
            }
        }
    }

    private void OnSettingsChanged(object? sender, PropertyChangedEventArgs change)
    {
        var previous = _lastSettings;
        var current = _settingsStore.Settings;
        _lastSettings = current;
        if (previous.AutoEndCalls != current.AutoEndCalls)
        {
            _orchestrator.HandleAutoEndSettingChanged(current.AutoEndCalls);
        }
        if (previous.AutoEndCalls != current.AutoEndCalls || previous.AutoDetectCalls != current.AutoDetectCalls)
        {
            SyncDetectorPolling();
        }
    }

    private void SyncDetectorPolling()
    {
        if (ShouldPoll(_orchestrator.State, _settingsStore.Settings))
        {
            _detector.Start();
            return;
        }
        _detector.Stop();
        if (_orchestrator.State == CallSessionState.Idle)
        {
            DetectedCall = null;
        }
    }

    private async void Run(Func<Task> command)
    {
        try
        {
            await command();
        }
#pragma warning disable CA1031 // A failed command must not take down the tray app.
        catch (Exception error)
#pragma warning restore CA1031
        {
            _log.Error("app", $"Command failed: {error}");
            _notifier.Show("Cue", error.Message);
        }
    }
}
