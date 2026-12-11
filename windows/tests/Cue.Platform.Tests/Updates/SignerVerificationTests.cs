// Windows-only (plan 024): signer pinning, with a throwaway certificate that no certificate store ever trusts.

using System.Diagnostics;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using Cue.Core.Updates;
using Cue.Platform.Tests.Processes;
using Cue.Platform.Windows.Updates;

namespace Cue.Platform.Tests.Updates;

public sealed class SignedBinaries : IDisposable
{
    public SignedBinaries()
    {
        Directory = System.IO.Directory.CreateTempSubdirectory("cue-sign-").FullName;
        Subject = $"CN=Cue Test Publisher {Guid.NewGuid():N}";

        UnsignedFile = Path.Combine(Directory, "unsigned.dll");
        File.Copy(typeof(ReleaseUpdater).Assembly.Location, UnsignedFile);
        SignedFile = Path.Combine(Directory, "signed.dll");
        File.Copy(UnsignedFile, SignedFile);

        using var key = RSA.Create(2048);
        var request = new CertificateRequest(Subject, key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        request.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.DigitalSignature, critical: true));
        request.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension([new Oid("1.3.6.1.5.5.7.3.3")], critical: true));
        using var certificate = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(1));
        Thumbprint = certificate.GetCertHashString(HashAlgorithmName.SHA256);

        // Signing needs the key in another process: a PFX in the test's own folder, with a one-off password.
        var password = Convert.ToHexString(RandomNumberGenerator.GetBytes(16));
        var pfx = Path.Combine(Directory, "test.pfx");
        File.WriteAllBytes(pfx, certificate.Export(X509ContentType.Pfx, password));
        Sign(pfx, password, SignedFile);
        File.Delete(pfx);
    }

    public string Directory { get; }

    public string Subject { get; }

    public string Thumbprint { get; }

    public string SignedFile { get; }

    public string UnsignedFile { get; }

    public void Dispose() => System.IO.Directory.Delete(Directory, recursive: true);

    private static void Sign(string pfx, string password, string target)
    {
        var start = new ProcessStartInfo(
            Path.Combine(Environment.SystemDirectory, @"WindowsPowerShell\v1.0\powershell.exe"))
        {
            RedirectStandardError = true,
            RedirectStandardOutput = true,
        };
        foreach (var argument in (string[])["-NoProfile", "-NonInteractive", "-Command",
            "$c = New-Object System.Security.Cryptography.X509Certificates.X509Certificate2($env:CUE_PFX, $env:CUE_PW); " +
            "$null = Set-AuthenticodeSignature -FilePath $env:CUE_TARGET -Certificate $c -HashAlgorithm SHA256"])
        {
            start.ArgumentList.Add(argument);
        }
        start.Environment["CUE_PFX"] = pfx;
        start.Environment["CUE_PW"] = password;
        start.Environment["CUE_TARGET"] = target;
        // A pwsh parent (CI) leaks a module path that Windows PowerShell cannot load its own modules from.
        start.Environment.Remove("PSModulePath");

        using var process = Process.Start(start)!;
        var output = process.StandardOutput.ReadToEndAsync();
        var error = process.StandardError.ReadToEnd();
        process.WaitForExit();
        Assert.True(process.ExitCode == 0 && error.Length == 0, $"Signing failed: {error}{output.Result}");
    }
}

[Collection(ProcessSpawningCollection.Name)]
public sealed class SignerVerificationTests(SignedBinaries binaries) : IClassFixture<SignedBinaries>
{
    private AuthenticodeVerifier TrustingTestRoot => new(binaries.Thumbprint);

    private SignerPin Pin => new(binaries.Subject, [binaries.Thumbprint]);

    private static SemanticVersion BuiltVersion =>
        SemanticVersion.From(FileVersionInfo.GetVersionInfo(typeof(ReleaseUpdater).Assembly.Location).ProductVersion!)!;

