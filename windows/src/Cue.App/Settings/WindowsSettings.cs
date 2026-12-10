// Windows-only settings (plan 021). They live beside settings.json instead of inside it, so that file keeps the
// exact schema of macos/Sources/CueCore AppSettings.

using System.IO;
using System.Text.Json;
using Cue.Core.Agents;
using Cue.Core.Logging;
using Cue.Core.Models;
using Cue.Platform.Windows.Hotkeys;
using Cue.Speech;

namespace Cue.App.Settings;

public sealed record WindowsSettings
{
    public string ShowHudHotkey { get; init; } = "Ctrl+Shift+H";

    public string StartSessionHotkey { get; init; } = "Ctrl+Shift+L";

    public string ClearHudHotkey { get; init; } = "Ctrl+Shift+K";

    public string EndAndExportHotkey { get; init; } = "Ctrl+Shift+E";

    public TranscriptionMode TranscriptionMode { get; init; } = SpeechOptions.DefaultMode;

    /// <summary>Empty means <c>%LOCALAPPDATA%\Cue\models</c>.</summary>
    public string ModelsRoot { get; init; } = "";

    /// <summary>Set once the user has answered the first-run "Start with Windows" question.</summary>
    public bool FirstRunCompleted { get; init; }

    /// <summary>Folders the brief and research agents may read, one per line (plan 026). Empty means none.</summary>
    public string AgentFolders { get; init; } = "";

    /// <summary>Lets the brief and research agents run shell commands without asking.</summary>
    public bool AgentAllowShell { get; init; }

    /// <summary>MCP server names those agents may use, separated by commas or lines. Empty means none.</summary>
    public string AgentMcpServers { get; init; } = "";

    public ToolAccessPolicy ToolAccess() => new()
    {
        Folders = (AgentFolders ?? "").Split('\n', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries),
        AllowShell = AgentAllowShell,
        McpServers = (AgentMcpServers ?? "").Split(
            [',', '\n'], StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries),
    };

    public IReadOnlyDictionary<HotkeyAction, string> Hotkeys() => new Dictionary<HotkeyAction, string>
    {
        [HotkeyAction.ShowHud] = ShowHudHotkey ?? "",
        [HotkeyAction.StartSession] = StartSessionHotkey ?? "",
        [HotkeyAction.ClearHud] = ClearHudHotkey ?? "",
        [HotkeyAction.EndAndExport] = EndAndExportHotkey ?? "",
    };

    /// <summary>The models root the speech engine can use; an unusable path falls back to the default.</summary>
    public string? ResolvedModelsRoot()
    {
        var root = (ModelsRoot ?? "").Trim();
        return Path.IsPathFullyQualified(root) ? root : null;
    }
}

/// <summary>Persists <see cref="WindowsSettings"/>. UI thread only.</summary>
public sealed class WindowsSettingsStore
{
    public const string FileName = "windows-settings.json";

    private static readonly JsonSerializerOptions Options = new(JsonSerializerDefaults.Web) { WriteIndented = true };

    private readonly string _path;
    private readonly CueLogger? _log;

    public WindowsSettingsStore(string directory, CueLogger? log = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(directory);
        _path = Path.Combine(directory, FileName);
        _log = log;
        Current = Load();
    }

    public static WindowsSettingsStore CreateDefault(CueLogger? log = null) =>
        new(FileSettingsStorage.CreateDefault().DirectoryPath, log);

    public WindowsSettings Current { get; private set; }

    public event Action? Changed;

    public void Update(Func<WindowsSettings, WindowsSettings> change)
    {
        ArgumentNullException.ThrowIfNull(change);
        var updated = change(Current);
        if (updated == Current)
        {
            return;
        }
        Current = updated;
        Save();
        Changed?.Invoke();
    }

    private WindowsSettings Load()
    {
        try
        {
            if (!File.Exists(_path))
            {
                return new WindowsSettings();
            }
            return JsonSerializer.Deserialize<WindowsSettings>(File.ReadAllBytes(_path), Options) ?? new WindowsSettings();
        }
        catch (Exception error) when (error is JsonException or IOException or UnauthorizedAccessException)
        {
            _log?.Warn("settings", $"Could not read {FileName}, using defaults: {error.Message}");
            return new WindowsSettings();
        }
    }

    private void Save()
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(_path)!);
            var temporary = _path + ".tmp";
            File.WriteAllBytes(temporary, JsonSerializer.SerializeToUtf8Bytes(Current, Options));
            File.Move(temporary, _path, overwrite: true);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            _log?.Error("settings", $"Failed to persist {FileName}: {error.Message}");
        }
    }
}
