// Ported from macos/Tests/CueCoreTests/ReleaseUpdaterTests.swift @ upstream 3c93cab
// Plan 014: the pure release logic (Swift lines 10-374). Plan 024 ports the checkForUpdates tests (lines 395, 439).

using System.Text;
using Cue.Core.Updates;

namespace Cue.Core.Tests;

public partial class ReleaseUpdaterTests
{
    private static GitHubReleaseInfo Parse(string json, string? assetPattern = null) =>
        ReleaseUpdater.ParseRelease(Encoding.UTF8.GetBytes(json), assetPattern);

    // MARK: - SemanticVersion

    [Fact(DisplayName = "SemanticVersion parses standard, v-prefixed, two-part, and prerelease strings")]
    public void SemanticVersionParsing()
    {
        var plain = SemanticVersion.From("1.0.0");
        Assert.Equal(new SemanticVersion(major: 1, minor: 0, patch: 0), plain);
        Assert.False(plain?.IsPrerelease);
        Assert.Equal("1.0.0", plain?.ToString());

        var vPrefixed = SemanticVersion.From("v1.2.3");
        Assert.Equal(new SemanticVersion(major: 1, minor: 2, patch: 3), vPrefixed);
        Assert.False(vPrefixed?.IsPrerelease);
        Assert.Equal("1.2.3", vPrefixed?.ToString());

        var upperV = SemanticVersion.From("  V2.10.4  ");
        Assert.Equal(new SemanticVersion(major: 2, minor: 10, patch: 4), upperV);

        var twoPart = SemanticVersion.From("1.4");
        Assert.Equal(new SemanticVersion(major: 1, minor: 4, patch: 0), twoPart);
        Assert.Equal("1.4.0", twoPart?.ToString());

        var prerelease = SemanticVersion.From("1.2.3-beta.1");
        Assert.Equal(new SemanticVersion(major: 1, minor: 2, patch: 3, prerelease: "beta.1"), prerelease);
        Assert.True(prerelease?.IsPrerelease);
        Assert.Equal("1.2.3-beta.1", prerelease?.ToString());

        var withBuildMeta = SemanticVersion.From("v1.2.3-rc.2+20261130");
        Assert.Equal(new SemanticVersion(major: 1, minor: 2, patch: 3, prerelease: "rc.2"), withBuildMeta);
        Assert.True(withBuildMeta?.IsPrerelease);

        // Invalid strings
        Assert.Null(SemanticVersion.From(""));
        Assert.Null(SemanticVersion.From("v"));
        Assert.Null(SemanticVersion.From("1"));
        Assert.Null(SemanticVersion.From("1.2.3.4"));
        Assert.Null(SemanticVersion.From("1.2.x"));
        Assert.Null(SemanticVersion.From("-1.0.0"));
        Assert.Null(SemanticVersion.From("1.2.3-"));
        Assert.Null(SemanticVersion.From("1.2.3+"));
        Assert.Null(SemanticVersion.From("1.2.3-beta..1"));
        Assert.Null(SemanticVersion.From("not-a-version"));
    }

    [Fact(DisplayName = "SemanticVersion compares major, minor, patch, and prerelease precedence accurately")]
    public void SemanticVersionComparison()
    {
        static SemanticVersion Require(string raw)
        {
            var version = SemanticVersion.From(raw);
            Assert.NotNull(version);
            return version;
        }

        var v100 = Require("1.0.0");
        var v101 = Require("1.0.1");
        var v110 = Require("1.1.0");
        var v1100 = Require("1.10.0");
        var v200 = Require("2.0.0");

        Assert.True(v100 < v101);
        Assert.True(v101 < v110);
        Assert.True(v110 < v1100);
        Assert.True(v1100 < v200);
        var same = Require("1.0.0");
        Assert.False(v100 < same);

        // Prerelease precedence (SemVer 2.0.0)
        var alpha = Require("1.2.3-alpha");
        var alpha1 = Require("1.2.3-alpha.1");
        var alphaBeta = Require("1.2.3-alpha.beta");
        var beta = Require("1.2.3-beta");
        var beta2 = Require("1.2.3-beta.2");
        var beta11 = Require("1.2.3-beta.11");
        var rc1 = Require("1.2.3-rc.1");
        var stable = Require("1.2.3");

        Assert.True(alpha < alpha1);
        Assert.True(alpha1 < alphaBeta);
        Assert.True(alphaBeta < beta);
        Assert.True(beta < beta2);
        Assert.True(beta2 < beta11);
        Assert.True(beta11 < rc1);
        Assert.True(rc1 < stable);
        Assert.False(stable < rc1);
    }

    // MARK: - parseRelease

