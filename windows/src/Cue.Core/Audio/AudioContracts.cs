// Ported from macos/Sources/CueCore/Audio/DualAudioCaptureManager.swift @ upstream 3c93cab
// Windows: Swift exchanges AsyncStream<AVAudioPCMBuffer>; Windows has no such type, so Core defines small
// platform-neutral contracts (plan 015) that Cue.Platform.Windows implements and tests can fake.

using System.Diagnostics.CodeAnalysis;
using System.Threading.Channels;

namespace Cue.Core.Audio;

/// <summary>
/// One block of mono float32 PCM. <see cref="SampleRate"/> may change between frames of the same stream
/// (for example after a microphone re-open on a different device). <see cref="CapturedAt"/> is the capture
/// time of the first sample, derived from the device clock where the platform exposes one.
/// </summary>
public readonly record struct AudioFrame(ReadOnlyMemory<float> Samples, int SampleRate, DateTimeOffset CapturedAt)
{
    /// <summary>Duration of this frame in seconds.</summary>
    public double DurationSeconds => SampleRate > 0 ? (double)Samples.Length / SampleRate : 0;
}

/// <summary>Mic ("You") and remote ("Remote") streams; a channel that was not requested is null.</summary>
public sealed record DualAudioStreams(ChannelReader<AudioFrame>? Mic, ChannelReader<AudioFrame>? Remote);

/// <summary>Dual-channel capture: local microphone plus all system output except Cue's own process tree.</summary>
public interface IDualAudioCapture
{
    /// <summary>Starts capture. Throws <see cref="AudioCaptureException"/> when a requested channel cannot start.</summary>
    Task<DualAudioStreams> StartAsync(
        bool captureMic = true,
        bool captureSystemAudio = true,
        Action<float>? onMicLevel = null,
        Action<float>? onRemoteLevel = null,
        Action<bool>? onRemoteSilentWarning = null,
        Action? onAudioRouteOrConfigChanged = null,
        CancellationToken ct = default);

    /// <summary>Stops capture and completes both readers. Safe to call repeatedly.</summary>
    [SuppressMessage("Naming", "CA1716", Justification = "Name kept 1:1 with Swift stop(); VB interop is not a goal.")]
    void Stop();
}

/// <summary>Tracks the default output route (headphones vs loudspeakers) for echo cancellation decisions.</summary>
public interface IAudioOutputRouteMonitor
{
    AudioOutputRouteInfo Current { get; }

    void Start(Action<AudioOutputRouteInfo>? onChange);

    [SuppressMessage("Naming", "CA1716", Justification = "Name kept 1:1 with Swift stop(); VB interop is not a goal.")]
    void Stop();
}

/// <summary>Why a capture channel could not start (mirrors the Swift start throwing).</summary>
public enum AudioCaptureReadiness
{
    Ready,
    MicPrivacyDenied,
    NoMicrophone,
    AudioServiceNotRunning,
    UnsupportedOs,
    // Windows: any other failure (activation gave up, unexpected HRESULT).
    Failed,
}

/// <summary>Thrown from <see cref="IDualAudioCapture.StartAsync"/> when a requested channel cannot start.</summary>
public sealed class AudioCaptureException : Exception
{
    public AudioCaptureException()
        : this(AudioCaptureReadiness.Failed, "Audio capture failed.")
    {
    }

    public AudioCaptureException(string message)
        : this(AudioCaptureReadiness.Failed, message)
    {
    }

    public AudioCaptureException(string message, Exception innerException)
        : this(AudioCaptureReadiness.Failed, message, innerException)
    {
    }

    public AudioCaptureException(AudioCaptureReadiness readiness, string message, Exception? innerException = null)
        : base(message, innerException)
    {
        Readiness = readiness;
    }

    public AudioCaptureReadiness Readiness { get; }
}

/// <summary>Factory for the bounded audio channels every capture implementation uses.</summary>
public static class AudioFrameChannel
{
    /// <summary>Capacity mirrors the bounded Swift streams; the oldest frame is dropped when the reader lags.</summary>
    public const int Capacity = 200;

    public static Channel<AudioFrame> CreateBounded() =>
        Channel.CreateBounded<AudioFrame>(new BoundedChannelOptions(Capacity)
        {
            FullMode = BoundedChannelFullMode.DropOldest,
            SingleWriter = true,
            SingleReader = true,
        });
}
