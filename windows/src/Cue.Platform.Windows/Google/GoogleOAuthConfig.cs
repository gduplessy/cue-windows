// Windows-only (plan 023). The OAuth client of a Google "Desktop app". The repository ships an empty placeholder;
// a developer supplies %APPDATA%\Cue\oauth.json, a release build writes appsettings.oauth.json.

using System.Text.Json;
using Cue.Core.Logging;
using Cue.Core.Platform;

namespace Cue.Platform.Windows.Google;

public sealed record GoogleOAuthConfig(string ClientId, string ClientSecret)
{
    public const string DeveloperFileName = "oauth.json";
    public const string ShippedFileName = "appsettings.oauth.json";

    private static readonly JsonSerializerOptions Options = new(JsonSerializerDefaults.Web);

    public static GoogleOAuthConfig None { get; } = new("", "");

    public bool IsConfigured => !string.IsNullOrWhiteSpace(ClientId) && !string.IsNullOrWhiteSpace(ClientSecret);

    // The record default would print the secret.
    public override string ToString() => IsConfigured ? "GoogleOAuthConfig(configured)" : "GoogleOAuthConfig(empty)";

    public static GoogleOAuthConfig LoadDefault(CueLogger? log = null) => Load(
        [
            Path.Combine(CuePaths.AppData(), "Cue", DeveloperFileName),
            Path.Combine(AppContext.BaseDirectory, ShippedFileName),
        ],
        log);

    /// <summary>The first file that names a complete client wins.</summary>
    public static GoogleOAuthConfig Load(IEnumerable<string> paths, CueLogger? log = null)
    {
        ArgumentNullException.ThrowIfNull(paths);
        foreach (var path in paths)
        {
            try
            {
                if (!File.Exists(path))
                {
                    continue;
                }
                var read = JsonSerializer.Deserialize<GoogleOAuthConfig>(File.ReadAllText(path), Options);
                if (read is { IsConfigured: true })
                {
                    return new GoogleOAuthConfig(read.ClientId.Trim(), read.ClientSecret.Trim());
                }
            }
            catch (Exception error) when (error is JsonException or IOException or UnauthorizedAccessException)
            {
                // The parser message can quote the file, which holds the secret.
                log?.Warn("account", $"Could not read {Path.GetFileName(path)} ({error.GetType().Name})");
            }
        }
        return None;
    }
}
