// Windows replacement for upstream's codesign verification and atomic bundle swap (plan 024).

using System.IO;
using Cue.Core.Updates;
using Cue.Platform.Windows.Updates;
using Velopack;
using Velopack.Locators;

namespace Cue.App.Updates;

/// <summary>Verifies the signer, stages the package for Velopack and asks the app to exit. UI thread only.</summary>
public sealed class VelopackUpdateInstaller : IUpdateInstaller
{
    private static readonly Lazy<bool> Installed = new(() => new UpdateManager(UpdateIdentity.ReleasesPage).IsInstalled);

    private readonly Func<bool> _isBusy;
    private readonly Action _exit;
    private readonly SignerPin? _pin;
    private readonly Func<bool> _isInstalled;
    private readonly Action<string, Cue.Core.Updates.SemanticVersion> _verify;
    private readonly Func<string?> _packagesDir;
    private readonly Action<VelopackAsset> _apply;

    /// <param name="isBusy">True while quitting would lose a call or unfinished notes.</param>
    /// <param name="exit">Quits Cue; the Velopack updater waits for that before replacing files.</param>
    public VelopackUpdateInstaller(Func<bool> isBusy, Action exit, string[] restartArguments, SignerPin? pin)
        : this(
            isBusy,
            exit,
            pin,
            isInstalled: static () => IsInstalled,
            verify: (packagePath, version) => new UpdatePackageVerifier(new AuthenticodeVerifier(), pin!).Verify(packagePath, version),
            packagesDir: static () => VelopackLocator.Current.PackagesDir,
            apply: asset => new UpdateManager(UpdateIdentity.ReleasesPage)
                .WaitExitThenApplyUpdates(asset, silent: false, restart: true, restartArguments))
    {
    }

    internal VelopackUpdateInstaller(
        Func<bool> isBusy,
        Action exit,
        SignerPin? pin,
        Func<bool> isInstalled,
        Action<string, Cue.Core.Updates.SemanticVersion> verify,
        Func<string?> packagesDir,
        Action<VelopackAsset> apply)
    {
        ArgumentNullException.ThrowIfNull(isBusy);
        ArgumentNullException.ThrowIfNull(exit);
        ArgumentNullException.ThrowIfNull(isInstalled);
        ArgumentNullException.ThrowIfNull(verify);
        ArgumentNullException.ThrowIfNull(packagesDir);
        ArgumentNullException.ThrowIfNull(apply);
        _isBusy = isBusy;
        _exit = exit;
        _pin = pin;
        _isInstalled = isInstalled;
        _verify = verify;
        _packagesDir = packagesDir;
        _apply = apply;
    }

    public static bool IsInstalled => Installed.Value;

    public string? UnavailableReason =>
        !_isInstalled() ? "This copy was not installed by the setup program. Download updates from the release page."
        : _pin is null ? "This build cannot verify who signed an update. Download it from the release page."
        : null;

    public async Task InstallAsync(string packagePath, GitHubReleaseInfo release, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrEmpty(packagePath);
        ArgumentNullException.ThrowIfNull(release);
        if (UnavailableReason is { } reason)
        {
            throw new ReleaseUpdaterError.InstallFailed(reason);
        }
        if (_pin is null)
        {
            throw new ReleaseUpdaterError.InstallFailed("No signer is pinned.");
        }
        RequireIdle();
        await Task.Run(() => _verify(packagePath, release.Version), cancellationToken);

        var packages = _packagesDir()
            ?? throw new ReleaseUpdaterError.InstallFailed("The installation has no packages folder.");
        var staged = Path.Combine(packages, Path.GetFileName(packagePath));
        var applied = false;
        try
        {
            var asset = await Task.Run(
                () =>
                {
                    Directory.CreateDirectory(packages);
                    File.Copy(packagePath, staged, overwrite: true);
                    return VelopackAsset.FromNupkgNoChecksum(staged);
                },
                cancellationToken);
            if (asset.PackageId != UpdateIdentity.PackageId)
            {
                throw new ReleaseUpdaterError.InstallFailed($"The package is for {asset.PackageId}, not Cue.");
            }

            // A call may have started while the package was being verified and staged.
            RequireIdle();
            _apply(asset);
            applied = true;
            _exit();
        }
        finally
        {
            if (!applied)
            {
                TryDelete(staged);
            }
        }
    }

    private void RequireIdle()
    {
        if (_isBusy())
        {
            throw new ReleaseUpdaterError.InstallFailed("Finish the current call and let Cue save its notes, then try again.");
        }
    }

    private static void TryDelete(string path)
    {
        try
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
        }
    }
}
