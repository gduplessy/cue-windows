// Windows replacement for `codesign --verify` and `codesign -dv` (plan 024): WinVerifyTrust.

using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using Cue.Core.Updates;
using global::Windows.Win32.Foundation;
using global::Windows.Win32.Security.WinTrust;
using Native = global::Windows.Win32.PInvoke;

namespace Cue.Platform.Windows.Updates;

/// <summary>The signer of a file whose signature Windows has verified. The chain starts at the signer.</summary>
public sealed record SignatureInfo(
    string Subject,
    string? Organization,
    IReadOnlyList<string> ChainSha256Thumbprints,
    IReadOnlyList<string> EnhancedKeyUsages);

public sealed class AuthenticodeVerifier
{
    private const int CertUntrustedRoot = unchecked((int)0x800B0109);
    private static readonly Guid GenericVerifyV2 = new("00AAC56B-CD44-11d0-8CC2-00C04FC295EE");

    private readonly string? _testRootThumbprint;

    public AuthenticodeVerifier()
    {
    }

    /// <summary>
    /// Tests only: also accept a signature whose sole fault is an untrusted root, when that root is this one.
    /// Nothing is added to a certificate store. Revocation is not checked for such a root.
    /// </summary>
    internal AuthenticodeVerifier(string testRootThumbprint) => _testRootThumbprint = testRootThumbprint;

    /// <exception cref="ReleaseUpdaterError.CodeSignatureInvalid">Unsigned, altered, revoked or untrusted.</exception>
    public unsafe SignatureInfo Verify(string path)
    {
        ArgumentException.ThrowIfNullOrEmpty(path);
        var fullPath = Path.GetFullPath(path);
        fixed (char* filePath = fullPath)
        {
            var file = new WINTRUST_FILE_INFO
            {
                cbStruct = (uint)sizeof(WINTRUST_FILE_INFO),
                pcwszFilePath = filePath,
            };
            var data = new WINTRUST_DATA
            {
                cbStruct = (uint)sizeof(WINTRUST_DATA),
                dwUIChoice = WINTRUST_DATA_UICHOICE.WTD_UI_NONE,
                fdwRevocationChecks = _testRootThumbprint is null
                    ? WINTRUST_DATA_REVOCATION_CHECKS.WTD_REVOKE_WHOLECHAIN
                    : WINTRUST_DATA_REVOCATION_CHECKS.WTD_REVOKE_NONE,
                dwProvFlags = _testRootThumbprint is null
                    ? WINTRUST_DATA_PROVIDER_FLAGS.WTD_REVOCATION_CHECK_CHAIN_EXCLUDE_ROOT
                    : 0,
                dwUnionChoice = WINTRUST_DATA_UNION_CHOICE.WTD_CHOICE_FILE,
                dwStateAction = WINTRUST_DATA_STATE_ACTION.WTD_STATEACTION_VERIFY,
            };
            data.Anonymous.pFile = &file;

            var action = GenericVerifyV2;
            // INVALID_HANDLE_VALUE: no interactive user, so no trust prompt.
            var window = new HWND((void*)-1);
            var status = Native.WinVerifyTrust(window, &action, &data);
            try
            {
                var chain = status == 0 || status == CertUntrustedRoot ? ReadChain(data.hWVTStateData) : [];
                try
                {
                    var trusted = status == 0
                        || (status == CertUntrustedRoot && _testRootThumbprint is not null && chain.Count > 0
                            && string.Equals(Thumbprint(chain[^1]), _testRootThumbprint, StringComparison.OrdinalIgnoreCase));
                    if (!trusted || chain.Count == 0)
                    {
                        throw new ReleaseUpdaterError.CodeSignatureInvalid(
                            $"{Path.GetFileName(fullPath)}: {Marshal.GetPInvokeErrorMessage(status).Trim()} (0x{status:X8})");
                    }
                    return Describe(chain);
                }
                finally
                {
                    chain.ForEach(c => c.Dispose());
                }
            }
            finally
            {
                data.dwStateAction = WINTRUST_DATA_STATE_ACTION.WTD_STATEACTION_CLOSE;
                _ = Native.WinVerifyTrust(window, &action, &data);
            }
        }
    }

    /// <summary>SHA-256 of the certificate, the form <see cref="SignerPin"/> stores.</summary>
    internal static string Thumbprint(X509Certificate2 certificate) => certificate.GetCertHashString(HashAlgorithmName.SHA256);

    private static unsafe List<X509Certificate2> ReadChain(HANDLE state)
    {
        var chain = new List<X509Certificate2>();
        var provider = Native.WTHelperProvDataFromStateData(state);
        // WTHelperGetProvSignerFromChain(0) is this entry; CsWin32 cannot pass the provider pointer to it.
        if (provider is null || provider->csSigners == 0 || provider->pasSigners is null)
        {
            return chain;
        }
        var signer = provider->pasSigners;
        for (var i = 0; i < signer->csCertChain; i++)
        {
            chain.Add(new X509Certificate2((nint)signer->pasCertChain[i].pCert));
        }
        return chain;
    }

    private static SignatureInfo Describe(List<X509Certificate2> chain)
    {
        var leaf = chain[0];
        var organization = leaf.SubjectName.EnumerateRelativeDistinguishedNames()
            .Where(n => !n.HasMultipleElements && n.GetSingleElementType().Value == "2.5.4.10")
            .Select(n => n.GetSingleElementValue())
            .FirstOrDefault();
        var usages = leaf.Extensions.OfType<X509EnhancedKeyUsageExtension>()
            .SelectMany(e => e.EnhancedKeyUsages.Cast<Oid>())
            .Select(o => o.Value)
            .OfType<string>();
        return new SignatureInfo(leaf.Subject, organization, [.. chain.Select(Thumbprint)], [.. usages]);
    }
}
