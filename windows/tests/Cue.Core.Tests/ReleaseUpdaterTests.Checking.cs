// Ported from macos/Tests/CueCoreTests/ReleaseUpdaterTests.swift @ upstream 3c93cab (lines 395 and 439), plan 024.
// The Swift dataFetcher seam is an HttpMessageHandler here; the download tests are Windows additions.

using System.Net;
using System.Text;
using Cue.Core.Updates;

namespace Cue.Core.Tests;

public partial class ReleaseUpdaterTests
{
    private const string Endpoint = "https://api.github.com/repos/gduplessy/cue-windows/releases/latest";
    private const string Pattern = "CueWindows-*-win-x64-full.nupkg";
    private const string Package = "CueWindows-1.2.0-win-x64-full.nupkg";
    private const string Download = "https://github.com/gduplessy/cue-windows/releases/download/win-v1.2.0/";

    private const string ReleaseJSON = $$"""
    {
      "tag_name": "win-v1.2.0",
      "name": "Cue v1.2.0",
      "body": "Bug fixes and improvements.",
      "html_url": "https://github.com/gduplessy/cue-windows/releases/tag/win-v1.2.0",
      "draft": false,
      "prerelease": false,
      "assets": [
        { "name": "{{Package}}", "browser_download_url": "{{Download}}{{Package}}" },
        { "name": "SHA256SUMS.txt", "browser_download_url": "{{Download}}SHA256SUMS.txt" }
      ]
    }
    """;

