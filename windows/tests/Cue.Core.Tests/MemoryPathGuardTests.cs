// Windows-only hardening tests for MarkdownMemoryStore.ValidatedFileURL (plan 013).
// No Swift counterpart: these cover the Windows escape routes that the POSIX guard upstream does not
// (drive letters, UNC, alternate data streams, reserved device names, trailing dots/spaces, junctions).

using System.Diagnostics;
using Cue.Core.Memory;

namespace Cue.Core.Tests;

public sealed class MemoryPathGuardTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "cue-tests", Guid.NewGuid().ToString("N"));
    private readonly string _vault;

    public MemoryPathGuardTests()
    {
        _vault = Path.Combine(_root, "vault");
        Directory.CreateDirectory(_vault);
        Directory.CreateDirectory(Path.Combine(_vault, "people"));
        Directory.CreateDirectory(Path.Combine(_vault, "orgs"));
    }

    public void Dispose()
    {
        try
        {
            // Junctions must be removed as links, never recursed into (that would delete the outside target's files).
            foreach (var dir in Directory.EnumerateDirectories(_root, "*", SearchOption.AllDirectories).ToList())
            {
                var info = new DirectoryInfo(dir);
                if (info.Exists && info.Attributes.HasFlag(FileAttributes.ReparsePoint))
                {
                    info.Delete();
                }
            }
            Directory.Delete(_root, recursive: true);
        }
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }
    }

    [Theory(DisplayName = "Windows path guard rejects drive, UNC, ADS, device-name, trailing-dot and traversal paths")]
    // Swift rules (traversal, absolute, home, backslash, control chars)
    [InlineData("../../etc/passwd")]
    [InlineData("People/../../x.md")]
    [InlineData("people/./x.md")]
    [InlineData("people/..")]
    [InlineData("~/.ssh/x")]
    [InlineData("/etc/x")]
    [InlineData("people/bad\u0001.md")]
    [InlineData("   ")]
    // Rule 1: any colon (drive letters, drive-relative paths, alternate data streams)
    [InlineData("C:/x.md")]
    [InlineData("c:x.md")]
    [InlineData("people/a.md:ads")]
    [InlineData("people/a.md::$DATA")]
    [InlineData("MEMORY.md:Zone.Identifier")]
    // Rule 2: UNC, device and extended-length prefixes; any backslash
    [InlineData("\\\\srv\\share\\x.md")]
    [InlineData("//srv/share/x.md")]
    [InlineData("\\\\?\\C:\\x.md")]
    [InlineData("\\\\.\\PhysicalDrive0")]
    [InlineData("people\\..\\..\\x.md")]
    [InlineData("people\\x.md")]
    // Rule 3: reserved device names, any case, with or without extension
    [InlineData("people/CON.md")]
    [InlineData("people/con")]
    [InlineData("people/nul.txt")]
    [InlineData("people/COM1.md")]
    [InlineData("people/lpt9.tar.gz")]
    [InlineData("people/Aux")]
    [InlineData("PRN/x.md")]
    [InlineData("people/COM\u00B9.md")]
    [InlineData("people/lpt\u00B3")]
    [InlineData("people/con .md")]
    [InlineData("people/CONIN$")]
    // Rule 4: trailing dot or space; reserved characters
    [InlineData("people/x.md.")]
    [InlineData("people/x.md ")]
    [InlineData("people./x.md")]
    [InlineData("people /x.md")]
    [InlineData("people/...")]
    [InlineData("people/a|b.md")]
    [InlineData("people/a<b.md")]
    [InlineData("people/a>b.md")]
    [InlineData("people/a\"b.md")]
    [InlineData("people/a?.md")]
    [InlineData("people/*.md")]
    public void RejectsUnsafePaths(string unsafePath)
    {
        var store = new MarkdownMemoryStore(_vault);
        var error = Assert.Throws<MemoryStoreError>(() => store.ValidatedFileURL(unsafePath));
        Assert.Equal(MemoryStoreErrorKind.PathTraversalBlocked, error.Kind);
        Assert.Equal(unsafePath, error.BlockedPath);
    }

    [Theory(DisplayName = "Windows path guard accepts ordinary vault paths and keeps them inside the root")]
    [InlineData("people/priya-nair.md")]
    [InlineData("orgs/acme.md")]
    [InlineData("topics/soc-2-type-ii.md")]
    [InlineData("MEMORY.md")]
    [InlineData("vocabulary.md")]
    [InlineData(".cue-memory-meta.json")]
    [InlineData("people/new-folder/deep.md")]
    [InlineData("people/console.md")]
    [InlineData("people/com10.md")]
    [InlineData("people/nul-ish.md")]
    public void AcceptsSafePaths(string safePath)
    {
        var store = new MarkdownMemoryStore(_vault);
        var resolved = store.ValidatedFileURL(safePath);
        var expected = Path.GetFullPath(Path.Combine(_vault, safePath.Replace('/', Path.DirectorySeparatorChar)));
        Assert.Equal(expected, resolved, ignoreCase: true);
        Assert.StartsWith(Path.GetFullPath(_vault) + Path.DirectorySeparatorChar, resolved, StringComparison.OrdinalIgnoreCase);
    }

    [Fact(DisplayName = "Containment is case-insensitive: a differently cased vault root still validates")]
    public void ContainmentIsCaseInsensitive()
    {
        var store = new MarkdownMemoryStore(_vault.ToUpperInvariant());
        var resolved = store.ValidatedFileURL("people/priya-nair.md");
        Assert.EndsWith(Path.Combine("people", "priya-nair.md"), resolved, StringComparison.OrdinalIgnoreCase);
    }

    [Fact(DisplayName = "Writes through a junction that points outside the vault are rejected")]
    public void JunctionOutsideVaultIsRejected()
    {
        var outside = Path.Combine(_root, "outside");
        Directory.CreateDirectory(outside);
        var link = Path.Combine(_vault, "people", "link");
        CreateJunction(link, outside);

        var store = new MarkdownMemoryStore(_vault);
        var error = Assert.Throws<MemoryStoreError>(() => store.ValidatedFileURL("people/link/evil.md"));
        Assert.Equal(MemoryStoreErrorKind.PathTraversalBlocked, error.Kind);

        // The junction directory itself resolves outside the vault too.
        Assert.Throws<MemoryStoreError>(() => store.ValidatedFileURL("people/link"));

        // A patch whose resolved entity path would traverse the junction can never write outside.
        Assert.Empty(Directory.EnumerateFileSystemEntries(outside));
    }

    [Fact(DisplayName = "A junction that stays inside the vault is allowed")]
    public void JunctionInsideVaultIsAllowed()
    {
        var inside = Path.Combine(_vault, "orgs", "archive");
        Directory.CreateDirectory(inside);
        var link = Path.Combine(_vault, "people", "alias");
        CreateJunction(link, inside);

        var store = new MarkdownMemoryStore(_vault);
        var resolved = store.ValidatedFileURL("people/alias/x.md");
        Assert.EndsWith(Path.Combine("people", "alias", "x.md"), resolved, StringComparison.OrdinalIgnoreCase);
    }

    [Fact(DisplayName = "A vault root reached through a junction validates against its resolved target")]
    public void VaultRootBehindJunctionStillValidates()
    {
        var rootLink = Path.Combine(_root, "vault-link");
        CreateJunction(rootLink, _vault);

        var store = new MarkdownMemoryStore(rootLink);
        var resolved = store.ValidatedFileURL("people/priya-nair.md");
        Assert.StartsWith(Path.GetFullPath(rootLink) + Path.DirectorySeparatorChar, resolved, StringComparison.OrdinalIgnoreCase);

        var outside = Path.Combine(_root, "outside2");
        Directory.CreateDirectory(outside);
        CreateJunction(Path.Combine(_vault, "people", "escape"), outside);
        Assert.Throws<MemoryStoreError>(() => store.ValidatedFileURL("people/escape/x.md"));
    }

    [Fact(DisplayName = "ApplyPatch refuses to write an entity file through an outside junction")]
    public void ApplyPatchCannotWriteThroughOutsideJunction()
    {
        var outside = Path.Combine(_root, "outside3");
        Directory.CreateDirectory(outside);
        // Replace the whole people/ folder with a junction to the outside directory.
        Directory.Delete(Path.Combine(_vault, "people"));
        CreateJunction(Path.Combine(_vault, "people"), outside);

        var store = new MarkdownMemoryStore(_vault);
        var patch = new MemoryPatch(entities: new MemoryEntityUpdate[]
        {
            new(MemoryEntityKind.Person, "Priya Nair", facts: new MemoryFactUpdate[] { new("Leads platform", sourceSpeaker: "you") }),
        });
        var error = Assert.Throws<MemoryStoreError>(() => store.ApplyPatch(patch, callTitle: "Junction"));
        Assert.Equal(MemoryStoreErrorKind.PathTraversalBlocked, error.Kind);
        Assert.Empty(Directory.EnumerateFileSystemEntries(outside));
    }

    /// <summary>
    /// Creates an NTFS junction with <c>mklink /J</c>. Junctions (unlike symbolic links) need neither
    /// administrator rights nor Developer Mode, so a failure here is a real environment problem and fails the test.
    /// </summary>
    private static void CreateJunction(string link, string target)
    {
        var psi = new ProcessStartInfo("cmd.exe")
        {
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true,
        };
        psi.ArgumentList.Add("/c");
        psi.ArgumentList.Add("mklink");
        psi.ArgumentList.Add("/J");
        psi.ArgumentList.Add(link);
        psi.ArgumentList.Add(target);
        using var process = Process.Start(psi)!;
        var stdout = process.StandardOutput.ReadToEnd();
        var stderr = process.StandardError.ReadToEnd();
        process.WaitForExit();
        Assert.True(
            process.ExitCode == 0 && Directory.Exists(link),
            $"mklink /J failed (exit {process.ExitCode}); junction tests need an NTFS temp directory. {stdout} {stderr}");
    }
}
