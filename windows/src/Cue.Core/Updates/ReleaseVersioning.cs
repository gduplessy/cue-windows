// Ported from macos/Sources/CueCore/Updates/ReleaseUpdater.swift @ upstream 3c93cab
// The pure parts: versions, models, errors, release/checksum parsing and verification. Checking and downloading
// are in ReleaseUpdater.cs (plan 024); installing is Windows-specific (Cue.App/Updates).

using System.Globalization;
using System.IO.Enumeration;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.RegularExpressions;
using Cue.Core.Models;

namespace Cue.Core.Updates;

// MARK: - SemanticVersion

/// <summary>
/// Lightweight SemVer 2.0 parser and comparator supporting <c>"1.0.0"</c>, <c>"v1.2.3"</c>,
/// <c>"1.2"</c>, and prerelease identifiers such as <c>"1.2.3-beta.1"</c>.
/// </summary>
public sealed record SemanticVersion : IComparable<SemanticVersion>
{
    public SemanticVersion(long major, long minor, long patch, string? prerelease = null)
    {
        Major = Math.Max(0, major);
        Minor = Math.Max(0, minor);
        Patch = Math.Max(0, patch);
        var trimmed = prerelease is null ? "" : SwiftText.TrimWhitespaceAndNewlines(prerelease);
        Prerelease = trimmed.Length == 0 ? null : trimmed;
    }

    public long Major { get; }

    public long Minor { get; }

    public long Patch { get; }

    public string? Prerelease { get; }

    public bool IsPrerelease => Prerelease is not null;

    /// <summary>Swift <c>init?(_ rawString:)</c>: null when the string is not a version.</summary>
    public static SemanticVersion? From(string rawString)
    {
        ArgumentNullException.ThrowIfNull(rawString);
        var value = SwiftText.TrimWhitespaceAndNewlines(rawString);
        if (value.StartsWith('v') || value.StartsWith('V'))
        {
            value = value[1..];
        }
        if (value.Length == 0)
        {
            return null;
        }

        // Strip optional build metadata ("+...")
        var plus = value.IndexOf('+', StringComparison.Ordinal);
        if (plus >= 0)
        {
            if (plus == value.Length - 1)
            {
                return null;
            }
            value = value[..plus];
        }

        // Split optional prerelease ("-...")
        string? prerelease = null;
        var dash = value.IndexOf('-', StringComparison.Ordinal);
        if (dash >= 0)
        {
            prerelease = value[(dash + 1)..];
            value = value[..dash];
            if (!prerelease.Split('.').All(part => part.Length != 0 && part.All(c => char.IsAsciiLetterOrDigit(c) || c == '-')))
            {
                return null;
            }
        }

        var coreParts = value.Split('.');
        if (coreParts.Length is not (2 or 3))
        {
            return null;
        }

        var numbers = new long[3];
        for (var i = 0; i < coreParts.Length; i++)
        {
            // NumberStyles.None: ASCII digits only, no sign or whitespace.
            if (!long.TryParse(coreParts[i], NumberStyles.None, CultureInfo.InvariantCulture, out numbers[i]))
            {
                return null;
            }
        }

        return new SemanticVersion(numbers[0], numbers[1], numbers[2], prerelease);
    }

    public override string ToString()
    {
        var core = string.Create(CultureInfo.InvariantCulture, $"{Major}.{Minor}.{Patch}");
        return Prerelease is null ? core : $"{core}-{Prerelease}";
    }

    public int CompareTo(SemanticVersion? other)
    {
        if (other is null)
        {
            return 1;
        }
        if (IsLess(this, other))
        {
            return -1;
        }
        return IsLess(other, this) ? 1 : 0;
    }

    public static bool operator <(SemanticVersion left, SemanticVersion right) => IsLess(left, right);

    public static bool operator >(SemanticVersion left, SemanticVersion right) => IsLess(right, left);

    public static bool operator <=(SemanticVersion left, SemanticVersion right) => !IsLess(right, left);

    public static bool operator >=(SemanticVersion left, SemanticVersion right) => !IsLess(left, right);

