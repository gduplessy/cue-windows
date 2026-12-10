// Windows replacement for NSWorkspace.shared.open in macos/Sources/CueApp (plan 021). Only folders and files Cue owns or
// the user chose are opened here; model-provided links are plan 022's boundary.

using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using Cue.Core.Logging;

namespace Cue.App.Services;

public static class ShellOpener
{
    /// <summary>The path as one <c>explorer.exe</c> argument. Quoted always: explorer splits on commas.</summary>
    public static string ExplorerArgument(string path)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        var full = Path.GetFullPath(path);
        if (full.Contains('"', StringComparison.Ordinal))
        {
            throw new ArgumentException("Path contains a quote.", nameof(path));
        }
        return $"\"{Path.TrimEndingDirectorySeparator(full)}\"";
    }

    /// <summary>Opens a folder, creating it first when asked. A file at that path is never opened.</summary>
    public static void OpenFolder(string path, bool createIfMissing = true) => Try(() =>
    {
        if (createIfMissing)
        {
            Directory.CreateDirectory(path);
        }
        if (Directory.Exists(path))
        {
            Explore(path);
        }
    });

    /// <summary>Opens a text file Cue wrote (log, MEMORY.md) in its default application.</summary>
    public static void OpenDocument(string path) => Try(() =>
    {
        if (File.Exists(path))
        {
            Explore(path);
        }
    });

    /// <summary>Fixed <c>https:</c> and <c>ms-settings:</c> addresses only.</summary>
    public static void OpenAddress(string address) => Try(() =>
    {
        var uri = new Uri(address);
        if (uri.Scheme != Uri.UriSchemeHttps && uri.Scheme != "ms-settings")
        {
            throw new ArgumentException("Unsupported address scheme.", nameof(address));
        }
        using var process = Process.Start(new ProcessStartInfo(uri.AbsoluteUri) { UseShellExecute = true });
    });

    private static void Explore(string path)
    {
        var explorer = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "explorer.exe");
        using var process = Process.Start(new ProcessStartInfo(explorer, ExplorerArgument(path)));
    }

    private static void Try(Action open)
    {
        try
        {
            open();
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or Win32Exception
            or ArgumentException or NotSupportedException)
        {
            CueLogger.Shared.Warn("app", $"Open failed: {error.Message}");
        }
    }
}
