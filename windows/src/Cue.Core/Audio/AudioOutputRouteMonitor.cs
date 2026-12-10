// Ported from macos/Sources/CueCore/Audio/AudioOutputRouteMonitor.swift @ upstream 3c93cab
// Windows: only the route model and the pure headphone heuristic live in Core. The live monitor is
// Cue.Platform.Windows.Audio.WindowsAudioOutputRouteMonitor (IAudioOutputRouteMonitor), which classifies
// from PKEY_AudioEndpoint_FormFactor first and falls back to IsLikelyHeadphones.

using System.Globalization;

namespace Cue.Core.Audio;

/// <summary>
/// Core Audio transport-type four-character codes, kept so the ported heuristic and its tests stay 1:1.
/// Windows: the Windows monitor maps endpoint enumerators/form factors onto these values.
/// </summary>
public static class AudioDeviceTransportType
{
    public const uint Unknown = 0;
    public const uint BuiltIn = 0x626C746E; // 'bltn'
    public const uint Aggregate = 0x67727570; // 'grup'
    public const uint Virtual = 0x76697274; // 'virt'
    public const uint Usb = 0x75736220; // 'usb '
    public const uint Bluetooth = 0x626C7565; // 'blue'
    public const uint BluetoothLE = 0x626C6561; // 'blea'
    public const uint Hdmi = 0x68646D69; // 'hdmi'
    public const uint DisplayPort = 0x64707274; // 'dprt'
    public const uint AirPlay = 0x61697270; // 'airp'
    public const uint Thunderbolt = 0x7468756E; // 'thun'
}

/// <summary>Snapshot of the active default audio output route and whether acoustic echo cancellation should engage.</summary>
/// <param name="DeviceId">Windows: endpoint ID string (Swift: numeric <c>AudioObjectID</c>).</param>
/// <param name="IsBluetoothHandsFree">Windows: the endpoint is a Bluetooth Hands-Free (HFP) headset endpoint.</param>
public sealed record AudioOutputRouteInfo(
    string DeviceId,
    string DeviceName,
    uint TransportType,
    uint? DataSource,
    bool IsHeadphones,
    bool IsBluetoothHandsFree = false)
{
    public bool ShouldEnableAEC => !IsHeadphones;

    public string Summary
    {
        get
        {
            var transportLabel = DescribeTransportType(TransportType);
            var sourceLabel = DataSource is { } source ? FourCharCodeString(source) : "none";
            var displayName = DeviceName.Length == 0 ? "Unknown Output" : DeviceName;
            return $"{displayName} [transport={transportLabel}, source={sourceLabel}]";
        }
    }

    private static string DescribeTransportType(uint transportType) => transportType switch
    {
        AudioDeviceTransportType.BuiltIn => "built-in",
        AudioDeviceTransportType.Bluetooth => "bluetooth",
        AudioDeviceTransportType.BluetoothLE => "bluetooth-le",
        AudioDeviceTransportType.Usb => "usb",
        AudioDeviceTransportType.DisplayPort => "displayport",
        AudioDeviceTransportType.Hdmi => "hdmi",
        AudioDeviceTransportType.AirPlay => "airplay",
        AudioDeviceTransportType.Aggregate => "aggregate",
        AudioDeviceTransportType.Virtual => "virtual",
        AudioDeviceTransportType.Thunderbolt => "thunderbolt",
        _ => FourCharCodeString(transportType),
    };

    private static string FourCharCodeString(uint value)
    {
        Span<char> chars =
        [
            (char)((value >> 24) & 0xFF),
            (char)((value >> 16) & 0xFF),
            (char)((value >> 8) & 0xFF),
            (char)(value & 0xFF),
        ];
        foreach (var c in chars)
        {
            if (c < 32 || c > 126)
            {
                return "0x" + value.ToString("x8", CultureInfo.InvariantCulture);
            }
        }

        return $"'{new string(chars)}'";
    }
}

/// <summary>Pure headphone/loudspeaker classifier from the Swift monitor.</summary>
public static class AudioOutputRouteMonitor
{
    /// <summary>Core Audio four-character code <c>'hdpn'</c> for wired headphones jack output.</summary>
    public const uint HeadphoneDataSource = 0x6864706e;

    /// <summary>Core Audio four-character code <c>'ispk'</c> for built-in internal loudspeakers.</summary>
    public const uint InternalSpeakerDataSource = 0x6973706b;

    private static readonly string[] ExplicitHeadphoneKeywords =
    [
        "airpods",
        "headphone",
        "headset",
        "earbuds",
        "earphone",
        "earpods",
        "in-ear",
    ];

    private static readonly string[] ExplicitSpeakerKeywords =
    [
        "speaker",
        "homepod",
        "studio display",
        "monitor",
        "hdmi",
        "soundbar",
        "sonos",
        "display audio",
        "projector",
    ];

    private static readonly string[] HeadphoneBrandKeywords =
    [
        "beats",
        "wh-1000",
        "wf-1000",
        "bose",
        "jabra",
        "sennheiser",
        "shokz",
        "sony",
        "plantronics",
        "poly",
        "hyperx",
        "steelseries",
    ];

    /// <summary>
    /// Pure, unit-testable classifier deciding whether an output device is likely headphones/earbuds/headset
    /// (returns <c>true</c> -> bypass AEC) vs loudspeakers (returns <c>false</c> -> engage AEC).
    /// </summary>
    public static bool IsLikelyHeadphones(uint transportType, uint? dataSource, string deviceName)
    {
        ArgumentNullException.ThrowIfNull(deviceName);

        // 1. Hardware jack / output data source is authoritative when present.
        if (dataSource is { } source)
        {
            if (source == HeadphoneDataSource)
            {
                return true;
            }

            if (source == InternalSpeakerDataSource)
            {
                return false;
            }
        }

        var normalized = deviceName.Trim().ToLowerInvariant();

        // 2. Explicit headphone / headset form-factor names (checked before "monitor" so "In-Ear Monitor" stays headphones).
        if (ContainsAny(normalized, ExplicitHeadphoneKeywords))
        {
            return true;
        }

        // 3. Explicit loudspeaker names (checked before brand names so "Bose Speaker" or "Sony Speaker" stays speakers).
        if (ContainsAny(normalized, ExplicitSpeakerKeywords))
        {
            return false;
        }

        // 4. Common headphone/headset brands and model prefixes over Bluetooth or USB.
        if (ContainsAny(normalized, HeadphoneBrandKeywords))
        {
            return true;
        }

        // 5. Transport-type fallback.
        return transportType switch
        {
            // Bluetooth audio endpoints on calls are overwhelmingly headphones/earbuds unless named as a speaker above.
            AudioDeviceTransportType.Bluetooth or AudioDeviceTransportType.BluetoothLE => true,
            AudioDeviceTransportType.BuiltIn or AudioDeviceTransportType.Hdmi
                or AudioDeviceTransportType.DisplayPort or AudioDeviceTransportType.AirPlay => false,
            // Conservative default for unknown/USB/virtual devices: enable AEC to avoid leaking echo.
            _ => false,
        };
    }

    private static bool ContainsAny(string haystack, string[] needles)
    {
        foreach (var needle in needles)
        {
            if (haystack.Contains(needle, StringComparison.Ordinal))
            {
                return true;
            }
        }

        return false;
    }
}
