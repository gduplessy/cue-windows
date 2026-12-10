import AppKit
import CueCore
import Observation
import SwiftUI

final class StealthFloatingPanel: NSPanel {
    override var canBecomeKey: Bool { true }
    override var canBecomeMain: Bool { false }
}

/// Manages the main floating, non-activating, screen-share-invisible HUD panel (`sharingType = .none`).
@MainActor
final class HUDPanelController {
    private var panel: StealthFloatingPanel?
    nonisolated(unsafe) private var screenChangeObserver: NSObjectProtocol?
    nonisolated(unsafe) private var closeObserver: NSObjectProtocol?
    var onPanelHidden: (() -> Void)?

    init() {
        screenChangeObserver = NotificationCenter.default.addObserver(
            forName: NSApplication.didChangeScreenParametersNotification,
            object: nil,
            queue: .main
        ) { [weak self] _ in
            Task { @MainActor [weak self] in
                guard let self, let panel = self.panel else { return }
                self.ensurePanelOnScreen(panel)
            }
        }
    }

    deinit {
        if let observer = screenChangeObserver {
            NotificationCenter.default.removeObserver(observer)
        }
        if let observer = closeObserver {
            NotificationCenter.default.removeObserver(observer)
        }
    }

    func show<Content: View>(stealth: Bool, @ViewBuilder content: () -> Content) {
        if let panel {
            panel.sharingType = stealth ? .none : .readOnly
            ensurePanelOnScreen(panel)
            panel.orderFrontRegardless()
            return
        }

        let visibleFrame = Self.bestTargetScreenFrame()
        let width: CGFloat = min(400, max(340, visibleFrame.width - 36))
        let maxUsableHeight = max(420, visibleFrame.height - 24)
        let height: CGFloat = min(660, min(maxUsableHeight, max(420, visibleFrame.height - 60)))
        let origin = NSPoint(
            x: max(visibleFrame.minX + 12, visibleFrame.maxX - width - 18),
            y: max(visibleFrame.minY + 12, visibleFrame.maxY - height - 18)
        )

        let panel = StealthFloatingPanel(
            contentRect: NSRect(origin: origin, size: NSSize(width: width, height: height)),
            styleMask: [.nonactivatingPanel, .titled, .closable, .resizable, .fullSizeContentView],
            backing: .buffered,
            defer: false
        )

        panel.titleVisibility = .hidden
        panel.titlebarAppearsTransparent = true
        panel.standardWindowButton(.closeButton)?.isHidden = true
        panel.standardWindowButton(.miniaturizeButton)?.isHidden = true
        panel.standardWindowButton(.zoomButton)?.isHidden = true

        panel.isFloatingPanel = true
        panel.level = .floating
        panel.collectionBehavior = [.canJoinAllSpaces, .fullScreenAuxiliary]
        panel.isOpaque = false
        panel.backgroundColor = .clear
        panel.hasShadow = true
        panel.isMovableByWindowBackground = true
        panel.becomesKeyOnlyIfNeeded = true
        panel.hidesOnDeactivate = false
        panel.minSize = NSSize(width: 340, height: 420)
        panel.sharingType = stealth ? .none : .readOnly

        let hosting = NSHostingView(rootView: content())
        hosting.wantsLayer = true
        hosting.layer?.cornerRadius = HUDTheme.panelCornerRadius
        hosting.layer?.masksToBounds = true
        panel.contentView = hosting

        panel.orderFrontRegardless()
        self.panel = panel

        if let closeObserver {
            NotificationCenter.default.removeObserver(closeObserver)
        }
        closeObserver = NotificationCenter.default.addObserver(
            forName: NSWindow.willCloseNotification,
            object: panel,
            queue: .main
        ) { [weak self] _ in
            Task { @MainActor [weak self] in
                self?.onPanelHidden?()
            }
        }
    }

    func hide() {
        panel?.orderOut(nil)
        onPanelHidden?()
    }

    var isVisible: Bool {
        panel?.isVisible ?? false
    }

    func updateStealth(_ stealth: Bool) {
        panel?.sharingType = stealth ? .none : .readOnly
    }

