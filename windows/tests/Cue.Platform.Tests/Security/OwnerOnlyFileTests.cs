using System.Security.AccessControl;
using System.Security.Principal;
using Cue.Platform.Windows.Security;

namespace Cue.Platform.Tests.Security;

public sealed class OwnerOnlyFileTests : IDisposable
{
    private readonly string _directory = Directory.CreateTempSubdirectory("cue-acl-").FullName;

    [Fact]
    public void OwnerOnlyFileHasSingleUserAce()
    {
        var path = Path.Combine(_directory, "trace.log");

        using (var stream = OwnerOnlyFile.Create(path))
        {
            stream.WriteByte(1);
        }

        AssertSingleUserAce(path);
        Assert.Equal(1, new FileInfo(path).Length);
    }

    [Fact]
    public void NarrowsAndTruncatesAnExistingFile()
    {
        var path = Path.Combine(_directory, "existing.log");
        File.WriteAllText(path, "old content with an inherited DACL");

        using (OwnerOnlyFile.Create(path))
        {
        }

        AssertSingleUserAce(path);
        Assert.Equal(0, new FileInfo(path).Length);
    }

    public void Dispose() => Directory.Delete(_directory, recursive: true);

    private static void AssertSingleUserAce(string path)
    {
        var security = new FileInfo(path).GetAccessControl();
        var rules = security.GetAccessRules(includeExplicit: true, includeInherited: true, typeof(SecurityIdentifier));
        var rule = Assert.IsType<FileSystemAccessRule>(Assert.Single(rules.Cast<AuthorizationRule>()));
        using var identity = WindowsIdentity.GetCurrent();

        Assert.True(security.AreAccessRulesProtected);
        Assert.Equal(identity.User, rule.IdentityReference);
        Assert.Equal(AccessControlType.Allow, rule.AccessControlType);
        Assert.Equal(FileSystemRights.FullControl, rule.FileSystemRights);
    }
}
