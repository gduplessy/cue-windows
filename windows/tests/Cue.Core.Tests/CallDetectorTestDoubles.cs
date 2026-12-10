using Cue.Core.Audio;

namespace Cue.Core.Tests;

internal sealed class StubAudioProcessInspector : IAudioProcessInspecting
{
    private volatile AudioInspectionSnapshot _snapshot = new([], CameraHot: false);

    public AudioInspectionSnapshot Snapshot
    {
        get => _snapshot;
        set => _snapshot = value;
    }

    public Task<AudioInspectionSnapshot> CaptureSnapshotAsync() => Task.FromResult(_snapshot);
}

internal sealed class MutableClock(DateTimeOffset start)
{
    public DateTimeOffset Now { get; set; } = start;

    public void Advance(double seconds) => Now = Now.AddSeconds(seconds);
}
