// Windows replacement for the macOS path APIs used by macos/Sources/CueCore
// (FileManager.homeDirectoryForCurrentUser, NSFullUserName). Not a ported file.
// This is the only place in Cue.Core that may call Environment.GetFolderPath.

namespace Cue.Core.Platform;

/// <summary>
/// Well-known user folders and identity, as overridable providers so tests and
/// <c>Cue.Platform.Windows</c> can replace them.
/// </summary>
public static class CuePaths
{
    /// <summary>The user's profile folder (<c>%USERPROFILE%</c>).</summary>
    public static Func<string> Home { get; set; } =
        () => Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);

    /// <summary>The user's Documents folder. Follows OneDrive Known Folder redirection.</summary>
    public static Func<string> Documents { get; set; } =
        () => Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments);

    /// <summary><c>%LOCALAPPDATA%</c>.</summary>
    public static Func<string> LocalAppData { get; set; } =
        () => Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);

    /// <summary><c>%APPDATA%</c> (roaming).</summary>
    public static Func<string> AppData { get; set; } =
        () => Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);

    /// <summary>
    /// Cue's log folder (macOS <c>~/Library/Logs/Cue</c>). Defaults to <c>%LOCALAPPDATA%\Cue\Logs</c>.
    /// </summary>
    public static Func<string> Logs { get; set; } = () => Path.Combine(LocalAppData(), "Cue", "Logs");

    /// <summary>
    /// The user's full name. Defaults to the account name; <c>Cue.Platform.Windows</c>
    /// overrides it with the display name.
    /// </summary>
    public static Func<string> UserFullName { get; set; } = () => Environment.UserName;

    /// <summary>Expands a leading <c>~</c>, <c>~/</c>, or <c>~\</c> against <see cref="Home"/>.</summary>
    public static string ExpandTilde(string path)
    {
        ArgumentNullException.ThrowIfNull(path);
        if (path == "~")
        {
            return Home();
        }
        return path.StartsWith("~/", StringComparison.Ordinal) || path.StartsWith(@"~\", StringComparison.Ordinal)
            ? Path.Join(Home(), path[2..])
            : path;
    }
}