    /// Ensures the floating panel remains reachable on a connected display after an external
    /// monitor disconnects or display geometry changes.
    private func ensurePanelOnScreen(_ panel: NSPanel) {
        let currentFrame = panel.frame
        let hasUsableIntersection = NSScreen.screens.contains { screen in
            let intersection = screen.visibleFrame.intersection(currentFrame)
            return !intersection.isNull && intersection.width >= 80 && intersection.height >= 60
        }
        guard !hasUsableIntersection else { return }

        let targetFrame = Self.bestTargetScreenFrame()
        let clampedWidth = min(max(currentFrame.width, panel.minSize.width), max(panel.minSize.width, targetFrame.width - 24))
        let clampedHeight = min(max(currentFrame.height, panel.minSize.height), max(panel.minSize.height, targetFrame.height - 24))
        let origin = NSPoint(
            x: max(targetFrame.minX + 12, targetFrame.maxX - clampedWidth - 18),
            y: max(targetFrame.minY + 12, targetFrame.maxY - clampedHeight - 18)
        )
        panel.setFrame(NSRect(origin: origin, size: NSSize(width: clampedWidth, height: clampedHeight)), display: true, animate: true)
    }

    static func bestTargetScreenFrame() -> NSRect {
        if let main = NSScreen.main {
            return main.visibleFrame
        }
        let mouseLocation = NSEvent.mouseLocation
        if let cursorScreen = NSScreen.screens.first(where: { $0.frame.contains(mouseLocation) }) {
            return cursorScreen.visibleFrame
        }
        if let first = NSScreen.screens.first {
            return first.visibleFrame
        }
        return NSRect(x: 0, y: 0, width: 1440, height: 900)
    }
}

/// Live observable backing state for the floating hidden-HUD auto-end countdown banner so
/// `secondsRemaining` updates in place without tearing down or recreating the `NSPanel`.
@MainActor
@Observable
final class AutoEndBannerState {
    var pending: PendingAutoEnd?
    var onKeepListening: (() -> Void)?
    var onEndNow: (() -> Void)?
}

/// Manages a compact one-click floating banner for call detection and hidden-HUD auto-end countdowns.
@MainActor
final class CallBannerController {
    private enum BannerMode {
        case callDetected
        case autoEndCountdown
    }

    private var panel: StealthFloatingPanel?
    private var activeMode: BannerMode?
    private let autoEndState = AutoEndBannerState()

    func show(
        call: DetectedCall,
        stealth: Bool,
        onStart: @escaping () -> Void,
        onDismiss: @escaping () -> Void
    ) {
        dismiss()

        let panel = makeBannerPanel(stealth: stealth)
        let view = CallDetectedBannerView(
            call: call,
            onStart: { [weak self] in
                self?.dismiss()
                onStart()
            },
            onDismiss: { [weak self] in
                self?.dismiss()
                onDismiss()
            }
        )
        let hosting = NSHostingView(rootView: view)
        hosting.wantsLayer = true
        hosting.layer?.cornerRadius = HUDTheme.panelCornerRadius
        hosting.layer?.masksToBounds = true
        panel.contentView = hosting
        panel.orderFrontRegardless()
        self.panel = panel
        self.activeMode = .callDetected
    }

    func showAutoEndCountdown(
        _ pending: PendingAutoEnd,
        stealth: Bool,
        onKeepListening: @escaping () -> Void,
        onEndNow: @escaping () -> Void
    ) {
        if activeMode == .autoEndCountdown, let panel {
            autoEndState.pending = pending
            autoEndState.onKeepListening = onKeepListening
            autoEndState.onEndNow = onEndNow
            panel.sharingType = stealth ? .none : .readOnly
            if !panel.isVisible {
                panel.orderFrontRegardless()
            }
            return
        }

        dismiss()
        autoEndState.pending = pending
        autoEndState.onKeepListening = onKeepListening
        autoEndState.onEndNow = onEndNow

        let panel = makeBannerPanel(stealth: stealth)
        let hosting = NSHostingView(rootView: AutoEndCountdownBannerView(state: autoEndState))
        hosting.wantsLayer = true
        hosting.layer?.cornerRadius = HUDTheme.panelCornerRadius
        hosting.layer?.masksToBounds = true
        panel.contentView = hosting
        panel.orderFrontRegardless()
        self.panel = panel
        self.activeMode = .autoEndCountdown
    }

    func updateStealth(_ enabled: Bool) {
        panel?.sharingType = enabled ? .none : .readOnly
    }

    func dismissCallDetected() {
        guard activeMode == .callDetected else { return }
        dismiss()
    }

    func dismissAutoEndCountdown() {
        guard activeMode == .autoEndCountdown else { return }
        dismiss()
    }

