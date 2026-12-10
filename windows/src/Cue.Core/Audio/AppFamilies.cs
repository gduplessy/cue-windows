// Ported from macos/Sources/CueCore/Audio/CallDetector.swift @ upstream 3c93cab (family table and substring lists).
// Windows: the table is data in its own file so exe names have a single place to change. Family keys, display
// names, order and the macOS prefixes are Swift's; the `*.exe` entries are the Windows additions.
//
// Matching is Swift's hasPrefix. Windows entries are full lower-cased exe file names including ".exe", so they
// behave as exact matches (a bare "zoom" would also hit Sysinternals zoomit.exe).
//
// Evidence per entry: "observed" = seen on the spike 006 machine; "documented" = vendor documentation only.
//
// Changelog
//   2026-12-07 (plan 017): initial Windows ids. New Teams is ms-teams.exe (teams.exe is the retired classic
//   client); current WhatsApp is WhatsApp.Root.exe. FaceTime, Around and Safari are macOS-only.
//   Candidates without a Swift family (not added, would diverge from upstream): opera.exe, vivaldi.exe.

namespace Cue.Core.Audio;

/// <summary>One conferencing, messaging or browser app family.</summary>
/// <param name="Id">Canonical family key, identical to Swift's.</param>
/// <param name="DisplayName">Human-readable name.</param>
/// <param name="Prefixes">Lower-cased app id prefixes.</param>
/// <param name="IsDedicated">Dedicated conferencing app: input alone means a call.</param>
/// <param name="MainAppId">Windows main exe, or <c>null</c> for macOS-only families.</param>
public sealed record AppFamily(
    string Id,
    string DisplayName,
    IReadOnlyList<string> Prefixes,
    bool IsDedicated,
    string? MainAppId)
{
    /// <summary>
    /// Whether a lower-cased app id is the family's main application (not a helper).
    /// Windows: Swift only compares with the family key, which no exe name ever equals.
    /// </summary>
    public bool IsMainApp(string lowercasedAppId) =>
        string.Equals(lowercasedAppId, Id.ToLowerInvariant(), StringComparison.Ordinal)
        || string.Equals(lowercasedAppId, MainAppId, StringComparison.Ordinal);
}

public static class AppFamilies
{
    /// <summary>Windows: Cue's own app id (Swift: <c>Bundle.main.bundleIdentifier</c>).</summary>
    public const string OwnAppId = "cue.exe";

    /// <summary>
    /// App id substrings belonging to dictation, transcription, voice-note, DAW, or screen-recording tools that
    /// should never trigger call detection.
    /// </summary>
    public static IReadOnlyList<string> IgnoredUtilitySubstrings { get; } =
    [
        "whisper",
        "wispr",
        "spokenly",
        "voiceink",
        "dictat",
        "speech",
        "siri",
        "audacity",
        "garageband",
        "logicpro",
        "ableton",
        "obsproject",
        "screenstudio",
        "cleanshot",

        // Windows additions.
        "textinputhost", // Win+H voice typing
        "voiceaccess",
        "soundrec",
        "obs64",
        "ffmpeg",
    ];

    /// <summary>
    /// Sub-process / helper markers whose termination should NOT be treated as the parent conferencing
    /// application quitting.
    /// </summary>
    public static IReadOnlyList<string> HelperSubstrings { get; } =
    [
        ".helper",
        "cpthost",
        "autoupdater",
        "plugincontainer",
        "com.apple.webkit.",

        // Windows additions (Zoom helper processes).
        "aomhost64",
        "airhost",
        "zoom_launcher",
    ];

    /// <summary>
    /// Dedicated conferencing apps and helpers: active audio input on the process family itself is sufficient to
    /// indicate a live call.
    /// </summary>
    public static IReadOnlyList<AppFamily> Dedicated { get; } =
    [
        new(
            "us.zoom.xos",
            "Zoom",
            [
                "us.zoom.xos", "us.zoom.cpthost", "us.zoom.zoomautoupdater",
                "zoom.exe", "cpthost.exe", "aomhost64.exe", "airhost.exe", "zoom_launcher.exe", // observed
            ],
            IsDedicated: true,
            MainAppId: "zoom.exe"),
        new(
            "com.microsoft.teams",
            "Microsoft Teams",
            [
                "com.microsoft.teams2", "com.microsoft.teams",
                "ms-teams.exe", // observed (new Teams, package MSTeams_8wekyb3d8bbwe)
                "teams.exe", // documented (classic, retired)
            ],
            IsDedicated: true,
            MainAppId: "ms-teams.exe"),
        new( // macOS-only: no Windows client
            "com.apple.FaceTime",
            "FaceTime",
            ["com.apple.facetime", "com.apple.avconferenced", "com.apple.telephonyutilities"],
            IsDedicated: true,
            MainAppId: null),
        new(
            "com.cisco.webex",
            "Webex",
            [
                "com.cisco.webex", "com.webex.",
                "ciscocollabhost.exe", "webexmta.exe", "atmgr.exe", "ciscowebexstart.exe", // documented
            ],
            IsDedicated: true,
            MainAppId: "ciscocollabhost.exe"),
        new( // macOS-only: no Windows client
            "co.around.Around",
            "Around",
            ["co.around.around"],
            IsDedicated: true,
            MainAppId: null),
    ];