    [Theory]
    [InlineData("Microsoft Corporation", "System.Runtime.dll", true)]
    [InlineData("Microsoft Corporation", "Microsoft.Extensions.DependencyInjection.dll", true)]
    [InlineData("Microsoft Corporation", "SkiaSharp.dll", true)]
    [InlineData("Microsoft Corporation", "WinRT.Runtime.dll", true)]
    [InlineData("Microsoft Corporation", "createdump.exe", true)]
    [InlineData("Microsoft Corporation", "Any.dll", false)]
    [InlineData("Microsoft Corporation", "powershell.exe", false)]
    [InlineData("Microsoft Corporation", "cmd.exe", false)]
    [InlineData("Community Toolkit (.NET Foundation)", "CommunityToolkit.Mvvm.dll", true)]
    [InlineData("Community Toolkit (.NET Foundation)", "Other.dll", false)]
    [InlineData("Json.NET (.NET Foundation)", "Newtonsoft.Json.dll", true)]
    [InlineData("Jonathan Skeet", "NodaTime.dll", true)]
    [InlineData("Jonathan Skeet", "Newtonsoft.Json.dll", false)]
    [InlineData("Json.NET (.NET Foundation)", "Other.dll", false)]
    [InlineData("Someone Else", "NodaTime.dll", false)]
    [InlineData(null, "NodaTime.dll", false)]
    public void ASingleFilePublisherIsTrustedForThatFileOnly(string? organization, string fileName, bool expected) =>
        Assert.Equal(expected, UpdatePackageVerifier.IsKnownDependency(organization, fileName));

    [Fact]
    public void SignedFileMatchesItsPin()
    {
        var signature = TrustingTestRoot.Verify(binaries.SignedFile);

        Assert.Equal(binaries.Subject, signature.Subject);
        Assert.True(Pin.Matches(signature));
    }

    [Fact]
    public void PinRejectsAnotherSubjectChainOrUsage()
    {
        var signature = TrustingTestRoot.Verify(binaries.SignedFile);

        Assert.False((Pin with { Subject = "CN=Someone Else" }).Matches(signature));
        Assert.False((Pin with { ChainSha256Thumbprints = [new string('0', 64)] }).Matches(signature));
        Assert.False((Pin with { RequiredEku = "1.3.6.1.4.1.311.97.1.0" }).Matches(signature));
    }

    [Fact]
    public void ProductionVerifierRejectsTheUntrustedTestRoot() =>
        Assert.Throws<ReleaseUpdaterError.CodeSignatureInvalid>(() => new AuthenticodeVerifier().Verify(binaries.SignedFile));

    [Fact]
    public void UnsignedAndAlteredFilesAreRejected()
    {
        Assert.Throws<ReleaseUpdaterError.CodeSignatureInvalid>(() => TrustingTestRoot.Verify(binaries.UnsignedFile));

        var altered = Path.Combine(binaries.Directory, "altered.dll");
        var bytes = File.ReadAllBytes(binaries.SignedFile);
        bytes[bytes.Length / 3] ^= 0xFF;
        File.WriteAllBytes(altered, bytes);
        Assert.Throws<ReleaseUpdaterError.CodeSignatureInvalid>(() => TrustingTestRoot.Verify(altered));
    }

    [Fact]
    public void WindowsComponentsVerifyAsMicrosoftThroughTheProductionPath()
    {
        // Embedded signature (not catalog): the .NET host this test runs on.
        var host = Environment.ProcessPath!;

        Assert.Equal("Microsoft Corporation", new AuthenticodeVerifier().Verify(host).Organization);
    }

    [Fact]
    public void PackageSignedByThePinnedPublisherIsAccepted() =>
        Verifier(Pin).Verify(
            Package("good", ("lib/app/Cue.App.exe", binaries.SignedFile), ("lib/app/Cue.App.dll", binaries.SignedFile)),
            BuiltVersion);

    [Fact]
    public void PackagePinMismatchIsRejected() =>
        Assert.Throws<ReleaseUpdaterError.TeamIdentifierMismatch>(() => Verifier(Pin with { Subject = "CN=Someone Else" }).Verify(
            Package("other", ("lib/app/Cue.App.exe", binaries.SignedFile), ("lib/app/Cue.App.dll", binaries.SignedFile)),
            BuiltVersion));

    [Theory]
    [InlineData("lib/app/extra.dll")]
    [InlineData("lib/app/payload.dat")]
    public void PackageWithAnUnsignedProgramIsRejected(string name) =>
        Assert.Throws<ReleaseUpdaterError.CodeSignatureInvalid>(() => Verifier(Pin).Verify(
            Package(
                Path.GetFileNameWithoutExtension(name),
                ("lib/app/Cue.App.exe", binaries.SignedFile),
                ("lib/app/Cue.App.dll", binaries.SignedFile),
                (name, binaries.UnsignedFile)),
            BuiltVersion));

