using System.Runtime.InteropServices;
using Cue.Core.Audio;
using Cue.Platform.Windows.Detection;

namespace Cue.Platform.Tests.Detection;

public class AudioSessionSnapshotMapperTests
{
    private static AudioSessionRow Row(int pid, string exe, bool capture, bool active, string? host = null, bool system = false) =>
        new(pid, exe, host, capture, active, system);

    [Fact]
    public void DropsSystemSoundsPidZeroExcludedPidAndUnknownExe()
    {
        var snapshots = AudioSessionSnapshotMapper.Map(
            [
                Row(0, "system.exe", capture: false, active: true),
                Row(5, "svchost.exe", capture: false, active: true, system: true),
                Row(42, "cue.exe", capture: true, active: true),
                Row(43, "", capture: true, active: true),
                Row(7, "zoom.exe", capture: true, active: true),
            ],
            excludedPid: 42);

        Assert.Equal([new AudioProcessSnapshot(7, "zoom.exe", true, false)], snapshots);
    }

    [Fact]
    public void InactiveSessionsKeepThePidButSetNoFlags()
    {
        var snapshots = AudioSessionSnapshotMapper.Map(
            [Row(8, "Slack.exe", capture: true, active: false), Row(8, "Slack.exe", capture: false, active: true)],
            excludedPid: null);

        Assert.Equal([new AudioProcessSnapshot(8, "slack.exe", false, true)], snapshots);
    }

    [Fact]
    public void MergesRenderAndCaptureSessionsAcrossEndpoints()
    {
        var snapshots = AudioSessionSnapshotMapper.Map(
            [
                Row(9, "chrome.exe", capture: false, active: true),
                Row(9, "chrome.exe", capture: true, active: true),
                Row(9, "chrome.exe", capture: true, active: false),
            ],
            excludedPid: null);

        Assert.Equal([new AudioProcessSnapshot(9, "chrome.exe", true, true)], snapshots);
    }

    [Fact]
    public void WebViewSessionsAreAttributedToTheResolvedHost()
    {
        var snapshots = AudioSessionSnapshotMapper.Map(
            [
                Row(10, "msedgewebview2.exe", capture: true, active: true, host: "ms-teams.exe"),
                Row(11, "msedgewebview2.exe", capture: true, active: true),
            ],
            excludedPid: null);

        Assert.Equal("ms-teams.exe", snapshots[0].AppId);
        Assert.Equal("msedgewebview2.exe", snapshots[1].AppId);
    }

    [Fact]
    public void EnumerationFailureYieldsNullProcesses()
    {
        Exception? seen = null;

        var snapshot = AudioSessionSnapshotMapper.Capture(
            () => throw Marshal.GetExceptionForHR(unchecked((int)0x88890004))!, // AUDCLNT_E_DEVICE_INVALIDATED
            excludedPid: null,
            ex => seen = ex);

        Assert.Null(snapshot.Processes);
        Assert.Null(snapshot.CameraHot);
        Assert.IsType<COMException>(seen);
    }

    [Fact]
    public void CameraIsAlwaysUnknown()
    {
        var snapshot = AudioSessionSnapshotMapper.Capture(() => [], excludedPid: null);

        Assert.Empty(snapshot.Processes!);
        Assert.Null(snapshot.CameraHot);
    }
}
