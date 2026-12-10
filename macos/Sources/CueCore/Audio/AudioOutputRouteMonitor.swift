import CoreAudio
import Foundation

/// Snapshot of the active macOS default audio output route and whether acoustic echo cancellation should engage.
public struct AudioOutputRouteInfo: Sendable, Equatable {
    public let deviceID: AudioObjectID
    public let deviceName: String
    public let transportType: UInt32
    public let dataSource: UInt32?
    public let isHeadphones: Bool

    public var shouldEnableAEC: Bool { !isHeadphones }

    public var summary: String {
        let transportLabel = Self.describeTransportType(transportType)
        let sourceLabel = dataSource.map(Self.fourCharCodeString) ?? "none"
        let displayName = deviceName.isEmpty ? "Unknown Output" : deviceName
        return "\(displayName) [transport=\(transportLabel), source=\(sourceLabel)]"
    }

    public init(
        deviceID: AudioObjectID,
        deviceName: String,
        transportType: UInt32,
        dataSource: UInt32?,
        isHeadphones: Bool
    ) {
        self.deviceID = deviceID
        self.deviceName = deviceName
        self.transportType = transportType
        self.dataSource = dataSource
        self.isHeadphones = isHeadphones
    }

    private static func describeTransportType(_ transportType: UInt32) -> String {
        switch transportType {
        case kAudioDeviceTransportTypeBuiltIn:
            return "built-in"
        case kAudioDeviceTransportTypeBluetooth:
            return "bluetooth"
        case kAudioDeviceTransportTypeBluetoothLE:
            return "bluetooth-le"
        case kAudioDeviceTransportTypeUSB:
            return "usb"
        case kAudioDeviceTransportTypeDisplayPort:
            return "displayport"
        case kAudioDeviceTransportTypeHDMI:
            return "hdmi"
        case kAudioDeviceTransportTypeAirPlay:
            return "airplay"
        case kAudioDeviceTransportTypeAggregate:
            return "aggregate"
        case kAudioDeviceTransportTypeVirtual:
            return "virtual"
        case kAudioDeviceTransportTypeThunderbolt:
            return "thunderbolt"
        default:
            return fourCharCodeString(transportType)
        }
    }

    private static func fourCharCodeString(_ value: UInt32) -> String {
        let bytes: [UInt8] = [
            UInt8((value >> 24) & 0xFF),
            UInt8((value >> 16) & 0xFF),
            UInt8((value >> 8) & 0xFF),
            UInt8(value & 0xFF)
        ]
        if bytes.allSatisfy({ $0 >= 32 && $0 <= 126 }),
           let str = String(bytes: bytes, encoding: .ascii) {
            return "'\(str)'"
        }
        return String(format: "0x%08x", value)
    }
}

/// Core Audio HAL monitor detecting whether the current default macOS output device is
/// headphones/earbuds/headset (no acoustic speaker-to-mic bleed -> bypass AEC)
/// or loudspeakers (acoustic bleed possible -> engage AEC).
///
/// Automatically tracks mid-call device changes (e.g., connecting or disconnecting AirPods
/// or plugging in wired headphones) via Core Audio property listeners.
public final class AudioOutputRouteMonitor: @unchecked Sendable {
    /// Core Audio four-character code `'hdpn'` for wired headphones jack output.
    public static let headphoneDataSource: UInt32 = 0x6864706e
    /// Core Audio four-character code `'ispk'` for built-in internal loudspeakers.
    public static let internalSpeakerDataSource: UInt32 = 0x6973706b

    private static let explicitHeadphoneKeywords: [String] = [
        "airpods",
        "headphone",
        "headset",
        "earbuds",
        "earphone",
        "earpods",
        "in-ear"
    ]

    private static let explicitSpeakerKeywords: [String] = [
        "speaker",
        "homepod",
        "studio display",
        "monitor",
        "hdmi",
        "soundbar",
        "sonos",
        "display audio",
        "projector"
    ]

    private static let headphoneBrandKeywords: [String] = [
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
        "steelseries"
    ]

    private let lock = NSLock()
    private let listenerQueue = DispatchQueue(label: "com.cueapp.Cue.outputRouteMonitor", qos: .utility)

