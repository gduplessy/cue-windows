using System.Threading.Channels;
using Cue.Core.Agents.Orchestrator;
using Cue.Core.Audio;
using Cue.Core.Models;
using Cue.Core.Transcription;

namespace Cue.App.Tests;

public sealed class CallControllerTests : IDisposable
{
    private readonly HudSandbox _sandbox = new();

    public void Dispose() => _sandbox.Dispose();

    private static DetectedCall Teams() => new("Teams", "ms-teams.exe", 42, cameraActive: false, micActive: true);

    [Fact]
    public void ADetectedCallRaisesTheBannerAndDismissingTakesItDown() => Run((controller, detector, notifier) =>
    {
        var changes = 0;
        controller.DetectedCallChanged += () => changes++;

        detector.OnCallDetected!(Teams());
        Sta.Pump();

        Assert.Equal("Teams", controller.DetectedCall?.AppName);
        Assert.Equal(["detected:Teams"], notifier.Events);

        controller.DismissDetectedCall();

        Assert.Null(controller.DetectedCall);
        Assert.Equal(["detected:Teams", "detected:dismissed"], notifier.Events);
        Assert.Equal(2, changes);
    });

    [Fact]
    public void ErrorNoticesAreLeftToAVisibleHud()
    {
        Sta.Run(() =>
        {
            var orchestrator = _sandbox.Orchestrator();
            using var detector = new CallDetector(new NoProcesses());
            var notifier = new RecordingNotifier();
            using var controller = new CallController(
                _sandbox.Settings, orchestrator, detector, notifier, _sandbox.Log, SynchronizationContext.Current!);
            var visible = true;
            controller.IsHudVisible = () => visible;
            controller.Start();

            orchestrator.ErrorMessage = "seen on the HUD";
            visible = false;
            orchestrator.ErrorMessage = "needs a banner";

            Assert.Equal(["notice:Cue"], notifier.Events);
        });
    }

    [Fact]
    public void StartLiveAndEndCallSwitchDetectorModesAndDeduplicateReportNotice() => Sta.Run(() =>
    {
        var orchestrator = _sandbox.Orchestrator();
        using var detector = new CallDetector(new NoProcesses());
        var notifier = new RecordingNotifier();
        using var controller = new CallController(
            _sandbox.Settings, orchestrator, detector, notifier, _sandbox.Log, SynchronizationContext.Current!);
        var hudShown = 0;
        var hudVisible = false;
        controller.ShowHud = () => hudShown++;
        controller.IsHudVisible = () => hudVisible;
        controller.Start();

        Assert.IsType<CallDetectorMode.IdleDiscovery>(detector.Mode);

        // StartLive with a detected call binds PID, switches to ActiveMonitoring, and shows HUD.
        var settings = _sandbox.Settings.Settings;
        settings.AutoDetectCalls = true;
        settings.AutoEndCalls = true;
        _sandbox.Settings.Settings = settings;

        detector.OnCallDetected!(Teams());
        Sta.Pump();
        controller.StartLive();
        WaitUntil(() => orchestrator.State == CallSessionState.Active);

        Assert.Equal(CallSessionState.Active, orchestrator.State);
        Assert.Equal(42, controller.SessionCallPid);
        Assert.Equal(1, hudShown);
        Assert.Null(controller.DetectedCall);
        Assert.IsType<CallDetectorMode.ActiveMonitoring>(detector.Mode);

        // Starting again while active is a no-op.
        controller.StartLive();
        Assert.Equal(1, hudShown);

        // Ending exports a report, switches detector back to IdleDiscovery, and announces once when HUD is hidden.
        controller.EndCall();
        WaitUntil(() => orchestrator.State == CallSessionState.Idle);

        Assert.IsType<CallDetectorMode.IdleDiscovery>(detector.Mode);
        Assert.NotNull(orchestrator.LastReport);
        Assert.Equal(1, notifier.Events.Count(e => e == "notice:Call notes saved"));

        // Re-entering idle state without a new report does not announce the same report again.
        orchestrator.OnSessionStateChanged?.Invoke(CallSessionState.Idle);
        Assert.Equal(1, notifier.Events.Count(e => e == "notice:Call notes saved"));
    });

