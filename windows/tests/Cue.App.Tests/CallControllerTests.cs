using Cue.Core.Audio;
using Cue.Core.Models;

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
}
