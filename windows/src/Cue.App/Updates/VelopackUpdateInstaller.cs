// Windows replacement for upstream's codesign verification and atomic bundle swap (plan 024).

using System.IO;
using Cue.Core.Updates;
using Cue.Platform.Windows.Updates;
using Velopack;
using Velopack.Locators;

namespace Cue.App.Updates;

/// <summary>Verifies the signer, stages the package for Velopack and asks the app to exit. UI thread only.</summary>
/// <param name="isBusy">True while quitting would lose a call or unfinished notes.</param>
/// <param name="exit">Quits Cue; the Velopack updater waits for that before replacing files.</param>
public sealed class VelopackUpdateInstaller(Func<bool> isBusy, Action exit, string[] restartArguments, SignerPin? pin) : IUpdateInstaller
{
    private static readonly Lazy<bool> Installed = new(() => new UpdateManager(UpdateIdentity.ReleasesPage).IsInstalled);

    public static bool IsInstalled => Installed.Value;

    public string? UnavailableReason =>
        !IsInstalled ? "This copy was not installed by the setup program. Download updates from the release page."
        : pin is null ? "This build cannot verify who signed an update. Download it from the release page."
        : null;

    public async Task InstallAsync(string packagePath, GitHubReleaseInfo release, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrEmpty(packagePath);
        ArgumentNullException.ThrowIfNull(release);
        if (UnavailableReason is { } reason || pin is null)
        {
            throw new ReleaseUpdaterError.InstallFailed(UnavailableReason ?? "No signer is pinned.");
        }
        RequireIdle();
        var verifier = new UpdatePackageVerifier(new AuthenticodeVerifier(), pin);
        await Task.Run(() => verifier.Verify(packagePath, release.Version), cancellationToken);

        var packages = VelopackLocator.Current.PackagesDir
            ?? throw new ReleaseUpdaterError.InstallFailed("The installation has no packages folder.");
        Directory.CreateDirectory(packages);
        var staged = Path.Combine(packages, Path.GetFileName(packagePath));
        File.Copy(packagePath, staged, overwrite: true);
        var asset = VelopackAsset.FromNupkgNoChecksum(staged);
        if (asset.PackageId != UpdateIdentity.PackageId)
        {
            File.Delete(staged);
            throw new ReleaseUpdaterError.InstallFailed($"The package is for {asset.PackageId}, not Cue.");
        }

        // A call may have started while the package was being verified.
        RequireIdle();
        new UpdateManager(UpdateIdentity.ReleasesPage)
            .WaitExitThenApplyUpdates(asset, silent: false, restart: true, restartArguments);
        exit();
    }

    private void RequireIdle()
    {
        if (isBusy())
        {
            throw new ReleaseUpdaterError.InstallFailed("Finish the current call and let Cue save its notes, then try again.");
        }
    }
}
