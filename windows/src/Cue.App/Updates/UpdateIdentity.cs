// Windows-only (plan 024): the names the installer, the updater and windows-release.yml must agree on.

using System.Reflection;
using System.Runtime.InteropServices;

namespace Cue.App.Updates;

public static class UpdateIdentity
{
    /// <summary>
    /// The Velopack package id, and so the install folder <c>%LOCALAPPDATA%\CueWindows</c>. It must never be
    /// <c>Cue</c>: that folder holds logs and speech models, and the installer owns (and removes) its own.
    /// </summary>
    public const string PackageId = "CueWindows";

    public const string ReleasesPage = "https://github.com/gduplessy/cue-windows/releases";

    /// <summary>Also the Velopack channel.</summary>
    public static string Runtime => RuntimeInformation.ProcessArchitecture == Architecture.Arm64 ? "win-arm64" : "win-x64";

    public static string AssetPattern(string runtime) => $"{PackageId}-*-{runtime}-full.nupkg";

    /// <summary>The release version stamped at publish time (<c>-p:Version</c>).</summary>
    public static string Version =>
        typeof(UpdateIdentity).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?
            .InformationalVersion.Split('+')[0] ?? "0.0.0";
}