    private static bool IsLess(SemanticVersion lhs, SemanticVersion rhs)
    {
        ArgumentNullException.ThrowIfNull(lhs);
        ArgumentNullException.ThrowIfNull(rhs);
        if (lhs.Major != rhs.Major)
        {
            return lhs.Major < rhs.Major;
        }
        if (lhs.Minor != rhs.Minor)
        {
            return lhs.Minor < rhs.Minor;
        }
        if (lhs.Patch != rhs.Patch)
        {
            return lhs.Patch < rhs.Patch;
        }

        if (lhs.Prerelease is null || rhs.Prerelease is null)
        {
            // A prerelease precedes its release.
            return lhs.Prerelease is not null;
        }

        var lParts = lhs.Prerelease.Split('.', StringSplitOptions.RemoveEmptyEntries);
        var rParts = rhs.Prerelease.Split('.', StringSplitOptions.RemoveEmptyEntries);
        for (var i = 0; i < Math.Min(lParts.Length, rParts.Length); i++)
        {
            if (string.Equals(lParts[i], rParts[i], StringComparison.Ordinal))
            {
                continue;
            }
            var lIsNumber = long.TryParse(lParts[i], NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var a);
            var rIsNumber = long.TryParse(rParts[i], NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var b);
            if (lIsNumber && rIsNumber)
            {
                return a < b;
            }
            if (lIsNumber != rIsNumber)
            {
                return lIsNumber;
            }
            return string.CompareOrdinal(lParts[i], rParts[i]) < 0;
        }
        return lParts.Length < rParts.Length;
    }
}

// MARK: - Models & Errors

/// <summary>Parsed metadata for a published GitHub Release suitable for auto-updating.</summary>
public sealed record GitHubReleaseInfo(
    string TagName,
    SemanticVersion Version,
    string Title,
    string ReleaseNotes,
    Uri HtmlURL,
    Uri ZipAssetURL,
    string ZipAssetName,
    Uri? ChecksumAssetURL = null,
    DateTimeOffset? PublishedAt = null);

/// <summary>Lifecycle state of the GitHub Releases updater. Match with <c>state is UpdateState.Available a</c>.</summary>
#pragma warning disable CA1034 // Swift enum cases, nested by design.
public abstract record UpdateState
{
    private UpdateState()
    {
    }

    public sealed record Idle : UpdateState;

    public sealed record Checking : UpdateState;

    public sealed record UpToDate(string Current) : UpdateState;

    public sealed record Available(GitHubReleaseInfo Release) : UpdateState;

    public sealed record Downloading(double Progress) : UpdateState;

    public sealed record Installing : UpdateState;

    public sealed record Failed(string Message) : UpdateState;
}
#pragma warning restore CA1034

/// <summary>
/// Structured errors thrown during release parsing, verification, and installation. One nested sealed type
/// per Swift case; <see cref="Exception.Message"/> is Swift's <c>errorDescription</c>.
/// </summary>
#pragma warning disable CA1032, CA1034, CA1710 // Swift enum cases: 1:1 name, fixed payload constructors, nested by design.
public abstract class ReleaseUpdaterError : Exception
{
    private ReleaseUpdaterError(string message)
        : base(message)
    {
    }

    public sealed class InvalidRepository(string repository)
        : ReleaseUpdaterError($"Invalid update repository configuration: {repository}")
    {
        public string Repository { get; } = repository;
    }

    public sealed class InvalidResponse(int? statusCode)
        : ReleaseUpdaterError(statusCode is { } code
            ? string.Create(CultureInfo.InvariantCulture, $"Update server returned HTTP {code}.")
            : "Update server returned an invalid response.")
    {
        public int? StatusCode { get; } = statusCode;
    }

    public sealed class NoPublishedRelease() : ReleaseUpdaterError("No published releases found yet.");

    public sealed class DraftOrPrereleaseIgnored() : ReleaseUpdaterError("Draft and prerelease builds are ignored.");

    public sealed class InvalidVersionTag(string tag)
        : ReleaseUpdaterError($"Release tag '{tag}' is not a valid semantic version.")
    {
        public string Tag { get; } = tag;
    }

    // Windows: wording names the Windows archive.
    public sealed class MissingZipAsset() : ReleaseUpdaterError("Release does not contain a downloadable Windows archive.");

    public sealed class UntrustedDownloadURL(string urlString)
        : ReleaseUpdaterError($"Blocked untrusted download URL: {urlString}")
    {
#pragma warning disable CA1056 // The rejected text, which may not parse as a URL.
        public string UrlString { get; } = urlString;
#pragma warning restore CA1056
    }

