// Ported from macos/Sources/CueCore/Audio/AudioProcessInspector.swift @ upstream 3c93cab
// Windows: only the value types and the seam live in Core. The live inspector (WASAPI audio sessions) is
// Cue.Platform.Windows.Detection.WindowsAudioProcessInspector.

namespace Cue.Core.Audio;

/// <summary>Snapshot of one process's audio input/output activity.</summary>
/// <param name="Pid">Process id.</param>
/// <param name="AppId">
/// Swift <c>bundleID</c>: macOS bundle id / Windows lower-cased exe file name, e.g. <c>zoom.exe</c>.
/// </param>
/// <param name="IsRunningInput">The process is recording.</param>
/// <param name="IsRunningOutput">The process is rendering.</param>
public sealed record AudioProcessSnapshot(int Pid, string AppId, bool IsRunningInput, bool IsRunningOutput);

/// <summary>
/// Combined process list and camera snapshot. <c>null</c> distinguishes transient OS errors from true absence
/// (empty list / <c>false</c>). Windows has no camera source, so the live inspector always reports
/// <see cref="CameraHot"/> as <c>null</c>.
/// Windows: record equality compares <see cref="Processes"/> by reference, not element-wise as Swift does.
/// </summary>
public sealed record AudioInspectionSnapshot(IReadOnlyList<AudioProcessSnapshot>? Processes, bool? CameraHot);

/// <summary>Abstraction over OS audio inspection so <see cref="CallDetector"/> can be tested deterministically.</summary>
public interface IAudioProcessInspecting
{
    /// <summary>Never throws for OS errors: those are reported as <c>Processes == null</c>.</summary>
    Task<AudioInspectionSnapshot> CaptureSnapshotAsync();
}