    [Fact(DisplayName = "parseRelease selects Cue-*-macOS.zip and SHA256SUMS.txt from multi-asset payload")]
    public void ParseReleaseSelectsPreferredAssets()
    {
        const string json = """
        {
          "tag_name": "v1.3.0",
          "name": "Cue 1.3.0",
          "body": "Faster transcription and auto-updates.",
          "html_url": "https://github.com/maccman/cue/releases/tag/v1.3.0",
          "draft": false,
          "prerelease": false,
          "published_at": "2026-11-30T12:00:00Z",
          "assets": [
            {
              "name": "Cue-source-backup.zip",
              "browser_download_url": "https://github.com/maccman/cue/releases/download/v1.3.0/Cue-source-backup.zip"
            },
            {
              "name": "Cue-1.3.0-macOS.zip",
              "browser_download_url": "https://github.com/maccman/cue/releases/download/v1.3.0/Cue-1.3.0-macOS.zip"
            },
            {
              "name": "SHA256SUMS.txt",
              "browser_download_url": "https://github.com/maccman/cue/releases/download/v1.3.0/SHA256SUMS.txt"
            }
          ]
        }
        """;

        var release = Parse(json);
        Assert.Equal("v1.3.0", release.TagName);
        Assert.Equal(new SemanticVersion(major: 1, minor: 3, patch: 0), release.Version);
        Assert.Equal("Cue 1.3.0", release.Title);
        Assert.Equal("Faster transcription and auto-updates.", release.ReleaseNotes);
        Assert.Equal("https://github.com/maccman/cue/releases/tag/v1.3.0", release.HtmlURL.AbsoluteUri);
        Assert.Equal("Cue-1.3.0-macOS.zip", release.ZipAssetName);
        Assert.Equal("https://github.com/maccman/cue/releases/download/v1.3.0/Cue-1.3.0-macOS.zip", release.ZipAssetURL.AbsoluteUri);
        Assert.Equal("https://github.com/maccman/cue/releases/download/v1.3.0/SHA256SUMS.txt", release.ChecksumAssetURL?.AbsoluteUri);
        Assert.NotNull(release.PublishedAt);
    }

    [Fact(DisplayName = "parseRelease falls back to generic .zip asset and handles missing SHA256SUMS.txt")]
    public void ParseReleaseFallbackZipAsset()
    {
        const string json = """
        {
          "tag_name": "v1.1.0",
          "name": "",
          "body": null,
          "html_url": "https://github.com/maccman/cue/releases/tag/v1.1.0",
          "draft": false,
          "prerelease": false,
          "assets": [
            {
              "name": "Cue.dmg",
              "browser_download_url": "https://github.com/maccman/cue/releases/download/v1.1.0/Cue.dmg"
            },
            {
              "name": "Cue-universal.zip",
              "browser_download_url": "https://release-assets.githubusercontent.com/files/Cue-universal.zip"
            }
          ]
        }
        """;

        var release = Parse(json);
        Assert.Equal("v1.1.0", release.Title);
        Assert.Equal("", release.ReleaseNotes);
        Assert.Equal("Cue-universal.zip", release.ZipAssetName);
        Assert.Null(release.ChecksumAssetURL);
    }

    [Fact(DisplayName = "parseRelease ignores drafts, prereleases, and prerelease version tags")]
    public void ParseReleaseFiltersDraftsAndPrereleases()
    {
        const string draftJSON = """
        {
          "tag_name": "v2.0.0",
          "html_url": "https://github.com/maccman/cue/releases/tag/v2.0.0",
          "draft": true,
          "prerelease": false,
          "assets": [
            {
              "name": "Cue-2.0.0-macOS.zip",
              "browser_download_url": "https://github.com/maccman/cue/releases/download/v2.0.0/Cue-2.0.0-macOS.zip"
            }
          ]
        }
        """;
        Assert.Throws<ReleaseUpdaterError.DraftOrPrereleaseIgnored>(() => Parse(draftJSON));

        const string prereleaseFlagJSON = """
        {
          "tag_name": "v2.0.0",
          "html_url": "https://github.com/maccman/cue/releases/tag/v2.0.0",
          "draft": false,
          "prerelease": true,
          "assets": [
            {
              "name": "Cue-2.0.0-macOS.zip",
              "browser_download_url": "https://github.com/maccman/cue/releases/download/v2.0.0/Cue-2.0.0-macOS.zip"
            }
          ]
        }
        """;
        Assert.Throws<ReleaseUpdaterError.DraftOrPrereleaseIgnored>(() => Parse(prereleaseFlagJSON));

        const string prereleaseTagJSON = """
        {
          "tag_name": "v2.0.0-beta.1",
          "html_url": "https://github.com/maccman/cue/releases/tag/v2.0.0-beta.1",
          "draft": false,
          "prerelease": false,
          "assets": [
            {
              "name": "Cue-2.0.0-beta.1-macOS.zip",
              "browser_download_url": "https://github.com/maccman/cue/releases/download/v2.0.0-beta.1/Cue-2.0.0-beta.1-macOS.zip"
            }
          ]
        }
        """;
        Assert.Throws<ReleaseUpdaterError.DraftOrPrereleaseIgnored>(() => Parse(prereleaseTagJSON));
    }

