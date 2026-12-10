// Windows replacement for NSWindow's frame autosave (macos/Sources/CueApp/HUDPanel.swift @ upstream 3c93cab): the HUD
// position is remembered per monitor arrangement.

using System.IO;
using System.Text.Json;
using Cue.Core.Logging;
using Cue.Core.Platform;

namespace Cue.App.Hud;

/// <summary>Top-left corner in physical pixels.</summary>
internal sealed record HudPosition(int X, int Y);

internal sealed class HudPlacementStore(string path, CueLogger? log = null)
{
    internal const string FileName = "hud-placement.json";

    public static HudPlacementStore CreateDefault(CueLogger? log = null) =>
        new(Path.Combine(CuePaths.LocalAppData(), "Cue", FileName), log);

    public HudPosition? Load(string monitorConfiguration) =>
        ReadAll().GetValueOrDefault(monitorConfiguration);

    public void Save(string monitorConfiguration, HudPosition position)
    {
        var all = ReadAll();
        all[monitorConfiguration] = position;
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(path, JsonSerializer.Serialize(all));
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            log?.Warn("hud", $"Could not save the HUD position: {error.Message}");
        }
    }

    private Dictionary<string, HudPosition> ReadAll()
    {
        try
        {
            if (File.Exists(path))
            {
                return JsonSerializer.Deserialize<Dictionary<string, HudPosition>>(File.ReadAllText(path)) ?? [];
            }
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException)
        {
            log?.Warn("hud", $"Ignoring an unreadable HUD position file: {error.Message}");
        }
        return [];
    }
}