    /// <summary>
    /// Multi-purpose messaging and browser apps: require active input AND (active output OR active camera) across
    /// the aggregated app family.
    /// </summary>
    public static IReadOnlyList<AppFamily> Duplex { get; } =
    [
        new(
            "org.whispersystems.signal-desktop",
            "Signal",
            ["org.whispersystems.signal-desktop", "org.whispersystems.signal", "signal.exe"], // documented
            IsDedicated: false,
            MainAppId: "signal.exe"),
        new(
            "net.whatsapp.WhatsApp",
            "WhatsApp",
            [
                "net.whatsapp.whatsapp",
                "whatsapp.root.exe", // observed (package 5319275A.WhatsAppDesktop_cv1g1gvanyjgm)
                "whatsapp.exe", // documented (legacy)
            ],
            IsDedicated: false,
            MainAppId: "whatsapp.root.exe"),
        new(
            "com.tinyspeck.slackmacgap",
            "Slack",
            ["com.tinyspeck.slackmacgap", "slack.exe"], // observed
            IsDedicated: false,
            MainAppId: "slack.exe"),
        new(
            "com.hnc.Discord",
            "Discord",
            [
                "com.hnc.discord",
                "discord.exe", // observed
                "discordptb.exe", "discordcanary.exe", // documented
            ],
            IsDedicated: false,
            MainAppId: "discord.exe"),
        new(
            "ru.keepcoder.Telegram",
            "Telegram",
            ["ru.keepcoder.telegram", "org.telegram.desktop", "telegram.exe"], // documented
            IsDedicated: false,
            MainAppId: "telegram.exe"),
        new(
            "com.google.Chrome",
            "Chrome (Web Call)",
            ["com.google.chrome", "chrome.exe"], // observed
            IsDedicated: false,
            MainAppId: "chrome.exe"),
        new(
            "company.thebrowser.Browser",
            "Arc (Web Call)",
            ["company.thebrowser.browser", "arc.exe"], // documented
            IsDedicated: false,
            MainAppId: "arc.exe"),
        new( // macOS-only: no Windows client
            "com.apple.Safari",
            "Safari (Web Call)",
            ["com.apple.safari", "com.apple.webkit."],
            IsDedicated: false,
            MainAppId: null),
        new(
            "com.brave.Browser",
            "Brave (Web Call)",
            ["com.brave.browser", "brave.exe"], // documented
            IsDedicated: false,
            MainAppId: "brave.exe"),
        new(
            "org.mozilla.firefox",
            "Firefox (Web Call)",
            ["org.mozilla.firefox", "org.mozilla.plugincontainer", "firefox.exe"], // documented
            IsDedicated: false,
            MainAppId: "firefox.exe"),
        new(
            "com.microsoft.edgemac",
            "Edge (Web Call)",
            ["com.microsoft.edgemac", "msedge.exe"], // observed
            IsDedicated: false,
            MainAppId: "msedge.exe"),
        new(
            "app.zen-browser.zen",
            "Zen (Web Call)",
            ["app.zen-browser.zen", "zen.exe"], // documented
            IsDedicated: false,
            MainAppId: "zen.exe"),
    ];

    /// <summary>Priority order: dedicated conferencing apps first, then messaging apps, then browsers.</summary>
    public static IReadOnlyList<AppFamily> All { get; } = [.. Dedicated, .. Duplex];

    /// <summary>First family (in priority order) with a prefix of <paramref name="lowercasedAppId"/>.</summary>
    public static AppFamily? Match(string lowercasedAppId)
    {
        ArgumentNullException.ThrowIfNull(lowercasedAppId);
        foreach (var family in All)
        {
            foreach (var prefix in family.Prefixes)
            {
                if (lowercasedAppId.StartsWith(prefix, StringComparison.Ordinal))
                {
                    return family;
                }
            }
        }

        return null;
    }
}