    private var cachedRoute: AudioOutputRouteInfo
    private var isMonitoring = false
    private var changeHandler: (@Sendable (AudioOutputRouteInfo) -> Void)?

    private var defaultDeviceListenerBlock: AudioObjectPropertyListenerBlock?
    private var dataSourceListenerBlock: AudioObjectPropertyListenerBlock?
    private var dataSourceListenerDeviceID: AudioObjectID = kAudioObjectUnknown

    public init() {
        self.cachedRoute = Self.queryCurrentDefaultOutputRoute()
    }

    deinit {
        stop()
    }

    /// Pure, unit-testable classifier deciding whether a macOS output device is likely
    /// headphones/earbuds/headset (returns `true` -> bypass AEC) vs loudspeakers (returns `false` -> engage AEC).
    public static func isLikelyHeadphones(
        transportType: UInt32,
        dataSource: UInt32?,
        deviceName: String
    ) -> Bool {
        // 1. Hardware jack / output data source is authoritative when present.
        if let source = dataSource {
            if source == headphoneDataSource {
                return true
            }
            if source == internalSpeakerDataSource {
                return false
            }
        }

        let normalized = deviceName.trimmingCharacters(in: .whitespacesAndNewlines).lowercased()

        // 2. Explicit headphone / headset form-factor names (checked before "monitor" so "In-Ear Monitor" stays headphones).
        if explicitHeadphoneKeywords.contains(where: { normalized.contains($0) }) {
            return true
        }

        // 3. Explicit loudspeaker names (checked before brand names so "Bose Speaker" or "Sony Speaker" stays speakers).
        if explicitSpeakerKeywords.contains(where: { normalized.contains($0) }) {
            return false
        }

        // 4. Common headphone/headset brands and model prefixes over Bluetooth or USB.
        if headphoneBrandKeywords.contains(where: { normalized.contains($0) }) {
            return true
        }

        // 5. Transport-type fallback.
        switch transportType {
        case kAudioDeviceTransportTypeBluetooth,
             kAudioDeviceTransportTypeBluetoothLE:
            // Bluetooth audio endpoints on calls are overwhelmingly headphones/earbuds unless named as a speaker above.
            return true
        case kAudioDeviceTransportTypeBuiltIn,
             kAudioDeviceTransportTypeHDMI,
             kAudioDeviceTransportTypeDisplayPort,
             kAudioDeviceTransportTypeAirPlay:
            return false
        default:
            // Conservative default for unknown/USB/virtual devices: enable AEC to avoid leaking echo.
            return false
        }
    }

    /// Thread-safe snapshot of the current default output route.
    public var currentRoute: AudioOutputRouteInfo {
        lock.withLock { cachedRoute }
    }

    /// Thread-safe indicator of whether the current output route is classified as headphones.
    public var isHeadphones: Bool {
        lock.withLock { cachedRoute.isHeadphones }
    }

    /// Thread-safe indicator of whether acoustic echo cancellation should be active (`!isHeadphones`).
    public var shouldEnableAEC: Bool {
        lock.withLock { !cachedRoute.isHeadphones }
    }

    /// Begins monitoring default output device and output data-source changes.
    public func start(onChange: (@Sendable (AudioOutputRouteInfo) -> Void)? = nil) {
        stop()

        let initialRoute = Self.queryCurrentDefaultOutputRoute()

        let defaultBlock: AudioObjectPropertyListenerBlock = { [weak self] _, _ in
            self?.handleDefaultOutputDeviceChanged()
        }

        var defaultAddress = AudioObjectPropertyAddress(
            mSelector: kAudioHardwarePropertyDefaultOutputDevice,
            mScope: kAudioObjectPropertyScopeGlobal,
            mElement: kAudioObjectPropertyElementMain
        )

        let defaultStatus = AudioObjectAddPropertyListenerBlock(
            AudioObjectID(kAudioObjectSystemObject),
            &defaultAddress,
            listenerQueue,
            defaultBlock
        )

        lock.lock()
        self.cachedRoute = initialRoute
        self.changeHandler = onChange
        self.isMonitoring = true
        if defaultStatus == noErr {
            self.defaultDeviceListenerBlock = defaultBlock
        }
        lock.unlock()

        if defaultStatus != noErr {
            CueLogger.shared.warn("aec", "Failed to register default output route listener (OSStatus \(defaultStatus))")
        }

        installDataSourceListener(for: initialRoute.deviceID)
    }