    func dismiss() {
        panel?.orderOut(nil)
        panel = nil
        activeMode = nil
        autoEndState.pending = nil
        autoEndState.onKeepListening = nil
        autoEndState.onEndNow = nil
    }

    private func makeBannerPanel(stealth: Bool) -> StealthFloatingPanel {
        let visibleFrame = HUDPanelController.bestTargetScreenFrame()
        let width: CGFloat = min(356, max(280, visibleFrame.width - 36))
        let height: CGFloat = 72
        let origin = NSPoint(
            x: max(visibleFrame.minX + 12, visibleFrame.maxX - width - 18),
            y: max(visibleFrame.minY + 12, visibleFrame.maxY - height - 18)
        )

        let panel = StealthFloatingPanel(
            contentRect: NSRect(origin: origin, size: NSSize(width: width, height: height)),
            styleMask: [.nonactivatingPanel, .borderless],
            backing: .buffered,
            defer: false
        )
        panel.isFloatingPanel = true
        panel.level = .statusBar
        panel.collectionBehavior = [.canJoinAllSpaces, .fullScreenAuxiliary]
        panel.isOpaque = false
        panel.backgroundColor = .clear
        panel.hasShadow = true
        panel.hidesOnDeactivate = false
        panel.sharingType = stealth ? .none : .readOnly
        return panel
    }
}

struct AutoEndCountdownBannerView: View {
    let state: AutoEndBannerState

    @State private var isHoveringKeep = false
    @State private var isHoveringEnd = false
    @State private var pulse = false

    var body: some View {
        HStack(spacing: 10) {
            ZStack {
                Circle()
                    .stroke(HUDTheme.amber.opacity(pulse ? 0.0 : 0.45), lineWidth: 1.5)
                    .frame(width: 9, height: 9)
                    .scaleEffect(pulse ? 2.1 : 1.0)
                    .onAppear {
                        pulse = false
                        withAnimation(.easeOut(duration: 1.6).repeatForever(autoreverses: false)) {
                            pulse = true
                        }
                    }

                Circle()
                    .fill(HUDTheme.amber)
                    .frame(width: 9, height: 9)
                    .shadow(color: HUDTheme.amber.opacity(0.55), radius: 3)
            }
            .frame(width: 18, height: 18)

            VStack(alignment: .leading, spacing: 2) {
                Text(state.pending?.reason.countdownTitle ?? "Call ending")
                    .font(.system(size: 12.5, weight: .semibold))
                    .foregroundStyle(.primary)
                    .lineLimit(1)
                    .truncationMode(.tail)

                Text(state.pending?.countdownActionSubtitle ?? "Saving…")
                    .font(.system(size: 11, weight: .medium).monospacedDigit())
                    .foregroundStyle(HUDTheme.amber)
                    .lineLimit(1)
            }

            Spacer(minLength: 4)

            HStack(spacing: 6) {
                Button(action: { state.onKeepListening?() }) {
                    Text("Keep")
                        .font(.system(size: 11, weight: .semibold))
                        .foregroundStyle(.primary)
                        .lineLimit(1)
                        .fixedSize(horizontal: true, vertical: false)
                        .padding(.horizontal, 10)
                        .padding(.vertical, 5.5)
                        .background(
                            Capsule()
                                .fill(Color.white.opacity(isHoveringKeep ? 0.16 : 0.10))
                        )
                        .overlay(
                            Capsule()
                                .strokeBorder(Color.white.opacity(0.18), lineWidth: 0.75)
                        )
                }
                .buttonStyle(.plain)
                .contentShape(Capsule())
                .onHover { isHoveringKeep = $0 }
                .animation(.snappy(duration: 0.15), value: isHoveringKeep)
                .help("Keep listening and cancel auto-end")

                Button(action: { state.onEndNow?() }) {
                    Text("End Now")
                        .font(.system(size: 11, weight: .semibold))
                        .foregroundStyle(HUDTheme.amber)
                        .lineLimit(1)
                        .fixedSize(horizontal: true, vertical: false)
                        .padding(.horizontal, 10)
                        .padding(.vertical, 5.5)
                        .background(
                            Capsule()
                                .fill(HUDTheme.amber.opacity(isHoveringEnd ? 0.30 : 0.18))
                        )
                        .overlay(
                            Capsule()
                                .strokeBorder(HUDTheme.amber.opacity(0.48), lineWidth: 0.75)
                        )
                }
                .buttonStyle(.plain)
                .contentShape(Capsule())
                .onHover { isHoveringEnd = $0 }
                .animation(.snappy(duration: 0.15), value: isHoveringEnd)
                .help("Stop listening and save call notes now")
            }
            .fixedSize()
        }
        .padding(.horizontal, 14)
        .padding(.vertical, 12)
        .frame(maxWidth: .infinity, maxHeight: .infinity)
        .background(HUDTheme.amber.opacity(0.08))
        .hudPanelChrome()
    }
}