    public sealed class ChecksumEntryMissing(string filename)
        : ReleaseUpdaterError($"SHA256SUMS.txt does not contain an entry for {filename}.")
    {
        public string Filename { get; } = filename;
    }

    public sealed class ChecksumMismatch(string expected, string actual)
        : ReleaseUpdaterError("Downloaded archive failed SHA-256 checksum verification.")
    {
        public string Expected { get; } = expected;

        public string Actual { get; } = actual;
    }

    public sealed class ExtractionFailed(string detail)
        : ReleaseUpdaterError($"Failed to unpack update archive: {detail}")
    {
        public string Detail { get; } = detail;
    }

    // Windows: wording names the executable instead of Cue.app.
    public sealed class AppBundleNotFoundInArchive() : ReleaseUpdaterError("The Cue app was not found inside the downloaded archive.");

    public sealed class CodeSignatureInvalid(string detail)
        : ReleaseUpdaterError($"Update failed code signature verification: {detail}")
    {
        public string Detail { get; } = detail;
    }

    public sealed class TeamIdentifierMismatch(string expected, string actual)
        : ReleaseUpdaterError($"Update signing team ({actual}) does not match the installed app ({expected}).")
    {
        public string Expected { get; } = expected;

        public string Actual { get; } = actual;
    }

    public sealed class InstallFailed(string detail)
        : ReleaseUpdaterError($"Failed to install update: {detail}")
    {
        public string Detail { get; } = detail;
    }
}
#pragma warning restore CA1032, CA1034, CA1710

// MARK: - ReleaseUpdater

/// <summary>GitHub Releases parsing and verification helpers; the updater itself is in ReleaseUpdater.cs.</summary>
public sealed partial class ReleaseUpdater
{
    public static IReadOnlySet<string> TrustedDownloadHosts { get; } = new HashSet<string>(StringComparer.Ordinal)
    {
        "github.com",
        "objects.githubusercontent.com",
        "release-assets.githubusercontent.com",
        "codeload.github.com",
    };

    public const string WindowsTagPrefix = "win-";

    // MARK: - Pure Testable Static Helpers

    /// <summary>
    /// Parses a GitHub <c>/releases/latest</c> JSON payload into a verified <see cref="GitHubReleaseInfo"/>.
    /// Ignores draft and prerelease entries, selects the archive asset, attaches optional <c>SHA256SUMS.txt</c>,
    /// and validates all URLs are HTTPS on trusted GitHub hosts.
    /// </summary>
    /// <param name="data">The UTF-8 JSON payload.</param>
    /// <param name="assetPattern">
    /// Windows: a case-insensitive <c>*</c> wildcard the asset name must match (e.g. <c>Cue-*-win-x64*</c>), with no
    /// fallback to other assets. Null keeps the macOS selection (<c>Cue-*-macOS.zip</c>, then any <c>.zip</c>).
    /// </param>
    /// <exception cref="ReleaseUpdaterError">The release is ignored or unsafe.</exception>
    /// <exception cref="JsonException">The payload is not a release object.</exception>
    public static GitHubReleaseInfo ParseRelease(ReadOnlySpan<byte> data, string? assetPattern = null)
    {
        var payload = JsonElement.Parse(data);

        var tagName = RequiredString(payload, "tag_name");
        var htmlURLString = RequiredString(payload, "html_url");
        var name = OptionalString(payload, "name");
        var body = OptionalString(payload, "body");
        var publishedAtString = OptionalString(payload, "published_at");
        var draft = OptionalBool(payload, "draft");
        var prerelease = OptionalBool(payload, "prerelease");
        var assets = Assets(payload);

        if (draft == true || prerelease == true)
        {
            throw new ReleaseUpdaterError.DraftOrPrereleaseIgnored();
        }

        // Windows: releases are tagged "win-v1.2.3" so they never trigger the macOS workflow.
        var versionText = tagName.StartsWith(WindowsTagPrefix, StringComparison.Ordinal) ? tagName[WindowsTagPrefix.Length..] : tagName;
        var version = SemanticVersion.From(versionText) ?? throw new ReleaseUpdaterError.InvalidVersionTag(tagName);
        if (version.IsPrerelease)
        {
            throw new ReleaseUpdaterError.DraftOrPrereleaseIgnored();
        }

        var htmlURL = TrustedURL(htmlURLString);

        var zipAsset = SelectZipAsset(assets, assetPattern) ?? throw new ReleaseUpdaterError.MissingZipAsset();
        var zipURL = TrustedURL(zipAsset.UrlString);

        var checksumAsset = assets.FirstOrDefault(a => string.Equals(a.Name, "SHA256SUMS.txt", StringComparison.OrdinalIgnoreCase));
        var checksumURL = checksumAsset is null ? null : TrustedURL(checksumAsset.UrlString);

        var trimmedTitle = name is null ? "" : SwiftText.TrimWhitespaceAndNewlines(name);

        return new GitHubReleaseInfo(
            TagName: tagName,
            Version: version,
            Title: trimmedTitle.Length == 0 ? tagName : trimmedTitle,
            ReleaseNotes: body ?? "",
            HtmlURL: htmlURL,
            ZipAssetURL: zipURL,
            ZipAssetName: zipAsset.Name,
            ChecksumAssetURL: checksumURL,
            PublishedAt: publishedAtString is null ? null : ParseISO8601Date(publishedAtString));
    }

