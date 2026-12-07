// Ported from Tests/CueCoreTests/CallEndIntegrationTests.swift @ upstream 3c93cab
// Plan 017 ports the CallEndMonitor and CallDetector tests; the CallOrchestrator tests are plan 019.
// Windows: CallDetector fixtures use the Windows exe name of each app family; family keys are unchanged.

using Cue.Core.Audio;
using Cue.Core.Models;

namespace Cue.Core.Tests;

public class CallEndIntegrationTests
{
    private static readonly DateTimeOffset T0 = DateTimeOffset.FromUnixTimeSeconds(1_760_000_000);

    private static DateTimeOffset At(double seconds) => T0.AddSeconds(seconds);

    private static ActiveCallMonitoringSnapshot ZoomSnapshot(bool running, bool cameraHot) => new(
        TrackedFamilyKey: "us.zoom.xos",
        TrackedFamilyName: "Zoom",
        TrackedFamilyIsDedicated: true,
        TrackedAnyInput: running,
        TrackedAnyOutput: running,
        CameraHot: cameraHot,
        OtherActiveCall: null,
        IsCoreAudioError: false);

    private static SessionOrigin.AutoDetected ZoomOrigin() => new SessionOrigin.AutoDetected("us.zoom.xos", "Zoom", true);

    [Fact(DisplayName = "CallEndMonitor opportunistically late-binds manual sessions after >=4s and ignores stale pre-bind snapshots")]
    public void MonitorOpportunisticLateBindingAndStaleSnapshotSafety()
    {
        var clock = new MutableClock(At(0));
        using var monitor = new CallEndMonitor(tickIntervalSeconds: 60.0, nowProvider: () => clock.Now);

        List<string> lateBoundFamilies = [];
        List<PendingAutoEnd?> pendingEvents = [];
        monitor.OnLateBoundFamily = lateBoundFamilies.Add;
        monitor.OnPendingAutoEndChanged = pendingEvents.Add;

        monitor.Start(new SessionOrigin.Manual(), enabled: true, startedAt: At(0));
        Assert.Null(monitor.TrackedFamilyKey);

        var zoomDetected = new DetectedCall("Zoom", "us.zoom.xos", 4242, cameraActive: false, micActive: true);
        var preBindSnap = new ActiveCallMonitoringSnapshot(null, null, false, false, false, false, zoomDetected, false);

        // Poll 1 (t=65) & Poll 2 (t=67, 2s elapsed < 4s): not yet late-bound
        clock.Now = At(65);
        monitor.RecordMonitoringSnapshot(preBindSnap);
        Assert.Empty(lateBoundFamilies);
        Assert.Null(monitor.TrackedFamilyKey);

        clock.Now = At(67);
        monitor.RecordMonitoringSnapshot(preBindSnap);
        Assert.Empty(lateBoundFamilies);

        // Poll 3 (t=69, 4s elapsed >= 4s): opportunistically late-binds to Zoom!
        clock.Now = At(69);
        monitor.RecordMonitoringSnapshot(preBindSnap);
        Assert.Equal(["us.zoom.xos"], lateBoundFamilies);
        Assert.Equal("us.zoom.xos", monitor.TrackedFamilyKey);

        // Stale in-flight pre-bind snapshot arriving right after late-bind must NOT trigger OS drop
        clock.Now = At(70);
        monitor.RecordMonitoringSnapshot(preBindSnap);
        clock.Now = At(85);
        monitor.Tick();
        Assert.Null(monitor.PendingAutoEnd);

        // Record speech at t=88, then Zoom drops cleanly at t=90 -> fast 10s Path 1B fires at t=100!
        monitor.RecordAcceptedFinalSegment(
            new TranscriptSegment(AudioChannel.RemoteSystem, "Great talking with you today.", timestamp: At(88)));
        var droppedSnap = ZoomSnapshot(running: false, cameraHot: false);
        clock.Now = At(90);
        monitor.RecordMonitoringSnapshot(droppedSnap);
        clock.Now = At(99);
        monitor.Tick();
        Assert.Null(monitor.PendingAutoEnd);

        clock.Now = At(100);
        monitor.Tick();
        Assert.Equal(new CallEndReason.OsCallEnded("Zoom"), monitor.PendingAutoEnd?.Reason);
        Assert.Equal(At(88), monitor.PendingAutoEnd?.EffectiveEndedAt);
        Assert.Equal(15, pendingEvents[^1]?.SecondsRemaining);

        monitor.Stop();
    }