    /// Stops monitoring and removes all registered Core Audio property listeners cleanly.
    public func stop() {
        lock.lock()
        isMonitoring = false
        changeHandler = nil
        let defaultBlock = defaultDeviceListenerBlock
        defaultDeviceListenerBlock = nil
        let sourceBlock = dataSourceListenerBlock
        let sourceDeviceID = dataSourceListenerDeviceID
        dataSourceListenerBlock = nil
        dataSourceListenerDeviceID = kAudioObjectUnknown
        lock.unlock()

        if let defaultBlock {
            var defaultAddress = AudioObjectPropertyAddress(
                mSelector: kAudioHardwarePropertyDefaultOutputDevice,
                mScope: kAudioObjectPropertyScopeGlobal,
                mElement: kAudioObjectPropertyElementMain
            )
            let status = AudioObjectRemovePropertyListenerBlock(
                AudioObjectID(kAudioObjectSystemObject),
                &defaultAddress,
                listenerQueue,
                defaultBlock
            )
            if status != noErr {
                CueLogger.shared.warn("aec", "AudioObjectRemovePropertyListenerBlock (default output) returned OSStatus \(status)")
            }
        }

        removeDataSourceListener(deviceID: sourceDeviceID, block: sourceBlock)
    }

    // MARK: - Listener Handling

    private func handleDefaultOutputDeviceChanged() {
        let updated = Self.queryCurrentDefaultOutputRoute()

        lock.lock()
        guard isMonitoring else {
            lock.unlock()
            return
        }
        let previous = cachedRoute
        let callback = changeHandler
        let previousSourceDevice = dataSourceListenerDeviceID
        let shouldSwapSourceListener = previousSourceDevice != updated.deviceID
        cachedRoute = updated
        lock.unlock()

        if shouldSwapSourceListener {
            installDataSourceListener(for: updated.deviceID)
        }

        if updated != previous {
            callback?(updated)
        }
    }

    private func handleDataSourceChanged() {
        let updated = Self.queryCurrentDefaultOutputRoute()

        lock.lock()
        guard isMonitoring else {
            lock.unlock()
            return
        }
        let previous = cachedRoute
        let callback = changeHandler
        cachedRoute = updated
        lock.unlock()

        if updated != previous {
            callback?(updated)
        }
    }

    private func installDataSourceListener(for deviceID: AudioObjectID) {
        lock.lock()
        let oldBlock = dataSourceListenerBlock
        let oldDeviceID = dataSourceListenerDeviceID
        dataSourceListenerBlock = nil
        dataSourceListenerDeviceID = kAudioObjectUnknown
        let active = isMonitoring
        lock.unlock()

        removeDataSourceListener(deviceID: oldDeviceID, block: oldBlock)

        guard active, deviceID != kAudioObjectUnknown else { return }

        var address = AudioObjectPropertyAddress(
            mSelector: kAudioDevicePropertyDataSource,
            mScope: kAudioDevicePropertyScopeOutput,
            mElement: kAudioObjectPropertyElementMain
        )

        guard AudioObjectHasProperty(deviceID, &address) else { return }

        let block: AudioObjectPropertyListenerBlock = { [weak self] _, _ in
            self?.handleDataSourceChanged()
        }
        let status = AudioObjectAddPropertyListenerBlock(deviceID, &address, listenerQueue, block)
        guard status == noErr else { return }

        lock.lock()
        if isMonitoring {
            dataSourceListenerBlock = block
            dataSourceListenerDeviceID = deviceID
            lock.unlock()
        } else {
            lock.unlock()
            removeDataSourceListener(deviceID: deviceID, block: block)
        }
    }