    /// <summary>Validates that a URL uses HTTPS on a trusted GitHub download host with no embedded credentials or non-standard port.</summary>
    public static bool IsTrustedDownloadURL(Uri url)
    {
        ArgumentNullException.ThrowIfNull(url);
        if (!url.IsAbsoluteUri || url.Scheme != Uri.UriSchemeHttps)
        {
            return false;
        }
        // Windows: System.Uri reads "\" as "/" and drops an empty "user@", so both are refused outright.
        if (url.UserInfo.Length != 0
            || url.OriginalString.Contains('\\', StringComparison.Ordinal)
            || AuthorityRegex().Match(url.OriginalString).Value.Contains('@', StringComparison.Ordinal))
        {
            return false;
        }
        return url.Port == 443 && TrustedDownloadHosts.Contains(url.Host.ToLowerInvariant());
    }

    /// <summary>
    /// Parses standard <c>shasum -a 256</c> / <c>sha256sum</c> text (<c>&lt;64-hex&gt;  &lt;filename&gt;</c>,
    /// <c>&lt;64-hex&gt; *&lt;filename&gt;</c>, or BSD <c>SHA256 (&lt;filename&gt;) = &lt;64-hex&gt;</c>) into a
    /// filename to lowercase-hex map.
    /// </summary>
    public static IReadOnlyDictionary<string, string> ParseSHA256Checksums(string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        const string BsdPrefix = "SHA256 (";
        var result = new Dictionary<string, string>(StringComparer.Ordinal);

        foreach (var rawLine in text.Split(['\n', '\r', '\u000B', '\u000C', '\u0085', '\u2028', '\u2029'], StringSplitOptions.RemoveEmptyEntries))
        {
            var line = rawLine.Trim();
            if (line.Length == 0 || line.StartsWith('#'))
            {
                continue;
            }

            // BSD style: SHA256 (Cue-1.0.0-macOS.zip) = <64-hex>
            var closeParen = line.IndexOf(") = ", StringComparison.Ordinal);
            if (line.StartsWith(BsdPrefix, StringComparison.Ordinal) && closeParen >= 0)
            {
                var bsdName = NormalizeChecksumFilename(line[BsdPrefix.Length..closeParen]);
                var bsdHash = line[(closeParen + ") = ".Length)..].Trim();
                if (bsdName.Length != 0 && IsValidSHA256Hex(bsdHash))
                {
                    result[bsdName] = bsdHash.ToLowerInvariant();
                }
                continue;
            }

            // Standard GNU / shasum style: <64-hex>[ \t]+[*]?<filename>
            var firstSpace = line.AsSpan().IndexOfAny(' ', '\t');
            if (firstSpace < 0)
            {
                continue;
            }
            var hash = line[..firstSpace];
            if (!IsValidSHA256Hex(hash))
            {
                continue;
            }

            var rest = line[firstSpace..].Trim();
            if (rest.StartsWith('*'))
            {
                rest = rest[1..];
            }
            var filename = NormalizeChecksumFilename(rest);
            if (filename.Length != 0)
            {
                result[filename] = hash.ToLowerInvariant();
            }
        }

        return result;
    }

    /// <summary>Streams a file from disk and returns its lowercase SHA-256 hex digest.</summary>
    public static string Sha256Hex(string filePath)
    {
        using var stream = File.OpenRead(filePath);
        return Convert.ToHexStringLower(SHA256.HashData(stream));
    }

