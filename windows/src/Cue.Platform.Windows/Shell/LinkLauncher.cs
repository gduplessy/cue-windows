// Windows replacement for NSWorkspace.open / activateFileViewerSelecting in macos/Sources/CueApp/LinkChipsView.swift
// (plan 022). Security boundary: links come from the model, and Windows protocol handlers and file associations
// execute code. Changes need review against the scheme and extension lists.

using System.ComponentModel;
using System.Diagnostics;
using Cue.Core.Models;

namespace Cue.Platform.Windows.Shell;

public enum LinkAction
{
    /// <summary>ShellExecute on an http, https or mailto address.</summary>
    Open,

    /// <summary>Select an existing local file in Explorer; never execute it.</summary>
    Reveal,

    /// <summary>Put the text on the clipboard and tell the user.</summary>
    CopyOnly,
}

public sealed class LinkLauncher
{
    private static readonly HashSet<string> BlockedExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".exe", ".bat", ".cmd", ".ps1", ".lnk", ".url", ".hta", ".js", ".vbs", ".msi", ".scr",
        ".msix", ".msixbundle", ".appinstaller", ".iso", ".vhd", ".vhdx", ".com", ".pif",
        ".jse", ".vbe", ".wsf", ".wsh", ".reg", ".cpl", ".chm", ".dll", ".jar",
    };

    private readonly Func<string, bool> _exists;
    private readonly Action<ProcessStartInfo> _start;

    public LinkLauncher(Func<string, bool>? exists = null, Action<ProcessStartInfo>? start = null)
    {
        _exists = exists ?? (path => File.Exists(path) || Directory.Exists(path));
        _start = start ?? (info =>
        {
            using var process = Process.Start(info);
        });
    }

    public LinkAction Decide(string url) => Resolve(url).Action;

    /// <summary>
    /// Opens or reveals the link. Returns <see cref="LinkAction.CopyOnly"/> when nothing was started (the policy
    /// refused it, or Windows failed to start it): the caller copies the text.
    /// </summary>
    public LinkAction Launch(string url)
    {
        var (action, info) = Resolve(url);
        if (info is null)
        {
            return LinkAction.CopyOnly;
        }
        try
        {
            _start(info);
            return action;
        }
        catch (Exception error) when (error is Win32Exception or IOException or InvalidOperationException)
        {
            return LinkAction.CopyOnly;
        }
    }

    private (LinkAction Action, ProcessStartInfo? Info) Resolve(string url)
    {
        ArgumentNullException.ThrowIfNull(url);
        var refused = (LinkAction.CopyOnly, (ProcessStartInfo?)null);
        if (CardLink.ValidatedURLFrom(url) is not { } uri)
        {
            return refused;
        }

        if (uri.IsFile)
        {
            // Trim trailing backslashes so /select,"<path>" cannot escape the closing quote; reject bare drive roots.
            var path = uri.LocalPath.TrimEnd('\\');
            // Drive-letter paths only: no UNC (it would authenticate to a remote host), device or relative paths.
            // A quote would end the /select argument; a second colon names an alternate data stream.
            if (path.Length < 4 || !char.IsAsciiLetter(path[0]) || path[1] != ':' || path[2] != '\\'
                || path.AsSpan(2).ContainsAny('"', ':')
                || path.AsSpan().IndexOfAnyInRange('\0', '\x1f') >= 0
                || !_exists(path))
            {
                return refused;
            }
            var explorer = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "explorer.exe");
            return (LinkAction.Reveal, new ProcessStartInfo(explorer, $"/select,\"{path}\""));
        }

        if (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps)
        {
            // The address of an executable download is copied, not opened.
            var name = Uri.UnescapeDataString(uri.AbsolutePath).TrimEnd('/', '.', ' ');
            var dot = name.LastIndexOf('.');
            if (dot >= 0 && BlockedExtensions.Contains(name[dot..]))
            {
                return refused;
            }
        }
        else if (uri.Scheme != Uri.UriSchemeMailto
            // Some mail clients attach a local file named in the query.
            || Uri.UnescapeDataString(url).Contains("attach", StringComparison.OrdinalIgnoreCase))
        {
            return refused;
        }

        return (LinkAction.Open, new ProcessStartInfo(uri.AbsoluteUri) { UseShellExecute = true });
    }
}
