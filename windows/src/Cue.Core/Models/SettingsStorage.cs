// Windows replacement for the UserDefaults backing of macos/Sources/CueCore/Models/SettingsStore.swift.
// Not a ported file.

using Cue.Core.Platform;

namespace Cue.Core.Models;

/// <summary>Byte storage behind <see cref="SettingsStore"/> (macOS: a UserDefaults key).</summary>
public interface ISettingsStorage
{
    /// <summary>
    /// True when something that is not settings data occupies the slot
    /// (macOS: a non-Data UserDefaults value; Windows: a directory at the settings path).
    /// </summary>
    bool HasNonDataValue { get; }

    /// <summary>The stored settings bytes, or null when nothing is stored.</summary>
    byte[]? Read();

    void Write(byte[] data);

    void WriteCorruptedBackup(byte[] data);
}

/// <summary>
/// Stores settings at <c>%APPDATA%\Cue\settings.json</c>. Writes go to a temp file in the same
/// folder and are then moved over the target, so a crash never leaves a half-written file.
/// </summary>
public sealed class FileSettingsStorage : ISettingsStorage
{
    public const string SettingsFileName = "settings.json";
    public const string CorruptedBackupFileName = "settings.corrupted-backup.json";
    private const int IoAttempts = 8;
    private const int FirstRetryDelayMilliseconds = 20;
    private const int MaxRetryDelayMilliseconds = 400;

    public FileSettingsStorage(string directoryPath)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(directoryPath);
        DirectoryPath = directoryPath;
    }

    public string DirectoryPath { get; }

    public string SettingsPath => Path.Combine(DirectoryPath, SettingsFileName);

    public string CorruptedBackupPath => Path.Combine(DirectoryPath, CorruptedBackupFileName);

    public bool HasNonDataValue => Directory.Exists(SettingsPath);

    /// <summary>Storage in <c>%APPDATA%\Cue</c>.</summary>
    public static FileSettingsStorage CreateDefault() => new(Path.Combine(CuePaths.AppData(), "Cue"));

    public byte[]? Read()
    {
        if (!File.Exists(SettingsPath))
        {
            return null;
        }
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                using var stream = new FileStream(SettingsPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                using var buffer = new MemoryStream();
                stream.CopyTo(buffer);
                return buffer.ToArray();
            }
            catch (FileNotFoundException)
            {
                return null;
            }
            catch (DirectoryNotFoundException)
            {
                return null;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException && attempt < IoAttempts)
            {
                Thread.Sleep(Math.Min(FirstRetryDelayMilliseconds << (attempt - 1), MaxRetryDelayMilliseconds));
            }
        }
    }

    public void Write(byte[] data)
    {
        // A directory squatting on the settings path is moved aside, not deleted, so nothing is lost.
        if (Directory.Exists(SettingsPath))
        {
            var aside = $"{SettingsPath}.non-data-{DateTimeOffset.UtcNow:yyyyMMddHHmmssfff}";
            Directory.Move(SettingsPath, aside);
        }
        WriteAtomically(SettingsPath, data);
    }

    public void WriteCorruptedBackup(byte[] data) => WriteAtomically(CorruptedBackupPath, data);

    private void WriteAtomically(string path, byte[] data)
    {
        ArgumentNullException.ThrowIfNull(data);
        Directory.CreateDirectory(DirectoryPath);
        var tempPath = Path.Combine(DirectoryPath, $".{Path.GetFileName(path)}.{Guid.NewGuid():N}.tmp");
        try
        {
            using (var stream = new FileStream(tempPath, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                stream.Write(data);
                stream.Flush(flushToDisk: true);
            }
            for (var attempt = 1; ; attempt++)
            {
                try
                {
                    if (File.Exists(path))
                    {
                        File.Replace(tempPath, path, destinationBackupFileName: null, ignoreMetadataErrors: true);
                    }
                    else
                    {
                        File.Move(tempPath, path, overwrite: true);
                    }
                    return;
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException && attempt < IoAttempts)
                {
                    Thread.Sleep(Math.Min(FirstRetryDelayMilliseconds << (attempt - 1), MaxRetryDelayMilliseconds));
                }
            }
        }
        finally
        {
            try
            {
                if (File.Exists(tempPath))
                {
                    File.Delete(tempPath);
                }
            }
            catch (IOException)
            {
            }
            catch (UnauthorizedAccessException)
            {
            }
        }
    }
}

/// <summary>In-memory storage for tests (macOS tests use a throwaway UserDefaults suite).</summary>
public sealed class InMemorySettingsStorage : ISettingsStorage
{
    public byte[]? Data { get; set; }

    public byte[]? CorruptedBackup { get; private set; }

    /// <summary>Simulates a non-Data value at the storage key; cleared by the next <see cref="Write"/>.</summary>
    public bool HasNonDataValue { get; set; }

    public byte[]? Read() => Data;

    public void Write(byte[] data)
    {
        Data = data;
        HasNonDataValue = false;
    }

    public void WriteCorruptedBackup(byte[] data) => CorruptedBackup = data;
}
