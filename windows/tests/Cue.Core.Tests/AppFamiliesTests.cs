// Windows: coverage for the AppFamilies table (no Swift counterpart; the table is private in CallDetector.swift).

using Cue.Core.Audio;

namespace Cue.Core.Tests;

public class AppFamiliesTests
{
    private static readonly string[] MacOnlyFamilies = ["com.apple.FaceTime", "co.around.Around", "com.apple.Safari"];

    [Fact(DisplayName = "Every Swift family key exists, in Swift order, with a Windows exe unless macOS-only")]
    public void FamilyKeysMatchSwift()
    {
        var swift = File.ReadAllText(Path.Combine(RepoRoot(), "macos", "Sources", "CueCore", "Audio", "CallDetector.swift"));
        var swiftKeys = System.Text.RegularExpressions.Regex
            .Matches(swift, "AppFamily\\(\\s*id: \"([^\"]+)\"")
            .Select(m => m.Groups[1].Value)
            .ToList();

        Assert.Equal(17, swiftKeys.Count);
        Assert.Equal(swiftKeys, AppFamilies.All.Select(f => f.Id));
        foreach (var family in AppFamilies.All)
        {
            if (MacOnlyFamilies.Contains(family.Id))
            {
                Assert.Null(family.MainAppId);
                Assert.DoesNotContain(family.Prefixes, p => p.EndsWith(".exe", StringComparison.Ordinal));
            }
            else
            {
                Assert.NotNull(family.MainAppId);
                Assert.Contains(family.MainAppId, family.Prefixes);
            }

            Assert.Equal(family.Id, CallDetector.FamilyInfo(family.Id)?.FamilyKey);
        }
    }

    [Theory]
    [InlineData("zoom.exe", "us.zoom.xos", true)]
    [InlineData("cpthost.exe", "us.zoom.xos", true)]
    [InlineData("Zoom.exe", "us.zoom.xos", true)]
    [InlineData("ms-teams.exe", "com.microsoft.teams", true)]
    [InlineData("teams.exe", "com.microsoft.teams", true)]
    [InlineData("ciscocollabhost.exe", "com.cisco.webex", true)]
    [InlineData("whatsapp.root.exe", "net.whatsapp.WhatsApp", false)]
    [InlineData("discordcanary.exe", "com.hnc.Discord", false)]
    [InlineData("chrome.exe", "com.google.Chrome", false)]
    [InlineData("msedge.exe", "com.microsoft.edgemac", false)]
    public void WindowsExeNamesResolveToFamilies(string appId, string familyKey, bool isDedicated)
    {
        var info = CallDetector.FamilyInfo(appId);
        Assert.Equal(familyKey, info?.FamilyKey);
        Assert.Equal(isDedicated, info?.IsDedicated);
    }

    [Theory]
    [InlineData("zoomit.exe")]
    [InlineData("msedgewebview2.exe")]
    [InlineData("opera.exe")]
    public void UnrelatedExeNamesHaveNoFamily(string appId) => Assert.Null(CallDetector.FamilyInfo(appId));

    [Theory]
    [InlineData("textinputhost.exe")]
    [InlineData("voiceaccess.exe")]
    [InlineData("soundrec.exe")]
    [InlineData("wispr flow.exe")]
    [InlineData("obs64.exe")]
    [InlineData("ffmpeg.exe")]
    public void DenylistedUtilitiesAreNeverACall(string appId) =>
        Assert.Null(CallDetector.EvaluateActiveCall([new(10, appId, true, true)], cameraHot: true));

    [Fact(DisplayName = "The Windows main exe is the primary pid even when a helper holds the mic")]
    public void MainExeIsPrimaryPid()
    {
        var call = CallDetector.EvaluateActiveCall(
            [new(11, "cpthost.exe", true, false), new(12, "zoom.exe", false, true)],
            cameraHot: false);

        Assert.Equal(12, call?.Pid);
    }

    [Theory]
    [InlineData("aomhost64.exe")]
    [InlineData("airhost.exe")]
    [InlineData("zoom_launcher.exe")]
    public void ZoomHelperExitIsNotAppQuit(string helper)
    {
        using var detector = new CallDetector(new StubAudioProcessInspector());
        List<string> terminated = [];
        detector.OnTrackedAppTerminated = terminated.Add;
        detector.SetMode(new CallDetectorMode.ActiveMonitoring("us.zoom.xos"));

        detector.HandleApplicationTerminated(helper);

        Assert.Empty(terminated);
    }

    private static string RepoRoot()
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
        {
            if (File.Exists(Path.Combine(dir.FullName, "macos", "Package.swift")))
            {
                return dir.FullName;
            }
        }

        throw new InvalidOperationException("Repository root not found.");
    }
}
