// Ported from macos/Sources/CueCore/Updates/ReleaseUpdater.swift @ upstream 3c93cab (checking, download, state).
// Windows: the repository is the port's own, every redirect is followed by hand and re-validated, SHA256SUMS.txt is
// mandatory, and installing (signer pinning, Velopack) is behind IUpdateInstaller.

using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using CommunityToolkit.Mvvm.ComponentModel;
using Cue.Core.Logging;

namespace Cue.Core.Updates;

/// <summary>Verifies the downloaded package's signer and applies it. Throws <see cref="ReleaseUpdaterError"/>.</summary>
public interface IUpdateInstaller
{
    /// <summary>Null when this copy of Cue can install updates itself; otherwise why it cannot.</summary>
    string? UnavailableReason { get; }

    /// <summary>
    /// <paramref name="packagePath"/> has passed the checksum and is deleted when this returns, so the installer
    /// must copy what it keeps.
    /// </summary>
    Task InstallAsync(string packagePath, GitHubReleaseInfo release, CancellationToken cancellationToken);
}

/// <summary>GitHub Releases updater. Use from one thread (the UI thread): state changes are raised on it.</summary>
public sealed partial class ReleaseUpdater : ObservableObject, IDisposable
{
    public const string DefaultRepository = "gduplessy/cue-windows";

    private const int MaxRedirects = 5;
    private const int MaxMetadataBytes = 4 * 1024 * 1024;
    private const long MaxPackageBytes = 2L * 1024 * 1024 * 1024;

    private readonly Uri _endpoint;
    private readonly string _assetPattern;
    private readonly HttpClient _http;
    private readonly IUpdateInstaller? _installer;
    private readonly CueLogger? _log;

    /// <param name="currentVersion">The running version; empty means 0.0.0.</param>
    /// <param name="assetPattern">Wildcard naming this architecture's update package.</param>
    /// <param name="handler">Tests only. It must not follow redirects itself.</param>
    public ReleaseUpdater(
        string currentVersion,
        string assetPattern,
        IUpdateInstaller? installer = null,
        HttpMessageHandler? handler = null,
        CueLogger? log = null)
    {
        ArgumentNullException.ThrowIfNull(currentVersion);
        ArgumentException.ThrowIfNullOrEmpty(assetPattern);
        CurrentVersion = currentVersion.Trim().Length == 0 ? "0.0.0" : currentVersion.Trim();
        _assetPattern = assetPattern;
        _installer = installer;
        _log = log;
        _endpoint = new Uri($"https://api.github.com/repos/{DefaultRepository}/releases/latest");
        _http = new HttpClient(handler ?? new SocketsHttpHandler { AllowAutoRedirect = false, UseCookies = false })
        {
            // Each request carries its own deadline: a package download outlasts any sensible global one.
            Timeout = Timeout.InfiniteTimeSpan,
        };
    }