    [Fact(DisplayName = "checkForUpdates handles 404 and offline errors quietly in background and visibly when user-initiated")]
    public async Task CheckForUpdatesErrorHandling()
    {
        using var updater404 = Updater("1.0.0", request =>
        {
            Assert.Equal(Endpoint, request.RequestUri?.AbsoluteUri);
            Assert.Equal("application/vnd.github+json", request.Headers.Accept.ToString());
            Assert.Equal("Cue/1.0.0", request.Headers.UserAgent.ToString());
            return new HttpResponseMessage(HttpStatusCode.NotFound);
        });

        await updater404.CheckForUpdatesAsync(userInitiated: false);
        Assert.Equal(new UpdateState.Idle(), updater404.State);

        await updater404.CheckForUpdatesAsync(userInitiated: true);
        Assert.Equal(new UpdateState.Failed("No published releases found yet."), updater404.State);

        using var offline = Updater("1.0.0", _ => throw new HttpRequestException(HttpRequestError.NameResolutionError));

        await offline.CheckForUpdatesAsync(userInitiated: false);
        Assert.Equal(new UpdateState.Idle(), offline.State);

        await offline.CheckForUpdatesAsync(userInitiated: true);
        var failed = Assert.IsType<UpdateState.Failed>(offline.State);
        Assert.Contains("offline", failed.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact(DisplayName = "checkForUpdates detects newer releases and reports up-to-date when on current version")]
    public async Task CheckForUpdatesVersionComparison()
    {
        using var older = Updater("1.0.0", _ => Ok(ReleaseJSON));
        await older.CheckForUpdatesAsync(userInitiated: false);
        var available = Assert.IsType<UpdateState.Available>(older.State);
        Assert.Equal(new SemanticVersion(major: 1, minor: 2, patch: 0), available.Release.Version);
        Assert.Equal(available.Release, older.AvailableRelease);
        Assert.Equal(Package, available.Release.ZipAssetName);

        using var current = Updater("1.2.0", _ => Ok(ReleaseJSON));
        await current.CheckForUpdatesAsync(userInitiated: true);
        Assert.Equal(new UpdateState.UpToDate("1.2.0"), current.State);
        Assert.Null(current.AvailableRelease);
    }

    [Theory]
    [InlineData("https://evil.example/releases/latest")]
    [InlineData("http://api.github.com/repos/gduplessy/cue-windows/releases/latest")]
    public async Task CheckRefusesRedirectsOffGitHubWithoutRequestingThem(string target)
    {
        var requested = new List<string>();
        using var updater = Updater("1.0.0", request =>
        {
            requested.Add(request.RequestUri!.AbsoluteUri);
            return Redirect(target);
        });

        await updater.CheckForUpdatesAsync(userInitiated: true);

        Assert.StartsWith("Blocked untrusted download URL", Assert.IsType<UpdateState.Failed>(updater.State).Message);
        Assert.Equal([Endpoint], requested);
    }

    [Fact]
    public async Task DownloadFollowsTrustedRedirectsAndInstallsTheVerifiedPackage()
    {
        var payload = Encoding.UTF8.GetBytes("package bytes");
        var installer = new FakeInstaller();
        using var updater = Updater("1.0.0", Releases(payload, Hash(payload)), installer);
        await updater.CheckForUpdatesAsync(userInitiated: true);

        await updater.DownloadAndInstallAsync(updater.AvailableRelease!);

        Assert.Equal(new UpdateState.Installing(), updater.State);
        Assert.Equal(payload, installer.Received);
        Assert.False(File.Exists(installer.Path), "staging must be removed");
    }

    [Fact]
    public async Task ChecksumMismatchNeverReachesTheInstaller()
    {
        var installer = new FakeInstaller();
        using var updater = Updater("1.0.0", Releases("tampered"u8.ToArray(), new string('a', 64)), installer);
        await updater.CheckForUpdatesAsync(userInitiated: true);

        await updater.DownloadAndInstallAsync(updater.AvailableRelease!);

        Assert.Equal(
            new UpdateState.Failed("Downloaded archive failed SHA-256 checksum verification."), updater.State);
        Assert.Null(installer.Received);
    }

    [Fact]
    public async Task ReleaseWithoutChecksumsIsNotDownloaded()
    {
        var installer = new FakeInstaller();
        using var updater = Updater("1.0.0", _ => Ok(ReleaseJSON), installer);
        await updater.CheckForUpdatesAsync(userInitiated: true);

        await updater.DownloadAndInstallAsync(updater.AvailableRelease! with { ChecksumAssetURL = null });

        Assert.Contains("SHA256SUMS.txt", Assert.IsType<UpdateState.Failed>(updater.State).Message);
        Assert.Null(installer.Received);
    }

    private static ReleaseUpdater Updater(
        string version,
        Func<HttpRequestMessage, HttpResponseMessage> respond,
        IUpdateInstaller? installer = null) =>
        new(version, Pattern, installer, new FakeHandler(respond));

    private static Func<HttpRequestMessage, HttpResponseMessage> Releases(byte[] payload, string hash) => request =>
        request.RequestUri!.AbsoluteUri switch
        {
            Endpoint => Ok(ReleaseJSON),
            Download + "SHA256SUMS.txt" => Ok($"{hash}  {Package}\n"),
            Download + Package => Redirect("https://release-assets.githubusercontent.com/asset/1"),
            "https://release-assets.githubusercontent.com/asset/1" =>
                new HttpResponseMessage { Content = new ByteArrayContent(payload) },
            _ => new HttpResponseMessage(HttpStatusCode.NotFound),
        };

    private static string Hash(byte[] payload) => Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(payload));

    private static HttpResponseMessage Ok(string body) => new() { Content = new StringContent(body) };

    private static HttpResponseMessage Redirect(string location) =>
        new(HttpStatusCode.Redirect) { Headers = { Location = new Uri(location) } };

    private sealed class FakeHandler(Func<HttpRequestMessage, HttpResponseMessage> respond) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(respond(request));
    }

    private sealed class FakeInstaller : IUpdateInstaller
    {
        public string? Path { get; private set; }

        public byte[]? Received { get; private set; }

        public string? UnavailableReason => null;

        public Task InstallAsync(string packagePath, GitHubReleaseInfo release, CancellationToken cancellationToken)
        {
            Path = packagePath;
            Received = File.ReadAllBytes(packagePath);
            return Task.CompletedTask;
        }
    }
}
