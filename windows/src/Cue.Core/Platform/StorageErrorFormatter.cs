// Windows: formats file-write failures with actionable guidance when Windows Defender
// Controlled Folder Access or folder permissions block writes to protected folders.

namespace Cue.Core.Platform;

/// <summary>Formats storage write exceptions into user-facing diagnostics.</summary>
public static class StorageErrorFormatter
{
    public static string DescribeWriteFailure(string targetDirectory, Exception error)
    {
        ArgumentNullException.ThrowIfNull(targetDirectory);
        ArgumentNullException.ThrowIfNull(error);

        // Windows: Defender Controlled Folder Access commonly surfaces as ERROR_FILE_NOT_FOUND
        // (FileNotFoundException) or ERROR_ACCESS_DENIED (UnauthorizedAccessException) when an
        // app attempts to create or move files inside protected folders like Documents or Desktop.
        if (error is UnauthorizedAccessException or FileNotFoundException)
        {
            return $"Windows blocked writing to \"{targetDirectory}\" (often Windows Defender Controlled Folder Access). Choose another folder in Settings or allow Cue in Windows Security.";
        }

        return error.Message;
    }
}