    [Fact(DisplayName = "CallEndMonitor evaluates wake-before-route ordering with reversible 10s countdown and cancels countdown when disabled mid-call")]
    public void MonitorWakeBeforeRouteAndDynamicDisable()
    {
        // 1. didWake arrives BEFORE wake-induced route change -> 10s countdown, ignores route churn, finalizes at +10s
        var clock1 = new MutableClock(At(0));
        using var monitor1 = new CallEndMonitor(
            tickIntervalSeconds: 60.0,
            nowProvider: () => clock1.Now,
            wakeOSAbsentChecker: (familyKey, isDedicated) =>
            {
                Assert.Equal("us.zoom.xos", familyKey);
                Assert.True(isDedicated);
                return true;
            });
        List<(CallEndReason Reason, DateTimeOffset EndedAt)> finalized1 = [];
        monitor1.OnAutoFinalize = (reason, endedAt) => finalized1.Add((reason, endedAt));

        monitor1.Start(ZoomOrigin(), enabled: true, startedAt: At(0));
        monitor1.RecordAcceptedFinalSegment(
            new TranscriptSegment(AudioChannel.RemoteSystem, "Let's finalize the roadmap.", timestamp: At(95)));
        clock1.Now = At(100);
        monitor1.RecordSystemWillSleep(At(100));

        clock1.Now = At(190);
        monitor1.RecordSystemDidWake(sleepDuration: 90, date: At(190));
        Assert.Equal(new CallEndReason.SystemSleep(), monitor1.PendingAutoEnd?.Reason);
        Assert.Equal(At(95), monitor1.PendingAutoEnd?.EffectiveEndedAt);
        // Follow-up route change from audio hardware re-enumeration does NOT cancel post-sleep countdown
        monitor1.RecordRouteOrConfigChange(At(190.1));
        Assert.Equal(new CallEndReason.SystemSleep(), monitor1.PendingAutoEnd?.Reason);

        clock1.Now = At(200);
        monitor1.Tick();
        Assert.Single(finalized1);
        Assert.Equal(new CallEndReason.SystemSleep(), finalized1[0].Reason);
        Assert.Equal(At(95), finalized1[0].EndedAt);

        // 2. Route change arrives right BEFORE didWake -> didWake STILL enters 10s countdown and finalizes at +10s!
        var clock2 = new MutableClock(At(0));
        using var monitor2 = new CallEndMonitor(
            tickIntervalSeconds: 60.0,
            nowProvider: () => clock2.Now,
            wakeOSAbsentChecker: (_, _) => true);
        List<(CallEndReason Reason, DateTimeOffset EndedAt)> finalized2 = [];
        monitor2.OnAutoFinalize = (reason, endedAt) => finalized2.Add((reason, endedAt));

        monitor2.Start(ZoomOrigin(), enabled: true, startedAt: At(0));
        monitor2.RecordAcceptedFinalSegment(
            new TranscriptSegment(AudioChannel.LocalMic, "Sounds good.", timestamp: At(110)));
        monitor2.RecordSystemWillSleep(At(120));
        monitor2.RecordRouteOrConfigChange(At(200.0));
        monitor2.RecordSystemDidWake(sleepDuration: 80, date: At(200.05));
        Assert.Equal(new CallEndReason.SystemSleep(), monitor2.PendingAutoEnd?.Reason);
        Assert.Equal(At(110), monitor2.PendingAutoEnd?.EffectiveEndedAt);

        clock2.Now = At(210.1);
        monitor2.Tick();
        Assert.Single(finalized2);
        Assert.Equal(new CallEndReason.SystemSleep(), finalized2[0].Reason);
        Assert.Equal(At(110), finalized2[0].EndedAt);

        // 3. Disabling auto-end mid-countdown cancels pendingAutoEnd and suppresses finalize
        var clock3 = new MutableClock(At(0));
        using var monitor3 = new CallEndMonitor(tickIntervalSeconds: 60.0, nowProvider: () => clock3.Now);
        List<PendingAutoEnd?> pending3 = [];
        var finalized3 = 0;
        monitor3.OnPendingAutoEndChanged = pending3.Add;
        monitor3.OnAutoFinalize = (_, _) => finalized3++;

        monitor3.Start(ZoomOrigin(), enabled: true, startedAt: At(0));
        var droppedZoom = ZoomSnapshot(running: false, cameraHot: false);
        clock3.Now = At(20);
        monitor3.RecordMonitoringSnapshot(droppedZoom);
        clock3.Now = At(30);
        monitor3.Tick();
        Assert.NotNull(monitor3.PendingAutoEnd);

        monitor3.SetEnabled(false);
        Assert.Null(monitor3.PendingAutoEnd);
        Assert.Null(pending3[^1]);

        // Advancing well past countdown expiry while disabled never finalizes
        clock3.Now = At(100);
        monitor3.Tick();
        Assert.Equal(0, finalized3);
        monitor3.Stop();
    }

