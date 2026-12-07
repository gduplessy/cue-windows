// Windows: pure mapping from WASAPI audio-session rows onto Core's AudioInspectionSnapshot (spike 006 rules).

using Cue.Core.Audio;

namespace Cue.Platform.Windows.Detection;

/// <summary>One audio session on one active endpoint.</summary>
/// <param name="ExeName">Exe file name of the owning process; empty when it could not be resolved.</param>
/// <param name="HostExeName">For WebView2, the nearest non-WebView2 ancestor's exe name; otherwise <c>null</c>.</param>
/// <param name="IsCapture">Capture endpoint (otherwise render).</param>
/// <param name="IsActive">Session state is <c>Active</c>. Presence alone means nothing: sessions linger.</param>
internal sealed record AudioSessionRow(
    int Pid,
    string ExeName,
    string? HostExeName,
    bool IsCapture,
    bool IsActive,
    bool IsSystemSounds);

internal static class AudioSessionSnapshotMapper
{
    /// <summary>
    /// Runs <paramref name="enumerate"/> and maps its rows. Any failure yields <c>Processes == null</c> (the
    /// transient-error path). <c>CameraHot</c> is always <c>null</c>: Windows has no camera source.
    /// </summary>
    public static AudioInspectionSnapshot Capture(
        Func<IReadOnlyList<AudioSessionRow>> enumerate,
        int? excludedPid,
        Action<Exception>? onError = null)
    {
        try
        {
            return new AudioInspectionSnapshot(Map(enumerate(), excludedPid), CameraHot: null);
        }
        catch (Exception ex)
        {
            onError?.Invoke(ex);
            return new AudioInspectionSnapshot(Processes: null, CameraHot: null);
        }
    }

    /// <summary>One snapshot per pid, in first-seen order.</summary>
    public static IReadOnlyList<AudioProcessSnapshot> Map(IReadOnlyList<AudioSessionRow> rows, int? excludedPid)
    {
        var order = new List<int>();
        var byPid = new Dictionary<int, AudioProcessSnapshot>();
        foreach (var row in rows)
        {
            if (row.Pid <= 0 || row.IsSystemSounds || row.Pid == excludedPid || row.ExeName.Length == 0)
            {
                continue;
            }

            var exe = row.ExeName.ToLowerInvariant();
            var appId = exe == ProcessAncestry.WebViewExe && !string.IsNullOrEmpty(row.HostExeName)
                ? row.HostExeName.ToLowerInvariant()
                : exe;

            if (!byPid.TryGetValue(row.Pid, out var snapshot))
            {
                snapshot = new AudioProcessSnapshot(row.Pid, appId, IsRunningInput: false, IsRunningOutput: false);
                order.Add(row.Pid);
            }

            byPid[row.Pid] = snapshot with
            {
                IsRunningInput = snapshot.IsRunningInput || (row.IsCapture && row.IsActive),
                IsRunningOutput = snapshot.IsRunningOutput || (!row.IsCapture && row.IsActive),
            };
        }

        return order.ConvertAll(pid => byPid[pid]);
    }
}
