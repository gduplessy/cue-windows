// Windows: behavior specific to the port (unknown camera, ISystemEvents wiring, injected wake check).

using Cue.Core.Audio;

namespace Cue.Core.Tests;

public class CallDetectorWindowsTests
{
    private sealed class FakeSystemEvents : ISystemEvents
    {
        public event Action<DateTimeOffset>? WillSleep;

        public event Action<DateTimeOffset, double>? DidWake;

        public event Action<int>? ProcessExited;

        public List<int> Watched { get; } = [];

        public void WatchProcess(int pid) => Watched.Add(pid);

        public void Sleep() => WillSleep?.Invoke(DateTimeOffset.UtcNow);

        public void Wake(double duration) => DidWake?.Invoke(DateTimeOffset.UtcNow, duration);

        public void Exit(int pid) => ProcessExited?.Invoke(pid);
    }

    [Fact(DisplayName = "A duplex app with input and output is detected while the camera is always unknown")]
    public async Task DetectsDuplexCallWithUnknownCamera()
    {
        var stub = new StubAudioProcessInspector
        {
            Snapshot = new AudioInspectionSnapshot([new(21, "slack.exe", true, true)], CameraHot: null),
        };
        using var detector = new CallDetector(stub);
        List<Cue.Core.Models.DetectedCall> detected = [];
        detector.OnCallDetected = detected.Add;

        await detector.PollOnceAsync();
        await detector.PollOnceAsync();
        await detector.PollOnceAsync();

        Assert.Equal("Slack", Assert.Single(detected).AppName);
        Assert.False(detected[0].CameraActive);
    }

    [Fact(DisplayName = "System events drive sleep, wake and tracked-app termination only while started")]
    public async Task SystemEventsAreWired()
    {
        var events = new FakeSystemEvents();
        // A long interval and an idle snapshot: the background loop's first poll cannot interfere.
        var stub = new StubAudioProcessInspector
        {
            Snapshot = new AudioInspectionSnapshot(
                [new(31, "zoom.exe", true, true), new(32, "cpthost.exe", true, false), new(33, "chrome.exe", true, true)],
                CameraHot: null),
        };
        using var detector = new CallDetector(stub, pollIntervalSeconds: 600, systemEvents: events);
        List<string> terminated = [];
        var sleeps = 0;
        List<double> wakes = [];
        detector.OnTrackedAppTerminated = terminated.Add;
        detector.OnSystemWillSleep = _ => sleeps++;
        detector.OnSystemDidWake = (_, duration) => wakes.Add(duration);
        detector.SetMode(new CallDetectorMode.ActiveMonitoring("us.zoom.xos"));

        events.Sleep();
        Assert.Equal(0, sleeps);

        detector.Start();
        // Another poll may already be in flight, so poll until the registration shows up.
        for (var attempt = 0; attempt < 100 && events.Watched.Count < 2; attempt++)
        {
            await detector.PollOnceAsync();
            await Task.Delay(10);
        }

        Assert.Equal([31, 32], events.Watched);

        events.Wake(120);
        Assert.Equal([120.0], wakes); // sleep was not seen: the reported duration is used

        events.Exit(32); // helper exit
        events.Exit(999); // never watched
        Assert.Empty(terminated);
        events.Exit(31);
        events.Exit(31);
        Assert.Equal(["us.zoom.xos"], terminated);

        detector.Stop();
        events.Sleep();
        Assert.Equal(0, sleeps);
    }

    [Fact(DisplayName = "DefaultWakeOSAbsentCheck needs both directions gone for dedicated apps and treats errors as present")]
    public void DefaultWakeOSAbsentCheck()
    {
        AudioProcessSnapshot[] outputOnly = [new(41, "zoom.exe", false, true)];

        Assert.False(CallEndMonitor.DefaultWakeOSAbsentCheck(null, "us.zoom.xos", true));
        Assert.True(CallEndMonitor.DefaultWakeOSAbsentCheck([], "us.zoom.xos", true));
        Assert.False(CallEndMonitor.DefaultWakeOSAbsentCheck(outputOnly, "us.zoom.xos", true));
        Assert.True(CallEndMonitor.DefaultWakeOSAbsentCheck(outputOnly, "us.zoom.xos", false));
    }

    [Fact(DisplayName = "SessionOrigin.From resolves family metadata")]
    public void SessionOriginFromDetectedCall()
    {
        var origin = SessionOrigin.From(new Cue.Core.Models.DetectedCall("x", "zoom.exe", 1, false, true));

        Assert.Equal(new SessionOrigin.AutoDetected("us.zoom.xos", "Zoom", true), origin);
        Assert.Equal("us.zoom.xos", origin.FamilyKey);
        Assert.Null(new SessionOrigin.Manual().AppName);
    }

    [Fact(DisplayName = "AudioLevelThrottle coalesces to the peak and clamps non-finite levels")]
    public void LevelThrottleKeepsPeak()
    {
        var throttle = new AudioLevelThrottle(0.05);

        Assert.Equal(0.2f, throttle.Ingest(0.2f, 10.00));
        Assert.Null(throttle.Ingest(0.9f, 10.01));
        Assert.Null(throttle.Ingest(float.NaN, 10.02));
        Assert.Equal(0.9f, throttle.Ingest(0.1f, 10.06));
    }
}