    [Fact]
    public void SyncAutoEndBannerFollowsHudVisibilityAndKeepListeningDismissesIt() => Sta.Run(() =>
    {
        var clock = new DateTimeOffset(2026, 6, 1, 12, 0, 0, TimeSpan.Zero);
        using var orchestrator = new CallOrchestrator(
            _sandbox.Settings,
            new QuietSpeech(),
            new QuietAudio(),
            SynchronizationContext.Current!,
            nowProvider: () => clock,
            logger: _sandbox.Log);
        using var detector = new CallDetector(new NoProcesses());
        var notifier = new RecordingNotifier();
        using var controller = new CallController(
            _sandbox.Settings, orchestrator, detector, notifier, _sandbox.Log, SynchronizationContext.Current!);
        var hudVisible = false;
        controller.IsHudVisible = () => hudVisible;
        controller.Start();

        var settings = _sandbox.Settings.Settings;
        settings.AutoDetectCalls = true;
        settings.AutoEndCalls = true;
        _sandbox.Settings.Settings = settings;

        detector.OnCallDetected!(Teams());
        Sta.Pump();
        controller.StartLive();
        WaitUntil(() => orchestrator.State == CallSessionState.Active);

        // Advance past startup grace hold and trigger app termination to enter PendingAutoEnd.
        clock = clock.AddSeconds(60);
        orchestrator.HandleTrackedAppTerminated(orchestrator.TrackedFamilyKey!);
        WaitUntil(() => controller.IsAutoEndPending);
        Assert.Contains("autoend", notifier.Events);

        // Showing the HUD dismisses the banner; hiding it brings the banner back.
        notifier.Events.Clear();
        hudVisible = true;
        controller.SyncAutoEndBanner();
        Assert.Equal(["autoend:dismissed"], notifier.Events);

        notifier.Events.Clear();
        hudVisible = false;
        controller.SyncAutoEndBanner();
        Assert.Equal(["autoend"], notifier.Events);

        // KeepListening clears PendingAutoEnd and dismisses the banner.
        notifier.Events.Clear();
        controller.KeepListening();
        Sta.Pump();
        Assert.False(controller.IsAutoEndPending);
        Assert.Contains("autoend:dismissed", notifier.Events);
    });

    [Fact]
    public void ClearHudClearsOrchestratorAndRaisesHudCleared() => Run((controller, _, _) =>
    {
        var cleared = 0;
        controller.HudCleared += () => cleared++;

        controller.ClearHud();

        Assert.Equal(1, cleared);
    });

    [Fact]
    public void DisablingAutoDetectClearsDetectedCallAndStopsPolling() => Run((controller, detector, _) =>
    {
        detector.OnCallDetected!(Teams());
        Sta.Pump();
        Assert.NotNull(controller.DetectedCall);

        var settings = _sandbox.Settings.Settings;
        settings.AutoDetectCalls = false;
        _sandbox.Settings.Settings = settings;

        Assert.Null(controller.DetectedCall);
        Assert.False(detector.IsRunning);
    });

    private static void WaitUntil(Func<bool> condition)
    {
        var deadline = DateTime.UtcNow.AddSeconds(5);
        while (!condition() && DateTime.UtcNow < deadline)
        {
            Sta.Pump();
            Thread.Sleep(10);
        }
        Assert.True(condition(), "Condition did not become true within 5 seconds.");
    }

    private void Run(Action<CallController, CallDetector, RecordingNotifier> body) => Sta.Run(() =>
    {
        using var detector = new CallDetector(new NoProcesses());
        var notifier = new RecordingNotifier();
        using var controller = new CallController(
            _sandbox.Settings, _sandbox.Orchestrator(), detector, notifier, _sandbox.Log, SynchronizationContext.Current!);
        var settings = _sandbox.Settings.Settings;
        settings.AutoDetectCalls = true;
        _sandbox.Settings.Settings = settings;
        controller.Start();
        body(controller, detector, notifier);
    });

    private sealed class NoProcesses : IAudioProcessInspecting
    {
        public Task<AudioInspectionSnapshot> CaptureSnapshotAsync() =>
            Task.FromResult(new AudioInspectionSnapshot([], false));
    }

    private sealed class QuietSpeech : ITranscriptionEngine
    {
        public string Name => "quiet";

        public Task StartChannelAsync(
            AudioChannel channel,
            ChannelReader<AudioFrame> audioStream,
            Action<TranscriptionUpdate> onUpdate,
            CancellationToken ct = default) => Task.CompletedTask;

        public Task StopAllAsync() => Task.CompletedTask;
    }

    private sealed class QuietAudio : IDualAudioCapture
    {
        public Task<DualAudioStreams> StartAsync(
            bool captureMic = true,
            bool captureSystemAudio = true,
            Action<float>? onMicLevel = null,
            Action<float>? onRemoteLevel = null,
            Action<bool>? onRemoteSilentWarning = null,
            Action? onAudioRouteOrConfigChanged = null,
            CancellationToken ct = default) => Task.FromResult(new DualAudioStreams(
                AudioFrameChannel.CreateBounded().Reader,
                AudioFrameChannel.CreateBounded().Reader));

        public void Stop()
        {
        }
    }
}
