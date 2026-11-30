import AVFoundation
import Foundation
import Speech

/// Unified, non-blocking authorization status for audio and speech permissions.
public enum AudioPermissionStatus: String, Sendable, Equatable {
    case authorized
    case notDetermined
    case denied
    case restricted

    public var isAuthorized: Bool {
        self == .authorized
    }

    public var isDeniedOrRestricted: Bool {
        self == .denied || self == .restricted
    }

    public var displayName: String {
        switch self {
        case .authorized: return "Allowed"
        case .notDetermined: return "Not Requested"
        case .denied: return "Denied"
        case .restricted: return "Restricted"
        }
    }
}

/// Non-blocking helpers for inspecting and requesting macOS Microphone and Speech Recognition permissions.
public enum AudioPermissions: Sendable {
    /// Returns the current macOS microphone authorization status without triggering a prompt.
    public static func microphoneStatus() -> AudioPermissionStatus {
        switch AVCaptureDevice.authorizationStatus(for: .audio) {
        case .authorized:
            return .authorized
        case .notDetermined:
            return .notDetermined
        case .denied:
            return .denied
        case .restricted:
            return .restricted
        @unknown default:
            return .denied
        }
    }

    /// Returns the current macOS speech recognition authorization status without triggering a prompt.
    public static func speechStatus() -> AudioPermissionStatus {
        mapSpeechStatus(SFSpeechRecognizer.authorizationStatus())
    }

    /// Requests microphone access if not yet determined; otherwise returns immediately.
    public static func requestMicrophoneAccess() async -> Bool {
        switch microphoneStatus() {
        case .authorized:
            return true
        case .notDetermined:
            return await AVCaptureDevice.requestAccess(for: .audio)
        case .denied, .restricted:
            return false
        }
    }

    /// Requests speech recognition access if not yet determined; otherwise returns the current status immediately.
    public static func requestSpeechRecognitionAccess() async -> AudioPermissionStatus {
        let current = speechStatus()
        guard current == .notDetermined else {
            return current
        }
        return await withCheckedContinuation { continuation in
            SFSpeechRecognizer.requestAuthorization { rawStatus in
                continuation.resume(returning: mapSpeechStatus(rawStatus))
            }
        }
    }

    public static var microphonePrivacySettingsURL: URL? {
        URL(string: "x-apple.systempreferences:com.apple.preference.security?Privacy_Microphone")
    }

    public static var speechPrivacySettingsURL: URL? {
        URL(string: "x-apple.systempreferences:com.apple.preference.security?Privacy_SpeechRecognition")
    }

    public static var audioCapturePrivacySettingsURL: URL? {
        URL(string: "x-apple.systempreferences:com.apple.preference.security?Privacy_AudioCapture")
    }

    private static func mapSpeechStatus(_ rawStatus: SFSpeechRecognizerAuthorizationStatus) -> AudioPermissionStatus {
        switch rawStatus {
        case .authorized:
            return .authorized
        case .notDetermined:
            return .notDetermined
        case .denied:
            return .denied
        case .restricted:
            return .restricted
        @unknown default:
            return .denied
        }
    }
}