    [Fact(DisplayName = "parseRelease rejects missing zip asset and untrusted asset URLs")]
    public void ParseReleaseValidationErrors()
    {
        const string missingZipJSON = """
        {
          "tag_name": "v1.4.0",
          "html_url": "https://github.com/maccman/cue/releases/tag/v1.4.0",
          "draft": false,
          "prerelease": false,
          "assets": [
            {
              "name": "SHA256SUMS.txt",
              "browser_download_url": "https://github.com/maccman/cue/releases/download/v1.4.0/SHA256SUMS.txt"
            }
          ]
        }
        """;
        Assert.Throws<ReleaseUpdaterError.MissingZipAsset>(() => Parse(missingZipJSON));

        const string untrustedZipJSON = """
        {
          "tag_name": "v1.4.0",
          "html_url": "https://github.com/maccman/cue/releases/tag/v1.4.0",
          "draft": false,
          "prerelease": false,
          "assets": [
            {
              "name": "Cue-1.4.0-macOS.zip",
              "browser_download_url": "https://downloads.untrusted.example/Cue-1.4.0-macOS.zip"
            }
          ]
        }
        """;
        var untrustedZip = Assert.Throws<ReleaseUpdaterError.UntrustedDownloadURL>(() => Parse(untrustedZipJSON));
        Assert.Equal("https://downloads.untrusted.example/Cue-1.4.0-macOS.zip", untrustedZip.UrlString);

        const string httpChecksumJSON = """
        {
          "tag_name": "v1.4.0",
          "html_url": "https://github.com/maccman/cue/releases/tag/v1.4.0",
          "draft": false,
          "prerelease": false,
          "assets": [
            {
              "name": "Cue-1.4.0-macOS.zip",
              "browser_download_url": "https://github.com/maccman/cue/releases/download/v1.4.0/Cue-1.4.0-macOS.zip"
            },
            {
              "name": "SHA256SUMS.txt",
              "browser_download_url": "http://github.com/maccman/cue/releases/download/v1.4.0/SHA256SUMS.txt"
            }
          ]
        }
        """;
        var httpChecksum = Assert.Throws<ReleaseUpdaterError.UntrustedDownloadURL>(() => Parse(httpChecksumJSON));
        Assert.Equal("http://github.com/maccman/cue/releases/download/v1.4.0/SHA256SUMS.txt", httpChecksum.UrlString);
    }

    // MARK: - Trusted URL Validation

    [Fact(DisplayName = "isTrustedDownloadURL allows trusted HTTPS GitHub hosts and blocks HTTP or untrusted domains")]
    public void TrustedDownloadURLValidation()
    {
        string[] allowed =
        [
            "https://github.com/maccman/cue/releases/download/v1.0.0/Cue-1.0.0-macOS.zip",
            "https://GITHUB.COM/maccman/cue/releases/tag/v1.0.0",
            "https://objects.githubusercontent.com/github-production-release-asset/12345/Cue.zip",
            "https://release-assets.githubusercontent.com/github-production-release-asset/12345/Cue.zip",
            "https://codeload.github.com/maccman/cue/zip/refs/tags/v1.0.0",
            "https://github.com:443/maccman/cue/releases/download/v1.0.0/Cue.zip",
        ];
        foreach (var raw in allowed)
        {
            Assert.True(ReleaseUpdater.IsTrustedDownloadURL(new Uri(raw)), $"Expected trusted URL: {raw}");
        }

        string[] blocked =
        [
            "http://github.com/maccman/cue/releases/download/v1.0.0/Cue-1.0.0-macOS.zip",
            "http://objects.githubusercontent.com/Cue.zip",
            "https://evil.example.com/Cue.zip",
            "https://github.com.evil.example/Cue.zip",
            "https://notgithub.com/Cue.zip",
            "https://api.github.com/repos/maccman/cue/releases/latest",
            "https://user@github.com/maccman/cue/releases/download/v1.0.0/Cue.zip",
            "https://github.com:8443/maccman/cue/releases/download/v1.0.0/Cue.zip",
            "file:///Applications/Cue.app",
            "ftp://github.com/Cue.zip",
        ];
        foreach (var raw in blocked)
        {
            Assert.False(ReleaseUpdater.IsTrustedDownloadURL(new Uri(raw)), $"Expected blocked URL: {raw}");
        }
    }

    // MARK: - SHA-256 Parsing & Hashing

