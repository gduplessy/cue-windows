// Windows replacement for the POSIX 0600 mode macos/Sources/CueCore sets on LLM trace files (plan 021).

using System.Security.AccessControl;
using System.Security.Principal;

namespace Cue.Platform.Windows.Security;

/// <summary>Files only the current user can access: a protected DACL with a single full-control entry.</summary>
public static class OwnerOnlyFile
{
    /// <summary>
    /// Creates or truncates <paramref name="path"/> and returns a writable stream. The DACL is in place before
    /// any byte is written, also when the file already existed with a wider one.
    /// </summary>
    public static FileStream Create(string path)
    {
        ArgumentException.ThrowIfNullOrEmpty(path);
        var security = CurrentUserOnly();
        var file = new FileInfo(path);
        if (file.Exists)
        {
            // Opening an existing file keeps its old DACL, so replace it first.
            file.SetAccessControl(security);
        }
        return file.Create(
            FileMode.Create,
            FileSystemRights.Write | FileSystemRights.Read,
            FileShare.ReadWrite | FileShare.Delete,
            bufferSize: 4096,
            FileOptions.None,
            security);
    }

    private static FileSecurity CurrentUserOnly()
    {
        using var identity = WindowsIdentity.GetCurrent();
        var user = identity.User ?? throw new UnauthorizedAccessException("The current Windows user has no SID.");
        var security = new FileSecurity();
        security.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
        security.AddAccessRule(new FileSystemAccessRule(user, FileSystemRights.FullControl, AccessControlType.Allow));
        return security;
    }
}
