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

    private const string MicrosoftPublisher = "Microsoft Corporation";
    private const string CommunityToolkitPublisher = "Community Toolkit (.NET Foundation)";

    /// <summary>
    /// Exact filenames trusted when signed by Microsoft Corporation (.NET 10 WPF self-contained runtime, Windows SDK,
    /// SkiaSharp/HarfBuzzSharp). Arbitrary Microsoft-signed executables (e.g., powershell.exe, cmd.exe) are rejected.
    /// </summary>
    private static readonly HashSet<string> MicrosoftExactFiles = new(StringComparer.OrdinalIgnoreCase)
    {
        "Accessibility.dll",
        "concrt140.dll",
        "coreclr.dll",
        "createdump.exe",
        "D3DCompiler_47_cor3.dll",
        "dbgshim.dll",
        "DirectWriteForwarder.dll",
        "HarfBuzzSharp.dll",
        "hostfxr.dll",
        "hostpolicy.dll",
        "libHarfBuzzSharp.dll",
        "libSkiaSharp.dll",
        "mscordbi.dll",
        "mscorlib.dll",
        "mscorrc.dll",
        "msquic.dll",
        "netstandard.dll",
        "PenImc_cor3.dll",
        "ucrtbase.dll",
        "WinRT.Runtime.dll",
        "wpfgfx_cor3.dll",
    };

    /// <summary>Filename prefixes trusted for <c>.dll</c> files signed by Microsoft Corporation.</summary>
    private static readonly string[] MicrosoftDllPrefixes =
    [
        "api-ms-win-",
        "clr",
        "Microsoft.",
        "mscordaccore",
        "msvcp",
        "Presentation",
        "ReachFramework",
        "SkiaSharp",
        "System.",
        "UIAutomation",
        "vcruntime",
        "WindowsBase",
        "WindowsFormsIntegration",
    ];

    /// <summary>Non-PE script, installer, and shell-executed payload extensions rejected anywhere in the archive.</summary>
    private static readonly HashSet<string> BlockedPayloadExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".ps1", ".psm1", ".psd1", ".bat", ".cmd", ".vbs", ".vbe", ".js", ".jse", ".wsf", ".wsh",
        ".hta", ".msi", ".msp", ".msix", ".scr", ".com", ".pif", ".cpl", ".reg", ".lnk",
    };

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
                ValidateEntryName(name);
                var fileName = name[(name.LastIndexOf('/') + 1)..];
                if (fileName.Length == 0)
                {
                    continue;
                }
                if (BlockedPayloadExtensions.Contains(Path.GetExtension(fileName.TrimEnd('.', ' '))))
                {
                    throw new ReleaseUpdaterError.InstallFailed($"The update package contains a disallowed file: {fileName}");
                }
                if (!IsProgram(entry, fileName))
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

    private static void ValidateEntryName(string name)
    {
        if (name.Length == 0 || name[0] == '/' || name.Contains(':', StringComparison.Ordinal)
            || name.AsSpan().IndexOfAnyInRange('\0', '\x1f') >= 0
            || name.Contains('\x7f', StringComparison.Ordinal))
        {
            throw new ReleaseUpdaterError.ExtractionFailed("The update package contains an unsafe entry path.");
        }
        foreach (var segment in name.Split('/'))
        {
            if (segment == "..")
            {
                throw new ReleaseUpdaterError.ExtractionFailed("The update package contains an unsafe entry path.");
            }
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
        // Squirrel.exe and Update.exe are Velopack's updater binaries, which the next update runs; they must be ours too.
        var ours = fileName.StartsWith("Cue", StringComparison.OrdinalIgnoreCase)
            || fileName.Equals("Squirrel.exe", StringComparison.OrdinalIgnoreCase)
            || fileName.Equals("Update.exe", StringComparison.OrdinalIgnoreCase);
        if (!ours && IsKnownDependency(signature.Organization, fileName))
        {
            return;
        }
        throw new ReleaseUpdaterError.TeamIdentifierMismatch(pin.Subject, $"{signature.Subject}, on {fileName}");
    }

    internal static bool IsKnownDependency(string? organization, string fileName)
    {
        if (string.IsNullOrEmpty(organization) || string.IsNullOrEmpty(fileName))
        {
            return false;
        }
        if (string.Equals(organization, MicrosoftPublisher, StringComparison.Ordinal))
        {
            return IsAllowedMicrosoftDependency(fileName);
        }
        if (string.Equals(organization, CommunityToolkitPublisher, StringComparison.Ordinal))
        {
            return fileName.StartsWith("CommunityToolkit.", StringComparison.OrdinalIgnoreCase)
                && fileName.EndsWith(".dll", StringComparison.OrdinalIgnoreCase);
        }
        return DependencyFiles.TryGetValue(fileName, out var publisher)
            && string.Equals(publisher, organization, StringComparison.Ordinal);
    }

    private static bool IsAllowedMicrosoftDependency(string fileName)
    {
        if (MicrosoftExactFiles.Contains(fileName))
        {
            return true;
        }
        if (!fileName.EndsWith(".dll", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }
        foreach (var prefix in MicrosoftDllPrefixes)
        {
            if (fileName.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }
        return false;
    }

    private static void RequireVersion(string assembly, SemanticVersion expected)
    {
        var actual = FileVersionInfo.GetVersionInfo(assembly).ProductVersion;
        if (actual is null || SemanticVersion.From(actual) != expected)
        {
            throw new ReleaseUpdaterError.InstallFailed($"The package contains Cue {actual ?? "of unknown version"}, not {expected}.");
        }
    }
}
