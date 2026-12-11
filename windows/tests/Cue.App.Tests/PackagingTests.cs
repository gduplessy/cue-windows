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
        Assert.Contains("Copyright (c) 2011 Google Inc. All rights reserved.", text);
        Assert.Contains("HarfBuzz is licensed under the so-called \"Old MIT\" license.", text);
        Assert.Contains("Copyright (c) 2002-2006 Marcus Geelnard", text);
        Assert.DoesNotContain("(plan 024)", text);
        Assert.DoesNotContain("System.CodeDom", text);
    }

    [Fact]
    public void ReleaseWorkflowUsesLeastPrivilegeAndVerifiesBothArchitecturePackages()
    {
        var workflowPath = Path.Combine(RepositoryRoot(), ".github", "workflows", "windows-release.yml");
        var workflow = File.ReadAllText(workflowPath).Replace("\r\n", "\n", StringComparison.Ordinal);

        Assert.Contains("\npermissions:\n  contents: read\n", workflow);
        Assert.Contains("@($packages).Count -eq 2", workflow);
        Assert.Contains("win-x64", workflow);
        Assert.Contains("win-arm64", workflow);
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