    [Fact(DisplayName = "CallEndMonitor.recordTrackedAppTerminated clears stale OS presence so ticks and audio callbacks do not auto-cancel countdown")]
    public void MonitorTrackedAppTerminatedSurvivesTicksAndAudioLevels()
    {
        var clock = new MutableClock(At(0));
        using var monitor = new CallEndMonitor(tickIntervalSeconds: 60, nowProvider: () => clock.Now);
        List<PendingAutoEnd?> pendingUpdates = [];
        (CallEndReason Reason, DateTimeOffset EndedAt)? finalized = null;
        monitor.OnPendingAutoEndChanged = pendingUpdates.Add;
        monitor.OnAutoFinalize = (reason, endedAt) => finalized = (reason, endedAt);

        monitor.Start(ZoomOrigin(), enabled: true, startedAt: At(0));

        // Active Zoom snapshot sets cached trackedAnyInput = true
        clock.Now = At(20);
        monitor.RecordMonitoringSnapshot(ZoomSnapshot(running: true, cameraHot: true));

        // User quits Zoom before any dropped poll arrives
        clock.Now = At(25);
        monitor.RecordTrackedAppTerminated("us.zoom.xos", At(25));
        Assert.Equal(new CallEndReason.AppTerminated("Zoom"), monitor.PendingAutoEnd?.Reason);
        Assert.Equal(10, monitor.PendingAutoEnd?.SecondsRemaining);

        // Immediate ticks + audio level bursts before the next poll MUST NOT auto-cancel!
        for (var second = 26; second <= 34; second++)
        {
            clock.Now = At(second);
            monitor.RecordAudioLevel(AudioChannel.LocalMic, 0.4f, At(second));
            monitor.Tick();
            Assert.Equal(new CallEndReason.AppTerminated("Zoom"), monitor.PendingAutoEnd?.Reason);
        }

        // At t=35 (10s countdown elapsed), finalizes cleanly with .appTerminated
        clock.Now = At(35);
        monitor.Tick();
        Assert.Equal(new CallEndReason.AppTerminated("Zoom"), finalized?.Reason);
        Assert.DoesNotContain(pendingUpdates, p => p is null);
    }

    private sealed class GatedInspector : IAudioProcessInspecting
    {
        private readonly TaskCompletionSource _started = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource _release = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task CaptureStarted => _started.Task;

        public void ReleaseCapture() => _release.TrySetResult();

        public async Task<AudioInspectionSnapshot> CaptureSnapshotAsync()
        {
            _started.TrySetResult();
            await _release.Task;
            return new AudioInspectionSnapshot([new(99, "zoom.exe", true, true)], CameraHot: true);
        }
    }

    [Fact(DisplayName = "CallDetector discards in-flight pre-quit poll snapshot when tracked app terminates mid-poll")]
    public async Task DetectorDiscardsStaleInFlightPollOnAppTermination()
    {
        var inspector = new GatedInspector();
        using var detector = new CallDetector(inspector, pollIntervalSeconds: 60);
        detector.SetMode(new CallDetectorMode.ActiveMonitoring("us.zoom.xos"));

        List<ActiveCallMonitoringSnapshot> receivedSnapshots = [];
        List<string> terminatedFamilies = [];
        detector.OnMonitoringSnapshot = receivedSnapshots.Add;
        detector.OnTrackedAppTerminated = terminatedFamilies.Add;

        var pollTask = detector.PollOnceAsync();
        await inspector.CaptureStarted;

        // App quits while PollOnceAsync() is awaiting capture
        detector.HandleApplicationTerminated("zoom.exe");
        inspector.ReleaseCapture();
        await pollTask;

        Assert.Equal(["us.zoom.xos"], terminatedFamilies);
        Assert.Empty(receivedSnapshots);
    }
}