    // MARK: - Private Helpers

    private sealed record Asset(string Name, string UrlString);

    private static Uri TrustedURL(string urlString) =>
        Uri.TryCreate(urlString, UriKind.Absolute, out var url) && IsTrustedDownloadURL(url)
            ? url
            : throw new ReleaseUpdaterError.UntrustedDownloadURL(urlString);

    private static Asset? SelectZipAsset(List<Asset> assets, string? assetPattern)
    {
        if (assetPattern is not null)
        {
            // Windows: never fall back, or a Windows client could be handed the macOS archive.
            return assets.FirstOrDefault(a => FileSystemName.MatchesSimpleExpression(assetPattern, a.Name, ignoreCase: true));
        }

        static bool IsZip(Asset a) => a.Name.EndsWith(".zip", StringComparison.OrdinalIgnoreCase);

        // Priority 1: Cue-*-macOS.zip (case-insensitive)
        return assets.FirstOrDefault(a => a.Name.StartsWith("cue-", StringComparison.OrdinalIgnoreCase)
                && a.Name.EndsWith("-macos.zip", StringComparison.OrdinalIgnoreCase))
            // Priority 2: any *-macOS*.zip
            ?? assets.FirstOrDefault(a => a.Name.Contains("macos", StringComparison.OrdinalIgnoreCase) && IsZip(a))
            // Priority 3: first .zip asset
            ?? assets.FirstOrDefault(IsZip);
    }

    private static DateTimeOffset? ParseISO8601Date(string value) =>
        InternetDateTimeRegex().IsMatch(value)
        && DateTimeOffset.TryParse(value, CultureInfo.InvariantCulture, DateTimeStyles.None, out var date)
            ? date
            : null;

    private static bool IsValidSHA256Hex(string value) => value.Length == 64 && value.All(char.IsAsciiHexDigit);

    private static string NormalizeChecksumFilename(string raw)
    {
        var cleaned = SwiftText.TrimWhitespaceAndNewlines(raw);
        while (cleaned.StartsWith("./", StringComparison.Ordinal))
        {
            cleaned = cleaned[2..];
        }
        return cleaned;
    }

    // Swift Decodable semantics: required keys throw; optional keys accept absent or null; wrong types throw.
    private static string RequiredString(JsonElement element, string key) =>
        OptionalString(element, key) ?? throw new JsonException($"Missing key '{key}'.");

    private static string? OptionalString(JsonElement element, string key)
    {
        if (!TryGetNonNull(element, key, out var value))
        {
            return null;
        }
        return value.ValueKind == JsonValueKind.String ? value.GetString() : throw new JsonException($"'{key}' is not a string.");
    }

    private static bool? OptionalBool(JsonElement element, string key)
    {
        if (!TryGetNonNull(element, key, out var value))
        {
            return null;
        }
        return value.ValueKind is JsonValueKind.True or JsonValueKind.False
            ? value.GetBoolean()
            : throw new JsonException($"'{key}' is not a boolean.");
    }

    private static List<Asset> Assets(JsonElement payload)
    {
        if (!TryGetNonNull(payload, "assets", out var value))
        {
            return [];
        }
        if (value.ValueKind != JsonValueKind.Array)
        {
            throw new JsonException("'assets' is not an array.");
        }
        return [.. value.EnumerateArray().Select(a => new Asset(RequiredString(a, "name"), RequiredString(a, "browser_download_url")))];
    }

    private static bool TryGetNonNull(JsonElement element, string key, out JsonElement value)
    {
        if (element.ValueKind != JsonValueKind.Object)
        {
            throw new JsonException("Expected a JSON object.");
        }
        return element.TryGetProperty(key, out value) && value.ValueKind != JsonValueKind.Null;
    }

    [GeneratedRegex(@"^\s*[A-Za-z][A-Za-z0-9+.\-]*://[^/?#]*", RegexOptions.CultureInvariant)]
    private static partial Regex AuthorityRegex();

    [GeneratedRegex(@"\A\d{4}-\d{2}-\d{2}T\d{2}:\d{2}:\d{2}(\.\d+)?(Z|[+-]\d{2}:?\d{2})\z", RegexOptions.CultureInvariant)]
    private static partial Regex InternetDateTimeRegex();
}