    [Fact(DisplayName = "parseSHA256Checksums parses GNU, binary, BSD, and normalized filename formats")]
    public void ParseSHA256ChecksumsFormats()
    {
        var digestA = new string('a', 64);
        var digestB = new string('B', 64);
        const string digestC = "0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef";

        var text = $"""
        # Release checksums
        {digestA}  Cue-1.2.0-macOS.zip
        {digestB} *./Cue-1.2.0-arm64.zip
        SHA256 (Cue-1.2.0-universal.zip) = {digestC}
        not-a-valid-hash  ignored.zip
        zzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzz  nonhex.zip
        """;

        var parsed = ReleaseUpdater.ParseSHA256Checksums(text);
        Assert.Equal(3, parsed.Count);
        Assert.Equal(digestA, parsed["Cue-1.2.0-macOS.zip"]);
        Assert.Equal(digestB.ToLowerInvariant(), parsed["Cue-1.2.0-arm64.zip"]);
        Assert.Equal(digestC, parsed["Cue-1.2.0-universal.zip"]);
        Assert.False(parsed.ContainsKey("ignored.zip"));
        Assert.False(parsed.ContainsKey("nonhex.zip"));
    }

    [Fact(DisplayName = "sha256Hex computes exact SHA-256 digests for files on disk")]
    public void Sha256HexFileDigest()
    {
        var tempDir = Directory.CreateTempSubdirectory("CueUpdaterHashTests-").FullName;
        try
        {
            var emptyFile = Path.Combine(tempDir, "empty.bin");
            File.WriteAllBytes(emptyFile, []);
            Assert.Equal("e3b0c44298fc1c149afbf4c8996fb92427ae41e4649b934ca495991b7852b855", ReleaseUpdater.Sha256Hex(emptyFile));

            var abcFile = Path.Combine(tempDir, "abc.txt");
            File.WriteAllBytes(abcFile, "abc"u8.ToArray());
            Assert.Equal("ba7816bf8f01cfea414140de5dae2223b00361a396177a9cb410ff61f20015ad", ReleaseUpdater.Sha256Hex(abcFile));
        }
        finally
        {
            Directory.Delete(tempDir, recursive: true);
        }
    }

    // MARK: - Codesign & Bundle Helpers

    [Fact(DisplayName = "parseTeamIdentifier extracts Developer ID TeamIdentifier and ignores unsigned builds", Skip = "macOS codesign/app bundle")]
    public void ParseTeamIdentifierBehavior()
    {
        // Windows: signer verification is Authenticode (plan 024).
    }

    [Fact(DisplayName = "canReplaceAppBundle verifies writable .app bundles and rejects non-app or translocated paths", Skip = "macOS codesign/app bundle")]
    public void CanReplaceAppBundleChecks()
    {
        // Windows: installation is handled by the installer framework (plan 024).
    }

    // MARK: - Windows-specific

    [Fact(DisplayName = "parseRelease with an asset pattern selects only matching Windows assets")]
    public void ParseReleaseAssetPatternNeverFallsBack()
    {
        const string json = """
        {
          "tag_name": "v1.5.0",
          "html_url": "https://github.com/gduplessy/cue-windows/releases/tag/v1.5.0",
          "published_at": "2026-12-01T08:30:00.123+02:00",
          "assets": [
            { "name": "Cue-1.5.0-macOS.zip", "browser_download_url": "https://github.com/x/y/releases/download/v1.5.0/Cue-1.5.0-macOS.zip" },
            { "name": "cue-1.5.0-WIN-x64.zip", "browser_download_url": "https://github.com/x/y/releases/download/v1.5.0/cue-1.5.0-WIN-x64.zip" }
          ]
        }
        """;

        var release = Parse(json, "Cue-*-win-x64*");
        Assert.Equal("cue-1.5.0-WIN-x64.zip", release.ZipAssetName);
        Assert.Equal(new DateTimeOffset(2026, 12, 1, 8, 30, 0, 123, TimeSpan.FromHours(2)), release.PublishedAt);

        Assert.Throws<ReleaseUpdaterError.MissingZipAsset>(() => Parse(json, "Cue-*-win-arm64*"));
    }

    [Fact(DisplayName = "isTrustedDownloadURL blocks backslash, empty-credential and trailing-dot spellings")]
    public void TrustedDownloadURLBlocksWindowsParsingQuirks()
    {
        string[] blocked =
        [
            "https://github.com\\@evil.example/Cue.zip",
            "https://github.com\\Cue.zip",
            "https://@github.com/Cue.zip",
            "https://github.com./Cue.zip",
        ];
        foreach (var raw in blocked)
        {
            Assert.False(
                Uri.TryCreate(raw, UriKind.Absolute, out var url) && ReleaseUpdater.IsTrustedDownloadURL(url),
                $"Expected blocked URL: {raw}");
        }
    }
}