    private func removeDataSourceListener(deviceID: AudioObjectID, block: AudioObjectPropertyListenerBlock?) {
        guard let block, deviceID != kAudioObjectUnknown else { return }
        var address = AudioObjectPropertyAddress(
            mSelector: kAudioDevicePropertyDataSource,
            mScope: kAudioDevicePropertyScopeOutput,
            mElement: kAudioObjectPropertyElementMain
        )
        _ = AudioObjectRemovePropertyListenerBlock(deviceID, &address, listenerQueue, block)
    }

    // MARK: - Core Audio Property Queries

    public static func queryCurrentDefaultOutputRoute() -> AudioOutputRouteInfo {
        guard let deviceID = queryDefaultOutputDeviceID(), deviceID != kAudioObjectUnknown else {
            return AudioOutputRouteInfo(
                deviceID: kAudioObjectUnknown,
                deviceName: "Unknown Output",
                transportType: kAudioDeviceTransportTypeUnknown,
                dataSource: nil,
                isHeadphones: false
            )
        }

        let name = queryDeviceName(deviceID: deviceID) ?? "Unknown Output"
        let transport = queryTransportType(deviceID: deviceID) ?? kAudioDeviceTransportTypeUnknown
        let dataSource = queryOutputDataSource(deviceID: deviceID)
        let headphones = isLikelyHeadphones(
            transportType: transport,
            dataSource: dataSource,
            deviceName: name
        )

        return AudioOutputRouteInfo(
            deviceID: deviceID,
            deviceName: name,
            transportType: transport,
            dataSource: dataSource,
            isHeadphones: headphones
        )
    }

    private static func queryDefaultOutputDeviceID() -> AudioObjectID? {
        var deviceID = AudioObjectID(kAudioObjectUnknown)
        var size = UInt32(MemoryLayout<AudioObjectID>.size)
        var address = AudioObjectPropertyAddress(
            mSelector: kAudioHardwarePropertyDefaultOutputDevice,
            mScope: kAudioObjectPropertyScopeGlobal,
            mElement: kAudioObjectPropertyElementMain
        )
        let status = AudioObjectGetPropertyData(
            AudioObjectID(kAudioObjectSystemObject),
            &address,
            0,
            nil,
            &size,
            &deviceID
        )
        guard status == noErr, deviceID != kAudioObjectUnknown else { return nil }
        return deviceID
    }

    private static func queryTransportType(deviceID: AudioObjectID) -> UInt32? {
        var transport: UInt32 = 0
        var size = UInt32(MemoryLayout<UInt32>.size)
        var address = AudioObjectPropertyAddress(
            mSelector: kAudioDevicePropertyTransportType,
            mScope: kAudioObjectPropertyScopeGlobal,
            mElement: kAudioObjectPropertyElementMain
        )
        let status = AudioObjectGetPropertyData(deviceID, &address, 0, nil, &size, &transport)
        return status == noErr ? transport : nil
    }

    private static func queryOutputDataSource(deviceID: AudioObjectID) -> UInt32? {
        var address = AudioObjectPropertyAddress(
            mSelector: kAudioDevicePropertyDataSource,
            mScope: kAudioDevicePropertyScopeOutput,
            mElement: kAudioObjectPropertyElementMain
        )
        guard AudioObjectHasProperty(deviceID, &address) else { return nil }
        var source: UInt32 = 0
        var size = UInt32(MemoryLayout<UInt32>.size)
        let status = AudioObjectGetPropertyData(deviceID, &address, 0, nil, &size, &source)
        return status == noErr ? source : nil
    }

    private static func queryDeviceName(deviceID: AudioObjectID) -> String? {
        var address = AudioObjectPropertyAddress(
            mSelector: kAudioObjectPropertyName,
            mScope: kAudioObjectPropertyScopeGlobal,
            mElement: kAudioObjectPropertyElementMain
        )
        var cfName: Unmanaged<CFString>?
        var size = UInt32(MemoryLayout<Unmanaged<CFString>?>.size)
        let status = AudioObjectGetPropertyData(deviceID, &address, 0, nil, &size, &cfName)
        guard status == noErr, let unmanaged = cfName else { return nil }
        return unmanaged.takeRetainedValue() as String
    }
}