struct CallDetectedBannerView: View {
    let call: DetectedCall
    let onStart: () -> Void
    let onDismiss: () -> Void

    @State private var isHoveringStart = false
    @State private var isHoveringDismiss = false

    private var appIcon: NSImage? {
        if let icon = NSRunningApplication(processIdentifier: call.pid)?.icon {
            return icon
        }
        if !call.bundleID.isEmpty,
           let appURL = NSWorkspace.shared.urlForApplication(withBundleIdentifier: call.bundleID) {
            return NSWorkspace.shared.icon(forFile: appURL.path)
        }
        return nil
    }

    var body: some View {
        HStack(spacing: 11) {
            appBadge

            VStack(alignment: .leading, spacing: 2) {
                Text(call.appName)
                    .font(.system(size: 13, weight: .semibold))
                    .foregroundStyle(.primary)
                    .lineLimit(1)
                Text(call.cameraActive ? "Video call detected · Start Cue?" : "Call audio active · Start Cue?")
                    .font(.system(size: 11))
                    .foregroundStyle(.secondary)
                    .lineLimit(1)
            }

            Spacer(minLength: 6)

            Button(action: onStart) {
                HStack(spacing: 4) {
                    Image(systemName: "waveform")
                        .font(.system(size: 10, weight: .semibold))
                    Text("Start")
                        .font(.system(size: 11.5, weight: .semibold))
                }
                .foregroundStyle(.white)
                .padding(.horizontal, 11)
                .padding(.vertical, 6)
                .background(
                    Capsule()
                        .fill(Color.accentColor.opacity(isHoveringStart ? 1.0 : 0.88))
                )
                .overlay(
                    Capsule()
                        .strokeBorder(Color.white.opacity(0.22), lineWidth: 0.75)
                )
            }
            .buttonStyle(.plain)
            .contentShape(Capsule())
            .onHover { isHoveringStart = $0 }
            .animation(.snappy(duration: 0.15), value: isHoveringStart)

            Button(action: onDismiss) {
                Image(systemName: "xmark")
                    .font(.system(size: 9.5, weight: .semibold))
                    .foregroundStyle(isHoveringDismiss ? .primary : .secondary)
                    .frame(width: 22, height: 22)
                    .background(
                        Circle()
                            .fill(isHoveringDismiss ? Color.white.opacity(0.12) : Color.clear)
                    )
            }
            .buttonStyle(.plain)
            .contentShape(Circle())
            .onHover { isHoveringDismiss = $0 }
            .animation(.snappy(duration: 0.15), value: isHoveringDismiss)
            .help("Dismiss")
        }
        .padding(.horizontal, 14)
        .padding(.vertical, 12)
        .frame(maxWidth: .infinity, maxHeight: .infinity)
        .hudPanelChrome()
    }

    @ViewBuilder
    private var appBadge: some View {
        if let icon = appIcon {
            ZStack(alignment: .bottomTrailing) {
                Image(nsImage: icon)
                    .resizable()
                    .interpolation(.high)
                    .scaledToFit()
                    .frame(width: 28, height: 28)
                    .clipShape(RoundedRectangle(cornerRadius: 7, style: .continuous))

                Circle()
                    .fill(Color.green)
                    .frame(width: 8, height: 8)
                    .overlay(
                        Circle()
                            .strokeBorder(Color.black.opacity(0.75), lineWidth: 1.5)
                    )
                    .offset(x: 2, y: 2)
            }
            .frame(width: 32, height: 32)
        } else {
            ZStack {
                RoundedRectangle(cornerRadius: 9, style: .continuous)
                    .fill(Color.green.opacity(0.18))
                    .frame(width: 32, height: 32)
                    .overlay(
                        RoundedRectangle(cornerRadius: 9, style: .continuous)
                            .strokeBorder(Color.green.opacity(0.32), lineWidth: 0.75)
                    )
                Image(systemName: call.cameraActive ? "video.fill" : "waveform")
                    .font(.system(size: 13.5, weight: .semibold))
                    .foregroundStyle(.green)
            }
        }
    }
}