    [Fact]
    public void OlderBuildOfferedAsANewReleaseIsRejected() =>
        Assert.Throws<ReleaseUpdaterError.InstallFailed>(() => Verifier(Pin).Verify(
            Package("old", ("lib/app/Cue.App.exe", binaries.SignedFile), ("lib/app/Cue.App.dll", binaries.SignedFile)),
            new SemanticVersion(99, 0, 0)));

    [Fact]
    public void PackageWithoutTheAppIsRejected() =>
        Assert.Throws<ReleaseUpdaterError.AppBundleNotFoundInArchive>(() => Verifier(Pin).Verify(
            Package("empty", ("lib/app/Other.dll", binaries.SignedFile)), BuiltVersion));

    [Theory]
    [InlineData("../evil.dll")]
    [InlineData("lib/app/../../evil.dll")]
    [InlineData("/evil.dll")]
    [InlineData("lib/app/C:/evil.dll")]
    public void PackageWithUnsafeEntryPathIsRejected(string entryName) =>
        Assert.Throws<ReleaseUpdaterError.ExtractionFailed>(() => Verifier(Pin).Verify(
            Package(
                $"zipslip-{Guid.NewGuid():N}",
                ("lib/app/Cue.App.exe", binaries.SignedFile),
                ("lib/app/Cue.App.dll", binaries.SignedFile),
                (entryName, binaries.SignedFile)),
            BuiltVersion));

    [Theory]
    [InlineData("lib/app/run.ps1")]
    [InlineData("lib/app/hook.cmd")]
    [InlineData("lib/app/setup.msi")]
    [InlineData("lib/app/shortcut.lnk")]
    public void PackageWithBlockedScriptOrInstallerPayloadIsRejected(string entryName)
    {
        var textPayload = Path.Combine(binaries.Directory, $"payload-{Guid.NewGuid():N}.txt");
        File.WriteAllText(textPayload, "Write-Host 'hello'");
        Assert.Throws<ReleaseUpdaterError.InstallFailed>(() => Verifier(Pin).Verify(
            Package(
                $"script-{Guid.NewGuid():N}",
                ("lib/app/Cue.App.exe", binaries.SignedFile),
                ("lib/app/Cue.App.dll", binaries.SignedFile),
                (entryName, textPayload)),
            BuiltVersion));
    }

    [Theory]
    [InlineData("lib/app/Update.exe")]
    [InlineData("lib/app/powershell.exe")]
    public void PackageWithNonPinnedUpdaterOrUnexpectedMicrosoftBinaryIsRejected(string entryName)
    {
        var microsoftSignedHost = Environment.ProcessPath!;
        Assert.Throws<ReleaseUpdaterError.TeamIdentifierMismatch>(() => Verifier(Pin).Verify(
            Package(
                $"msbin-{Guid.NewGuid():N}",
                ("lib/app/Cue.App.exe", binaries.SignedFile),
                ("lib/app/Cue.App.dll", binaries.SignedFile),
                (entryName, microsoftSignedHost)),
            BuiltVersion));
    }

    private UpdatePackageVerifier Verifier(SignerPin pin) => new(TrustingTestRoot, pin);

    private string Package(string label, params (string Name, string Source)[] entries)
    {
        var path = Path.Combine(binaries.Directory, label + ".nupkg");
        using var zip = ZipFile.Open(path, ZipArchiveMode.Create);
        foreach (var (name, source) in entries)
        {
            zip.CreateEntryFromFile(source, name);
        }
        return path;
    }

    /// <summary>The release workflow points this at a freshly signed package; otherwise it checks nothing.</summary>
    [Fact]
    public void ReleasePackageSatisfiesTheCompiledPin()
    {
        var package = Environment.GetEnvironmentVariable("CUE_VERIFY_PACKAGE");
        var version = Environment.GetEnvironmentVariable("CUE_VERIFY_VERSION");
        if (string.IsNullOrEmpty(package))
        {
            return;
        }
        Assert.NotNull(SignerPin.Current);
        new UpdatePackageVerifier(new AuthenticodeVerifier(), SignerPin.Current)
            .Verify(package, SemanticVersion.From(version!)!);
    }
}
