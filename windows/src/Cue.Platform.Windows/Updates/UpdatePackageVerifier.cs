// Windows replacement for upstream's deep codesign check of the unpacked app bundle (plan 024).

using System.Diagnostics;
using System.IO.Compression;
using Cue.Core.Updates;

namespace Cue.Platform.Windows.Updates;

/// <summary>
/// Checks every program file inside a Velopack <c>.nupkg</c> before it may be applied. Files that are not programs
/// (JSON, notices) are covered only by the release checksum.
/// </summary>
public sealed class UpdatePackageVerifier(AuthenticodeVerifier authenticode, SignerPin pin)
{
    private const string AppFolder = "lib/app/";
    private const string MainExecutable = "Cue.App.exe";
    private const string MainAssembly = "Cue.App.dll";

    /// <summary>
    /// Publishers whose own signature ships inside Cue (the .NET runtime and CommunityToolkit.Mvvm). A new
    /// dependency signed by anyone else fails the release workflow's package check.
    /// </summary>
    private static readonly string[] DependencyPublishers = ["Microsoft Corporation", "Community Toolkit (.NET Foundation)"];

    /// <summary>Publishers trusted for one file only: the signed libraries the calendar packages bring (plan 023).</summary>
    private static readonly Dictionary<string, string> DependencyFiles = new(StringComparer.OrdinalIgnoreCase)
    {
        ["Newtonsoft.Json.dll"] = "Json.NET (.NET Foundation)",
        ["NodaTime.dll"] = "Jonathan Skeet",
    };

    /// <summary>
    /// Every <c>.exe</c>, <c>.dll</c> and anything else that starts like a program needs a valid signature: by the
    /// pinned publisher, or by a known dependency publisher for files that are not Cue's own. The signed <c>Cue.App.dll</c> must carry
    /// <paramref name="expectedVersion"/>, so an older signed package cannot be offered as a new release.
    /// </summary>
    /// <exception cref="ReleaseUpdaterError">The package must not be installed.</exception>
    public void Verify(string packagePath, SemanticVersion expectedVersion)
    {
        ArgumentException.ThrowIfNullOrEmpty(packagePath);
        ArgumentNullException.ThrowIfNull(expectedVersion);
        var scratch = Directory.CreateTempSubdirectory("CueVerify-").FullName;
        try
        {
            using var package = ZipFile.OpenRead(packagePath);
            var mainExecutables = 0;
            var mainAssemblies = 0;
            var index = 0;
            foreach (var entry in package.Entries)
            {
                var name = Uri.UnescapeDataString(entry.FullName).Replace('\\', '/');
                var fileName = name[(name.LastIndexOf('/') + 1)..];
                if (fileName.Length == 0 || !IsProgram(entry, fileName))
                {
                    continue;
                }

                var copy = Path.Combine(scratch, $"{index++}{Path.GetExtension(fileName)}");
                entry.ExtractToFile(copy);
                RequireSigner(authenticode.Verify(copy), fileName);

                if (string.Equals(name, AppFolder + MainExecutable, StringComparison.OrdinalIgnoreCase))
                {
                    mainExecutables++;
                }
                else if (string.Equals(name, AppFolder + MainAssembly, StringComparison.OrdinalIgnoreCase))
                {
                    mainAssemblies++;
                    RequireVersion(copy, expectedVersion);
                }
                File.Delete(copy);
            }
            if (mainExecutables != 1 || mainAssemblies != 1)
            {
                throw new ReleaseUpdaterError.AppBundleNotFoundInArchive();
            }
        }
        catch (InvalidDataException error)
        {
            throw new ReleaseUpdaterError.ExtractionFailed(error.Message);
        }
        finally
        {
            Directory.Delete(scratch, recursive: true);
        }
    }

    private static bool IsProgram(ZipArchiveEntry entry, string fileName)
    {
        if (fileName.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) || fileName.EndsWith(".dll", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }
        using var stream = entry.Open();
        Span<byte> magic = stackalloc byte[2];
        return stream.ReadAtLeast(magic, magic.Length, throwOnEndOfStream: false) == 2 && magic is [(byte)'M', (byte)'Z'];
    }

    private void RequireSigner(SignatureInfo signature, string fileName)
    {
        if (pin.Matches(signature))
        {
            return;
        }
        // Squirrel.exe is Velopack's updater, which the next update runs; it must be ours too.
        var ours = fileName.StartsWith("Cue", StringComparison.OrdinalIgnoreCase)
            || fileName.Equals("Squirrel.exe", StringComparison.OrdinalIgnoreCase);
        if (!ours && IsKnownDependency(signature.Organization, fileName))
        {
            return;
        }
        throw new ReleaseUpdaterError.TeamIdentifierMismatch(pin.Subject, $"{signature.Subject}, on {fileName}");
    }

    internal static bool IsKnownDependency(string? organization, string fileName) =>
        DependencyPublishers.Contains(organization, StringComparer.Ordinal)
        || (DependencyFiles.TryGetValue(fileName, out var publisher) && string.Equals(publisher, organization, StringComparison.Ordinal));

    private static void RequireVersion(string assembly, SemanticVersion expected)
    {
        var actual = FileVersionInfo.GetVersionInfo(assembly).ProductVersion;
        if (actual is null || SemanticVersion.From(actual) != expected)
        {
            throw new ReleaseUpdaterError.InstallFailed($"The package contains Cue {actual ?? "of unknown version"}, not {expected}.");
        }
    }
}
