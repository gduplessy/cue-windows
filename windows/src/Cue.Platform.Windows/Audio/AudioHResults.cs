using Cue.Core.Audio;
using Microsoft.Win32;

namespace Cue.Platform.Windows.Audio;

/// <summary>HRESULT names and readiness mapping from the plan-002 spike's FINDINGS table.</summary>
internal static class AudioHResults
{
    public const int DeviceInvalidated = unchecked((int)0x88890004);
    public const int ResourcesInvalidated = unchecked((int)0x88890026);
    public const int ServiceNotRunning = unchecked((int)0x88890010);
    public const int AccessDenied = unchecked((int)0x80070005);
    public const int UnsupportedFormat = unchecked((int)0x88890008);
    public const int NotImplemented = unchecked((int)0x80004001);
    public const int InvalidArg = unchecked((int)0x80070057);
    public const int NotFound = unchecked((int)0x80070490);

    /// <summary>Minimum OS build for process loopback activation.</summary>
    public const int MinimumBuild = 19041;

    public static string Name(int hr) => unchecked((uint)hr) switch
    {
        0x00000000 => "S_OK",
        0x80004001 => "E_NOTIMPL",
        0x80070057 => "E_INVALIDARG",
        0x80070005 => "E_ACCESSDENIED",
        0x8007000E => "E_OUTOFMEMORY",
        0x88890001 => "AUDCLNT_E_NOT_INITIALIZED",
        0x88890002 => "AUDCLNT_E_ALREADY_INITIALIZED",
        0x88890004 => "AUDCLNT_E_DEVICE_INVALIDATED",
        0x88890006 => "AUDCLNT_E_BUFFER_TOO_LARGE",
        0x88890008 => "AUDCLNT_E_UNSUPPORTED_FORMAT",
        0x8889000A => "AUDCLNT_E_DEVICE_IN_USE",
        0x8889000E => "AUDCLNT_E_ENDPOINT_CREATE_FAILED",
        0x88890010 => "AUDCLNT_E_SERVICE_NOT_RUNNING",
        0x88890026 => "AUDCLNT_E_RESOURCES_INVALIDATED",
        0x80070490 => "E_NOTFOUND (ERROR_NOT_FOUND)",
        _ => "unknown",
    };

    public static string Describe(int hr) => $"0x{unchecked((uint)hr):X8} ({Name(hr)})";

    public static AudioCaptureReadiness ToReadiness(int hr) => hr switch
    {
        AccessDenied => AudioCaptureReadiness.MicPrivacyDenied,
        NotFound => AudioCaptureReadiness.NoMicrophone,
        ServiceNotRunning => AudioCaptureReadiness.AudioServiceNotRunning,
        NotImplemented or InvalidArg => AudioCaptureReadiness.UnsupportedOs,
        _ => AudioCaptureReadiness.Failed,
    };

    public static string ReadinessHint(AudioCaptureReadiness readiness) => readiness switch
    {
        AudioCaptureReadiness.MicPrivacyDenied => "Microphone access is off: Settings > Privacy & security > Microphone > Let desktop apps access your microphone.",
        AudioCaptureReadiness.NoMicrophone => "No microphone found.",
        AudioCaptureReadiness.AudioServiceNotRunning => "Windows Audio service not running.",
        AudioCaptureReadiness.UnsupportedOs => $"System audio capture needs Windows 10 build {MinimumBuild} or later.",
        _ => "Audio capture failed.",
    };

    /// <summary>
    /// Mic privacy pre-flight from the consent registry (readiness hint only; does not open the device).
    /// Returns false when either the global or the desktop-app (NonPackaged) switch is "Deny".
    /// </summary>
    public static bool IsMicConsentDenied()
    {
        const string key = @"Software\Microsoft\Windows\CurrentVersion\CapabilityAccessManager\ConsentStore\microphone";
        try
        {
            static string? Read(RegistryKey root, string sub)
            {
                using var k = root.OpenSubKey(sub);
                return k?.GetValue("Value") as string;
            }

            return string.Equals(Read(Registry.CurrentUser, key), "Deny", StringComparison.OrdinalIgnoreCase)
                || string.Equals(Read(Registry.CurrentUser, key + @"\NonPackaged"), "Deny", StringComparison.OrdinalIgnoreCase)
                || string.Equals(Read(Registry.LocalMachine, key), "Deny", StringComparison.OrdinalIgnoreCase);
        }
        catch (Exception ex) when (ex is System.Security.SecurityException or UnauthorizedAccessException or IOException)
        {
            return false;
        }
    }
}
