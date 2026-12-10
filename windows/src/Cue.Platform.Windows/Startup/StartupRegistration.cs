// Windows-only (plan 021): "Start with Windows" through the per-user Run key.

using Microsoft.Win32;

namespace Cue.Platform.Windows.Startup;

/// <summary>The <c>Cue</c> value under <c>HKCU\...\CurrentVersion\Run</c>.</summary>
public sealed class StartupRegistration
{
    public const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
    public const string ValueName = "Cue";

    private readonly string _executablePath;
    private readonly string _keyPath;

    /// <param name="keyPath">Under <c>HKCU</c>; tests point it at a scratch key.</param>
    public StartupRegistration(string executablePath, string keyPath = RunKey)
    {
        ArgumentException.ThrowIfNullOrEmpty(executablePath);
        ArgumentException.ThrowIfNullOrEmpty(keyPath);
        _executablePath = executablePath;
        _keyPath = keyPath;
    }

    private string Command => $"\"{_executablePath}\"";

    /// <summary>True when Windows would start this executable (a value left by another copy does not count).</summary>
    public bool IsEnabled
    {
        get
        {
            using var key = Registry.CurrentUser.OpenSubKey(_keyPath);
            return string.Equals(key?.GetValue(ValueName) as string, Command, StringComparison.OrdinalIgnoreCase);
        }
    }

    /// <summary>Uninstall: removes the value only when it starts a program inside <paramref name="directory"/>.</summary>
    public void RemoveIfUnder(string directory)
    {
        ArgumentException.ThrowIfNullOrEmpty(directory);
        using var key = Registry.CurrentUser.OpenSubKey(_keyPath, writable: true);
        var prefix = Path.TrimEndingDirectorySeparator(directory) + Path.DirectorySeparatorChar;
        if (key?.GetValue(ValueName) is string value && value.TrimStart('"').StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
        {
            key.DeleteValue(ValueName, throwOnMissingValue: false);
        }
    }

    public void SetEnabled(bool enabled)
    {
        using var key = Registry.CurrentUser.CreateSubKey(_keyPath);
        if (enabled)
        {
            key.SetValue(ValueName, Command, RegistryValueKind.String);
        }
        else
        {
            key.DeleteValue(ValueName, throwOnMissingValue: false);
        }
    }
}
