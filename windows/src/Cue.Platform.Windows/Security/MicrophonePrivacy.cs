// Windows-only (plan 021): the System Readiness view of the microphone privacy switches.

using Cue.Platform.Windows.Audio;

namespace Cue.Platform.Windows.Security;

public static class MicrophonePrivacy
{
    public const string SettingsUri = "ms-settings:privacy-microphone";

    /// <summary>True when the global or the desktop-app (<c>NonPackaged</c>) consent switch says <c>Deny</c>.</summary>
    public static bool IsDenied() => AudioHResults.IsMicConsentDenied();
}
