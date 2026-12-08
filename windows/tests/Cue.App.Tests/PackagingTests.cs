// Windows-only (plan 024): the installed layout and names that the release workflow relies on.

using System.IO;
using System.IO.Enumeration;
using Cue.App.About;
using Cue.App.Updates;

namespace Cue.App.Tests;

public sealed class PackagingTests
{
    [Fact]
    public void LicenseAndNoticesShipBesideTheApp()
    {
        var text = AboutWindow.LicenseText(AppContext.BaseDirectory);

        Assert.Contains("MIT License", text);
        Assert.Contains("# Third-party notices", text);
        Assert.DoesNotContain("missing from this installation", text);
    }

    [Theory]
    [InlineData("CueWindows-1.2.0-win-x64-full.nupkg", true)]
    [InlineData("CueWindows-1.2.0-win-arm64-full.nupkg", false)]
    [InlineData("CueWindows-1.2.0-win-x64-delta.nupkg", false)]
    [InlineData("Cue-1.2.0-win-x64-Setup.exe", false)]
    public void UpdatePatternSelectsOnlyTheFullPackageForThisArchitecture(string asset, bool selected) =>
        Assert.Equal(selected, FileSystemName.MatchesSimpleExpression(UpdateIdentity.AssetPattern("win-x64"), asset, ignoreCase: true));

    [Fact]
    public void InstallFolderNeverCollidesWithTheDataFolder()
    {
        // Logs and models live in %LOCALAPPDATA%\Cue; the installer removes %LOCALAPPDATA%\<package id>.
        Assert.False(string.Equals("Cue", UpdateIdentity.PackageId, StringComparison.OrdinalIgnoreCase));
        var workflow = Path.Combine(RepositoryRoot(), ".github", "workflows", "windows-release.yml");
        Assert.Contains($"--packId {UpdateIdentity.PackageId}", File.ReadAllText(workflow));
    }

    private static string RepositoryRoot()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "LICENSE")))
        {
            directory = directory.Parent;
        }
        return directory?.FullName ?? throw new InvalidOperationException("Repository root not found.");
    }
}
