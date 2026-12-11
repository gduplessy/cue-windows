using System.IO;
using System.IO.Compression;
using System.Net;
using System.Net.Http;
using System.Text;
using Cue.App.Updates;
using Cue.Core.Updates;
using Cue.Platform.Windows.Updates;

namespace Cue.App.Tests;

public sealed class UpdateViewModelTests : IDisposable
{
    private static readonly SignerPin TestPin = new("CN=Cue Test", ["0123456789ABCDEF"]);

    private readonly string _root = Directory.CreateTempSubdirectory("cue-updates-").FullName;

    public void Dispose()
    {
        try
        {
            Directory.Delete(_root, recursive: true);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
        }
    }

    [Fact]
    public void UnavailableReasonExplainsUninstalledAndUnpinnedBuilds()
    {
        var uninstalled = new VelopackUpdateInstaller(
            () => false, () => { }, TestPin, () => false, (_, _) => { }, () => _root, _ => { });
        Assert.Contains("setup program", uninstalled.UnavailableReason, StringComparison.OrdinalIgnoreCase);

        var unpinned = new VelopackUpdateInstaller(
            () => false, () => { }, pin: null, () => true, (_, _) => { }, () => _root, _ => { });
        Assert.Contains("verify who signed", unpinned.UnavailableReason, StringComparison.OrdinalIgnoreCase);

        var ready = new VelopackUpdateInstaller(
            () => false, () => { }, TestPin, () => true, (_, _) => { }, () => _root, _ => { });
        Assert.Null(ready.UnavailableReason);
    }

    [Fact]
    public async Task InstallRejectsWhenBusyBeforeVerificationWithoutStaging()
    {
        var packagesDir = Path.Combine(_root, "packages-busy-before");
        var packagePath = CreateNupkg(UpdateIdentity.PackageId, "1.2.0");
        var verified = false;
        var installer = new VelopackUpdateInstaller(
            isBusy: () => true,
            exit: () => { },
            pin: TestPin,
            isInstalled: () => true,
            verify: (_, _) => verified = true,
            packagesDir: () => packagesDir,
            apply: _ => { });

        await Assert.ThrowsAsync<ReleaseUpdaterError.InstallFailed>(
            () => installer.InstallAsync(packagePath, Release("1.2.0", packagePath), CancellationToken.None));

        Assert.False(verified);
        Assert.False(Directory.Exists(packagesDir));
    }

    [Fact]
    public async Task InstallDeletesStagedPackageWhenBusyAfterVerification()
    {
        var packagesDir = Path.Combine(_root, "packages-busy-after");
        var packagePath = CreateNupkg(UpdateIdentity.PackageId, "1.2.0");
        var busy = false;
        var applied = false;
        var exited = false;
        var installer = new VelopackUpdateInstaller(
            isBusy: () => busy,
            exit: () => exited = true,
            pin: TestPin,
            isInstalled: () => true,
            verify: (_, _) => busy = true,
            packagesDir: () => packagesDir,
            apply: _ => applied = true);

        await Assert.ThrowsAsync<ReleaseUpdaterError.InstallFailed>(
            () => installer.InstallAsync(packagePath, Release("1.2.0", packagePath), CancellationToken.None));

        Assert.False(applied);
        Assert.False(exited);
        Assert.False(File.Exists(Path.Combine(packagesDir, Path.GetFileName(packagePath))));
    }

    [Fact]
    public async Task InstallDeletesStagedPackageOnPackageIdMismatch()
    {
        var packagesDir = Path.Combine(_root, "packages-mismatch");
        var packagePath = CreateNupkg("OtherApp", "1.2.0");
        var applied = false;
        var installer = new VelopackUpdateInstaller(
            isBusy: () => false,
            exit: () => { },
            pin: TestPin,
            isInstalled: () => true,
            verify: (_, _) => { },
            packagesDir: () => packagesDir,
            apply: _ => applied = true);

        var error = await Assert.ThrowsAsync<ReleaseUpdaterError.InstallFailed>(
            () => installer.InstallAsync(packagePath, Release("1.2.0", packagePath), CancellationToken.None));

        Assert.Contains("OtherApp", error.Message, StringComparison.Ordinal);
        Assert.False(applied);
        Assert.False(File.Exists(Path.Combine(packagesDir, Path.GetFileName(packagePath))));
    }

