// Windows replacement for upstream's TeamIdentifier pin (plan 024): who may sign an update.

namespace Cue.Platform.Windows.Updates;

/// <summary>
/// The publisher an update must be signed by. Azure Trusted Signing leaf certificates live for days, so the pin is
/// the subject plus a longer-lived certificate above the leaf, never the leaf's own thumbprint.
/// </summary>
/// <param name="Subject">The signing certificate's distinguished name, exactly as .NET prints it.</param>
/// <param name="ChainSha256Thumbprints">At least one certificate in the signer's chain must be one of these.</param>
/// <param name="RequiredEku">Optional enhanced-key-usage OID, e.g. the Trusted Signing identity EKU.</param>
public sealed record SignerPin(string Subject, IReadOnlyList<string> ChainSha256Thumbprints, string? RequiredEku = null)
{
    /// <summary>
    /// The pin compiled into this build. BLOCKED: null until Azure Trusted Signing is provisioned, and while it is
    /// null Cue refuses to install any update itself. See windows/RELEASING.md, "Pin the signer".
    /// </summary>
    public static SignerPin? Current => null;

    public bool Matches(SignatureInfo signature)
    {
        ArgumentNullException.ThrowIfNull(signature);
        return string.Equals(signature.Subject, Subject, StringComparison.Ordinal)
            && signature.ChainSha256Thumbprints.Any(t => ChainSha256Thumbprints.Contains(t, StringComparer.OrdinalIgnoreCase))
            && (RequiredEku is null || signature.EnhancedKeyUsages.Contains(RequiredEku, StringComparer.Ordinal));
    }
}
