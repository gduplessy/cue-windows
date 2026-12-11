using Cue.Platform.Windows.Audio;

namespace Cue.Platform.Tests.Audio;

public class WindowsDualAudioCaptureLifecycleTests
{
    [Fact]
    public async Task StartAsyncAfterDisposeThrowsObjectDisposedException()
    {
        var capture = new WindowsDualAudioCapture();
        capture.Dispose();

        await Assert.ThrowsAsync<ObjectDisposedException>(
            () => capture.StartAsync(captureMic: false, captureSystemAudio: false));
    }

    [Fact]
    public void StopAndDisposeAreIdempotent()
    {
        var capture = new WindowsDualAudioCapture();

        capture.Stop();
        capture.Dispose();
        capture.Dispose();
        capture.Stop();

        Assert.Equal(0, capture.RemoteFilledFrames);
    }

    [Fact]
    public void WasapiMicCaptureDisposeIsIdempotent()
    {
        using var mic = new WasapiMicCapture(_ => { }, new AudioClock());

        mic.Dispose();
        mic.Dispose();
    }
}