    [Fact]
    public async Task InstallStagesAppliesAndExitsWhenIdleAndValid()
    {
        var packagesDir = Path.Combine(_root, "packages-valid");
        var packagePath = CreateNupkg(UpdateIdentity.PackageId, "1.2.0");
        string? appliedId = null;
        var exited = false;
        var installer = new VelopackUpdateInstaller(
            isBusy: () => false,
            exit: () => exited = true,
            pin: TestPin,
            isInstalled: () => true,
            verify: (_, _) => { },
            packagesDir: () => packagesDir,
            apply: asset => appliedId = asset.PackageId);

        await installer.InstallAsync(packagePath, Release("1.2.0", packagePath), CancellationToken.None);

        Assert.Equal(UpdateIdentity.PackageId, appliedId);
        Assert.True(exited);
        Assert.True(File.Exists(Path.Combine(packagesDir, Path.GetFileName(packagePath))));
    }

    [Fact]
    public async Task CheckInBackgroundSkipsWhenDisabledOrDisposedOrSupersededByManualCheck()
    {
        using var handler = new ReleaseHttpHandler();
        using var updater = new ReleaseUpdater("1.0.0", UpdateIdentity.AssetPattern("win-x64"), handler: handler);
        using var viewModel = new UpdateViewModel(updater);
        var announced = new List<string>();

        // Disabled returns immediately without issuing any network call.
        await viewModel.CheckInBackgroundAsync(() => false, announced.Add);
        Assert.Equal(0, handler.RequestCount);
        Assert.Empty(announced);

        // Starting background check while manual check transitions state out of Idle prevents a second check.
        var background = viewModel.CheckInBackgroundAsync(() => true, announced.Add);
        await viewModel.CheckNowCommand.ExecuteAsync(null);
        Assert.Equal(1, handler.RequestCount);
        Assert.IsType<UpdateState.UpToDate>(updater.State);

        await background;
        Assert.Equal(1, handler.RequestCount);
        Assert.IsType<UpdateState.UpToDate>(updater.State);
        Assert.Empty(announced);
    }

    private string CreateNupkg(string packageId, string version)
    {
        var path = Path.Combine(_root, $"{packageId}-{version}-full.nupkg");
        using var archive = ZipFile.Open(path, ZipArchiveMode.Create);
        var nuspec = archive.CreateEntry($"{packageId}.nuspec");
        using (var writer = new StreamWriter(nuspec.Open(), Encoding.UTF8))
        {
            writer.Write(
                $"""
                <?xml version="1.0" encoding="utf-8"?>
                <package xmlns="http://schemas.microsoft.com/packaging/2010/07/nuspec.xsd">
                  <metadata>
                    <id>{packageId}</id>
                    <version>{version}</version>
                    <title>{packageId}</title>
                    <authors>Cue Contributors</authors>
                    <description>Cue test package</description>
                  </metadata>
                </package>
                """);
        }
        var payload = archive.CreateEntry("lib/app/placeholder.txt");
        using (var writer = new StreamWriter(payload.Open(), Encoding.UTF8))
        {
            writer.Write("ok");
        }
        return path;
    }

    private static GitHubReleaseInfo Release(string version, string packagePath) => new(
        TagName: $"win-v{version}",
        Version: SemanticVersion.From(version)!,
        Title: $"Cue v{version}",
        ReleaseNotes: "Notes",
        HtmlURL: new Uri("https://github.com/gduplessy/cue-windows/releases/tag/win-v" + version),
        ZipAssetURL: new Uri("https://github.com/gduplessy/cue-windows/releases/download/win-v" + version + "/" + Path.GetFileName(packagePath)),
        ZipAssetName: Path.GetFileName(packagePath));

    private sealed class ReleaseHttpHandler : HttpMessageHandler
    {
        private int _requestCount;

        public int RequestCount => Volatile.Read(ref _requestCount);

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref _requestCount);
            const string Json = """
                {
                  "tag_name": "win-v1.0.0",
                  "name": "Cue v1.0.0",
                  "html_url": "https://github.com/gduplessy/cue-windows/releases/tag/win-v1.0.0",
                  "body": "Current",
                  "draft": false,
                  "prerelease": false,
                  "assets": [
                    {
                      "name": "CueWindows-1.0.0-win-x64-full.nupkg",
                      "browser_download_url": "https://github.com/gduplessy/cue-windows/releases/download/win-v1.0.0/CueWindows-1.0.0-win-x64-full.nupkg"
                    }
                  ]
                }
                """;
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(Json, Encoding.UTF8, "application/json"),
            });
        }
    }
}