    public string CurrentVersion { get; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(AvailableRelease), nameof(IsBusy))]
    public partial UpdateState State { get; private set; } = new UpdateState.Idle();

    [ObservableProperty]
    public partial DateTimeOffset? LastCheckedAt { get; private set; }

    public GitHubReleaseInfo? AvailableRelease => (State as UpdateState.Available)?.Release;

    public bool IsBusy => State is UpdateState.Checking or UpdateState.Downloading or UpdateState.Installing;

    public string? InstallUnavailableReason => _installer is null ? "This copy of Cue cannot install updates." : _installer.UnavailableReason;

    /// <summary>When not user-initiated, 404s and network errors fall back to idle without a message.</summary>
    public async Task CheckForUpdatesAsync(bool userInitiated, CancellationToken cancellationToken = default)
    {
        if (IsBusy)
        {
            return;
        }
        State = new UpdateState.Checking();
        try
        {
            using var deadline = Deadline(TimeSpan.FromSeconds(15), cancellationToken);
            using var response = await SendAsync(_endpoint, allowApiHost: true, api: true, deadline.Token);
            var status = (int)response.StatusCode;
            if (response.StatusCode == HttpStatusCode.NotFound)
            {
                LastCheckedAt = DateTimeOffset.Now;
                Quiet(userInitiated, new UpdateState.Failed(new ReleaseUpdaterError.NoPublishedRelease().Message));
                return;
            }
            if (status is 403 or 429)
            {
                Quiet(userInitiated, new UpdateState.Failed("GitHub API rate limit reached. Try again later."));
                return;
            }
            if (!response.IsSuccessStatusCode)
            {
                throw new ReleaseUpdaterError.InvalidResponse(status);
            }

            var data = await ReadBoundedAsync(response, deadline.Token);
            GitHubReleaseInfo release;
            try
            {
                release = ParseRelease(data, _assetPattern);
            }
            catch (ReleaseUpdaterError.DraftOrPrereleaseIgnored)
            {
                LastCheckedAt = DateTimeOffset.Now;
                Quiet(userInitiated, new UpdateState.UpToDate(CurrentVersion));
                return;
            }

            LastCheckedAt = DateTimeOffset.Now;
            var current = SemanticVersion.From(CurrentVersion) ?? new SemanticVersion(0, 0, 0);
            if (release.Version > current)
            {
                _log?.Info("updater", $"Update available: v{release.Version} (current v{CurrentVersion})");
                State = new UpdateState.Available(release);
            }
            else
            {
                _log?.Info("updater", $"Cue is up to date (current v{CurrentVersion}, latest v{release.Version})");
                Quiet(userInitiated, new UpdateState.UpToDate(CurrentVersion));
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            State = new UpdateState.Idle();
        }
#pragma warning disable CA1031 // Every failure becomes a state; upstream catches all here too.
        catch (Exception error)
#pragma warning restore CA1031
        {
            _log?.Warn("updater", $"Update check failed: {error.Message}");
            Quiet(userInitiated, new UpdateState.Failed(FriendlyMessage(error)));
        }
    }

    /// <summary>Downloads the package, verifies its SHA-256, then hands it to the installer.</summary>
    public async Task DownloadAndInstallAsync(GitHubReleaseInfo release, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(release);
        if (IsBusy)
        {
            return;
        }
        if (InstallUnavailableReason is { } reason)
        {
            State = new UpdateState.Failed(reason);
            return;
        }

        var staging = (string?)null;
        try
        {
            // Both URLs are checked before any request goes out.
            RequireTrusted(release.ZipAssetURL);
            var checksumURL = release.ChecksumAssetURL
                ?? throw new ReleaseUpdaterError.ChecksumEntryMissing(release.ZipAssetName);
            RequireTrusted(checksumURL);

            State = new UpdateState.Downloading(0);
            staging = Directory.CreateTempSubdirectory("CueUpdate-").FullName;
            var name = Path.GetFileName(release.ZipAssetName);
            if (name.Length == 0 || name != release.ZipAssetName)
            {
                throw new ReleaseUpdaterError.InstallFailed("The release asset has an unsafe file name.");
            }
            var package = Path.Combine(staging, name);

            var expected = await ExpectedHashAsync(checksumURL, name, cancellationToken);
            var progress = new Progress<double>(value =>
            {
                // Progress is posted, so a late report must not undo a later state.
                if (State is UpdateState.Downloading downloading && value > downloading.Progress)
                {
                    State = new UpdateState.Downloading(value);
                }
            });
            await DownloadAsync(release.ZipAssetURL, package, progress, cancellationToken);

            State = new UpdateState.Installing();
            var actual = await Task.Run(() => Sha256Hex(package), cancellationToken);
            if (!string.Equals(actual, expected, StringComparison.OrdinalIgnoreCase))
            {
                _log?.Error("updater", $"SHA-256 mismatch for {name}: expected {expected}, got {actual}");
                throw new ReleaseUpdaterError.ChecksumMismatch(expected, actual);
            }

            await _installer!.InstallAsync(package, release, cancellationToken);
            _log?.Info("updater", $"Verified Cue v{release.Version}; it installs when Cue exits");
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            State = new UpdateState.Available(release);
        }
#pragma warning disable CA1031 // Shown in Settings.
        catch (Exception error)
#pragma warning restore CA1031
        {
            _log?.Error("updater", $"Update install failed: {error.Message}");
            State = new UpdateState.Failed(FriendlyMessage(error));
        }
        finally
        {
            if (staging is not null)
            {
                TryDelete(staging);
            }
        }
    }

    public void Dispose() => _http.Dispose();

    private static CancellationTokenSource Deadline(TimeSpan timeout, CancellationToken cancellationToken)
    {
        var source = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        source.CancelAfter(timeout);
        return source;
    }

    private static void RequireTrusted(Uri url)
    {
        if (!IsTrustedDownloadURL(url))
        {
            throw new ReleaseUpdaterError.UntrustedDownloadURL(url.OriginalString);
        }
    }

    private static bool IsGitHubApiURL(Uri url) =>
        url.Scheme == Uri.UriSchemeHttps && url.UserInfo.Length == 0 && url.Port == 443
        && string.Equals(url.Host, "api.github.com", StringComparison.OrdinalIgnoreCase);

    /// <summary>GET that follows redirects itself, so each hop is validated before it is requested.</summary>
    private async Task<HttpResponseMessage> SendAsync(Uri url, bool allowApiHost, bool api, CancellationToken cancellationToken)
    {
        for (var hop = 0; ; hop++)
        {
            if (!IsTrustedDownloadURL(url) && !(allowApiHost && IsGitHubApiURL(url)))
            {
                throw new ReleaseUpdaterError.UntrustedDownloadURL(url.OriginalString);
            }

            using var request = new HttpRequestMessage(HttpMethod.Get, url);
            request.Headers.TryAddWithoutValidation("User-Agent", $"Cue/{CurrentVersion}");
            if (api)
            {
                request.Headers.TryAddWithoutValidation("Accept", "application/vnd.github+json");
                request.Headers.TryAddWithoutValidation("X-GitHub-Api-Version", "2022-11-28");
            }
            var response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
            if ((int)response.StatusCode is not (301 or 302 or 303 or 307 or 308))
            {
                return response;
            }

            var location = response.Headers.Location;
            response.Dispose();
            if (location is null || hop >= MaxRedirects)
            {
                throw new ReleaseUpdaterError.InvalidResponse(null);
            }
            url = location.IsAbsoluteUri ? location : new Uri(url, location);
        }
    }

    private static async Task<byte[]> ReadBoundedAsync(HttpResponseMessage response, CancellationToken cancellationToken)
    {
        await using var source = await response.Content.ReadAsStreamAsync(cancellationToken);
        using var buffer = new MemoryStream();
        var chunk = new byte[16 * 1024];
        int read;
        while ((read = await source.ReadAsync(chunk, cancellationToken)) > 0)
        {
            if (buffer.Length + read > MaxMetadataBytes)
            {
                throw new ReleaseUpdaterError.InvalidResponse(null);
            }
            buffer.Write(chunk, 0, read);
        }
        return buffer.ToArray();
    }

    private async Task<string> ExpectedHashAsync(Uri url, string name, CancellationToken cancellationToken)
    {
        using var deadline = Deadline(TimeSpan.FromSeconds(30), cancellationToken);
        using var response = await SendAsync(url, allowApiHost: false, api: false, deadline.Token);
        if (!response.IsSuccessStatusCode)
        {
            throw new ReleaseUpdaterError.InvalidResponse((int)response.StatusCode);
        }
        var text = Encoding.UTF8.GetString(await ReadBoundedAsync(response, deadline.Token));
        return ParseSHA256Checksums(text).TryGetValue(name, out var hash)
            ? hash
            : throw new ReleaseUpdaterError.ChecksumEntryMissing(name);
    }

    private async Task DownloadAsync(Uri url, string destination, IProgress<double> progress, CancellationToken cancellationToken)
    {
        using var deadline = Deadline(TimeSpan.FromMinutes(30), cancellationToken);
        using var response = await SendAsync(url, allowApiHost: false, api: false, deadline.Token);
        if (!response.IsSuccessStatusCode)
        {
            throw new ReleaseUpdaterError.InvalidResponse((int)response.StatusCode);
        }
        var total = response.Content.Headers.ContentLength;
        await using var source = await response.Content.ReadAsStreamAsync(deadline.Token);
        await using var target = new FileStream(destination, FileMode.CreateNew, FileAccess.Write);
        var chunk = new byte[128 * 1024];
        long written = 0;
        var reported = 0.0;
        int read;
        while ((read = await source.ReadAsync(chunk, deadline.Token)) > 0)
        {
            written += read;
            if (written > MaxPackageBytes)
            {
                throw new ReleaseUpdaterError.InstallFailed("The download is larger than any Cue release.");
            }
            await target.WriteAsync(chunk.AsMemory(0, read), deadline.Token);
            if (total > 0 && (double)written / total.Value is var fraction && fraction - reported >= 0.01)
            {
                reported = fraction;
                progress.Report(Math.Min(1, fraction));
            }
        }
    }

    private void Quiet(bool userInitiated, UpdateState visible) =>
        State = userInitiated ? visible : new UpdateState.Idle();

    private static string FriendlyMessage(Exception error) => error switch
    {
        ReleaseUpdaterError or JsonException => error.Message,
        OperationCanceledException => "Update request timed out. Please try again.",
        HttpRequestException http when IsOffline(http) => "Unable to check for updates — you appear to be offline.",
        HttpRequestException => "Could not reach GitHub to check for updates.",
        _ => error.Message,
    };

    private static bool IsOffline(HttpRequestException error) =>
        error.HttpRequestError == HttpRequestError.NameResolutionError
        || error.InnerException is SocketException { SocketErrorCode: SocketError.NetworkDown or SocketError.NetworkUnreachable };

    private void TryDelete(string directory)
    {
        try
        {
            Directory.Delete(directory, recursive: true);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            _log?.Warn("updater", $"Could not remove the update staging folder: {error.Message}");
        }
    }
}
