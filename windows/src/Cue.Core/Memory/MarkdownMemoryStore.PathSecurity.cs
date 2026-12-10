// Ported from macos/Sources/CueCore/Memory/MarkdownMemoryStore.swift @ upstream 3c93cab
// MARK: - Path Security (validatedFileURL), hardened for Windows (plan 013 rules 1-6).
// SECURITY: entity names come from live call audio and become file names. Every upstream change to
// validatedFileURL, slugify, or file writes needs a Windows-focused security review.

using Cue.Core.Models;

namespace Cue.Core.Memory;

public sealed partial class MarkdownMemoryStore
{
    private const int MaxLinkResolutionDepth = 32;

    // Windows: reserved DOS device names (rule 3). COM0/LPT0 and CONIN$/CONOUT$ are included as extra hardening.
    internal static readonly HashSet<string> ReservedDeviceNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "CON", "PRN", "AUX", "NUL", "CONIN$", "CONOUT$",
        "COM0", "COM1", "COM2", "COM3", "COM4", "COM5", "COM6", "COM7", "COM8", "COM9",
        "COM\u00B9", "COM\u00B2", "COM\u00B3",
        "LPT0", "LPT1", "LPT2", "LPT3", "LPT4", "LPT5", "LPT6", "LPT7", "LPT8", "LPT9",
        "LPT\u00B9", "LPT\u00B2", "LPT\u00B3",
    };

    /// <summary>
    /// Validates that <paramref name="relativePath"/> resolves strictly inside the vault root without traversal or link escape,
    /// and returns the full path. Swift: <c>validatedFileURL(relativePath:) -&gt; URL</c>.
    /// </summary>
    /// <exception cref="MemoryStoreError">Kind <see cref="MemoryStoreErrorKind.PathTraversalBlocked"/> for any unsafe path.</exception>
    public string ValidatedFileURL(string relativePath)
    {
        ArgumentNullException.ThrowIfNull(relativePath);
        lock (_gate)
        {
            var trimmed = SwiftText.TrimWhitespaceAndNewlines(relativePath);
            if (trimmed.Length == 0)
            {
                throw MemoryStoreError.PathTraversalBlocked(relativePath);
            }
            if (trimmed.StartsWith('/')
                || trimmed.StartsWith('~')
                || trimmed.Contains('\\', StringComparison.Ordinal)
                || trimmed.Any(SwiftText.IsControlCharacter))
            {
                throw MemoryStoreError.PathTraversalBlocked(relativePath);
            }
            // Windows rule 1: any colon (drive letters "C:", drive-relative "c:x", alternate data streams "a.md:evil").
            // Windows rule 2: UNC/device prefixes ("\\", "//", "\\?\", "\\.\") are already rejected by the leading-"/"
            // and any-backslash checks above.
            if (trimmed.Contains(':', StringComparison.Ordinal))
            {
                throw MemoryStoreError.PathTraversalBlocked(relativePath);
            }
            // Windows rule 4 (stricter than Swift, which trims first): a raw path whose last component ends in a space
            // or dot is rejected outright instead of being silently trimmed onto another file name.
            if (relativePath.EndsWith(' ') || relativePath.EndsWith('.'))
            {
                throw MemoryStoreError.PathTraversalBlocked(relativePath);
            }

            var pathComponents = trimmed.Split('/', StringSplitOptions.RemoveEmptyEntries);
            if (pathComponents.Length == 0 || pathComponents.Contains("..") || pathComponents.Contains("."))
            {
                throw MemoryStoreError.PathTraversalBlocked(relativePath);
            }
            foreach (var component in pathComponents)
            {
                if (!IsSafeWindowsPathComponent(component))
                {
                    throw MemoryStoreError.PathTraversalBlocked(relativePath);
                }
            }

            // Windows rule 5: lexical containment, case-insensitive, with a trailing separator so "vault2" never matches "vault".
            var rootPath = Path.TrimEndingDirectorySeparator(Path.GetFullPath(_rootPath));
            var candidate = Path.GetFullPath(Path.Combine(rootPath, string.Join(Path.DirectorySeparatorChar, pathComponents)));
            if (!IsStrictlyInside(candidate, rootPath))
            {
                throw MemoryStoreError.PathTraversalBlocked(relativePath);
            }

            // Windows rule 6: containment after resolving junctions and symbolic links (Swift: resolvingSymlinksInPath).
            // Every existing component of both the root and the candidate is resolved to its final target, so a link
            // anywhere between root (exclusive) and candidate that leaves the resolved root is rejected; an unresolvable
            // link fails closed.
            var resolvedRoot = ResolveRealPath(rootPath, 0);
            var resolvedCandidate = ResolveRealPath(candidate, 0);
            if (resolvedRoot is null || resolvedCandidate is null || !IsStrictlyInside(resolvedCandidate, resolvedRoot))
            {
                throw MemoryStoreError.PathTraversalBlocked(relativePath);
            }

            return candidate;
        }
    }

    /// <summary>Windows rules 3 and 4 for one path component.</summary>
    private static bool IsSafeWindowsPathComponent(string component)
    {
        // Rule 4: trailing dot or space (Win32 silently strips them, so "x.md." aliases "x.md").
        if (component.EndsWith('.') || component.EndsWith(' '))
        {
            return false;
        }
        // Rule 4: reserved characters and chars below 0x20.
        foreach (var c in component)
        {
            if (c < 0x20 || c is '<' or '>' or '"' or '|' or '?' or '*' or ':' or '\\' or '/')
            {
                return false;
            }
        }
        // Rule 3: reserved device names, case-insensitive, before or after any extension ("CON", "con.md",
        // "nul.tar.gz", "con .md"). Win32 ignores trailing spaces/dots before the extension when matching devices.
        if (ReservedDeviceNames.Contains(component))
        {
            return false;
        }
        var firstDot = component.IndexOf('.', StringComparison.Ordinal);
        var baseName = (firstDot >= 0 ? component[..firstDot] : component).TrimEnd(' ', '.');
        return !ReservedDeviceNames.Contains(baseName);
    }

    private static bool IsStrictlyInside(string candidate, string root)
    {
        var rootWithSeparator = Path.TrimEndingDirectorySeparator(root) + Path.DirectorySeparatorChar;
        return candidate.Length > rootWithSeparator.Length
            && candidate.StartsWith(rootWithSeparator, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// Resolves every existing component of <paramref name="fullPath"/> that is a junction or symbolic link to its
    /// final target; non-existing trailing components are appended unchanged. Returns null when a link cannot be
    /// resolved (fail closed).
    /// </summary>
    /// <remarks>
    /// Windows: reparse points that are not name-surrogate links (OneDrive/cloud placeholders, dedup) report a null
    /// <see cref="FileSystemInfo.LinkTarget"/>; they do not redirect the path, so they are walked as ordinary entries.
    /// </remarks>
    private static string? ResolveRealPath(string fullPath, int depth)
    {
        if (depth > MaxLinkResolutionDepth)
        {
            return null;
        }
        var pathRoot = Path.GetPathRoot(fullPath);
        if (string.IsNullOrEmpty(pathRoot))
        {
            return null;
        }
        var components = fullPath[pathRoot.Length..].Split(
            [Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar],
            StringSplitOptions.RemoveEmptyEntries);

        var current = pathRoot;
        for (var i = 0; i < components.Length; i++)
        {
            var next = Path.Combine(current, components[i]);
            FileAttributes attributes;
            try
            {
                attributes = File.GetAttributes(next);
            }
            catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
            {
                // Does not exist yet: nothing below it can be a link.
                return Path.Combine([current, .. components[i..]]);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                return null;
            }

            if (attributes.HasFlag(FileAttributes.ReparsePoint))
            {
                FileSystemInfo info = attributes.HasFlag(FileAttributes.Directory) ? new DirectoryInfo(next) : new FileInfo(next);
                string? linkTarget;
                FileSystemInfo? finalTarget;
                try
                {
                    linkTarget = info.LinkTarget;
                    finalTarget = linkTarget is null ? null : info.ResolveLinkTarget(returnFinalTarget: true);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    return null;
                }
                if (linkTarget is not null)
                {
                    if (finalTarget is null)
                    {
                        return null;
                    }
                    // The final target's own ancestors may be links too: resolve them as well.
                    var resolvedTarget = ResolveRealPath(Path.GetFullPath(finalTarget.FullName), depth + 1);
                    if (resolvedTarget is null)
                    {
                        return null;
                    }
                    next = resolvedTarget;
                }
            }
            current = next;
        }
        return Path.TrimEndingDirectorySeparator(current);
    }
}
