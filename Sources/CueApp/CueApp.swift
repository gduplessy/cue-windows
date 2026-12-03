import AppKit
import CueCore
import SwiftUI

@main
struct CueLauncher {
    static func main() {
        if let flagIndex = CommandLine.arguments.firstIndex(of: "--export-demo-screenshots"),
           flagIndex + 1 < CommandLine.arguments.count {
            DemoScreenshotRenderer.renderAndExit(to: CommandLine.arguments[flagIndex + 1])
        }

        let app = NSApplication.shared
        let delegate = AppDelegate()
        app.delegate = delegate
        app.setActivationPolicy(.accessory)
        app.run()
    }
}

@MainActor
final class AppDelegate: NSObject, NSApplicationDelegate {
    private let settingsStore = SettingsStore()
    private let releaseUpdater = ReleaseUpdater()
    private lazy var orchestrator = CallOrchestrator(settingsStore: settingsStore)
    private let callDetector = CallDetector()
    private let detectedCallState = DetectedCallState()
    private let hudController = HUDPanelController()
    private let bannerController = CallBannerController()
    private var settingsWindow: NSWindow?
    private var statusItem: NSStatusItem?
    private var appUpdateMenuItem: NSMenuItem?
    private var statusUpdateBannerItem: NSMenuItem?
    private var statusUpdateBannerSeparator: NSMenuItem?
    private var statusCheckForUpdatesItem: NSMenuItem?
    private var startupUpdateTask: Task<Void, Never>?

    func applicationDidFinishLaunching(_ notification: Notification) {
        setupMainMenu()
        setupOrchestratorCallbacks()
        hudController.onPanelHidden = { [weak self] in
            guard let self else { return }
            self.syncAutoEndBanner(for: self.orchestrator.pendingAutoEnd)
        }
        setupMenuBar()
        releaseUpdater.onStateChanged = { [weak self] state in
            self?.refreshUpdateMenuItems(for: state)
        }
        refreshUpdateMenuItems(for: releaseUpdater.state)
        setupCallDetector()
        showHUD()
        scheduleBackgroundUpdateCheckIfNeeded()
    }

    private func setupOrchestratorCallbacks() {
        orchestrator.onSessionStateChanged = { [weak self] newState in
            guard let self else { return }
            if newState == .idle {
                // Keep `activeCallKey` when the user manually ended mid-call or auto-ended on
                // silence while the call app may still be active, so the detection banner does
                // not immediately reappear ~4s later and jeopardize the Resume safety net.
                let preserveActiveKey: String?
                switch self.orchestrator.lastCallEndReason {
                case .osCallEnded, .appTerminated, .switchedToNewCall, .systemSleep:
                    preserveActiveKey = nil
                case .none, .deepSilence, .farewellSilence:
                    preserveActiveKey = self.orchestrator.lastEndedTrackedFamilyKey
                }
                self.callDetector.setMode(.idleDiscovery, preserveActiveCallKey: preserveActiveKey)
                self.bannerController.dismissAutoEndCountdown()
            } else {
                self.detectedCallState.activeCall = nil
                self.bannerController.dismissCallDetected()
                if newState == .starting || self.callDetector.mode == .idleDiscovery {
                    self.callDetector.setMode(.activeMonitoring(trackedFamilyKey: self.orchestrator.trackedFamilyKey))
                }
            }
            self.syncCallDetectorPolling()
        }

        orchestrator.onTrackedFamilyChanged = { [weak self] familyKey in
            self?.callDetector.bindTrackedFamily(familyKey)
        }

        orchestrator.onPendingAutoEndChanged = { [weak self] pending in
            self?.syncAutoEndBanner(for: pending)
        }
    }

    func applicationWillTerminate(_ notification: Notification) {
        CueLogger.shared.info("app", "Terminating Cue — stopping call detector and managed child processes")
        startupUpdateTask?.cancel()
        startupUpdateTask = nil
        hudController.onPanelHidden = nil
        orchestrator.onPendingAutoEndChanged = nil
        callDetector.stop()
        detectedCallState.activeCall = nil
        bannerController.dismiss()
        hudController.hide()
        // Synchronously terminate all registered claude/codex child processes so zero orphans survive quit.
        ManagedProcessRegistry.shared.terminateAll()
    }

    private func setupMainMenu() {
        let mainMenu = NSMenu()

        // App menu
        let appMenuItem = NSMenuItem()
        let appMenu = NSMenu(title: "Cue")
        appMenu.addItem(
            withTitle: "About Cue",
            action: #selector(NSApplication.orderFrontStandardAboutPanel(_:)),
            keyEquivalent: ""
        )
        let checkForUpdatesItem = NSMenuItem(
            title: "Check for Updates…",
            action: #selector(handleCheckForUpdates),
            keyEquivalent: ""
        )
        checkForUpdatesItem.target = self
        appMenu.addItem(checkForUpdatesItem)
        self.appUpdateMenuItem = checkForUpdatesItem
        appMenu.addItem(.separator())
        let settingsItem = NSMenuItem(
            title: "Settings…",
            action: #selector(handleOpenSettings),
            keyEquivalent: ","
        )
        settingsItem.target = self
        appMenu.addItem(settingsItem)
        appMenu.addItem(.separator())
        let quitItem = NSMenuItem(
            title: "Quit Cue",
            action: #selector(handleQuit),
            keyEquivalent: "q"
        )
        quitItem.target = self
        appMenu.addItem(quitItem)
        appMenuItem.submenu = appMenu
        mainMenu.addItem(appMenuItem)

        // Edit menu — required so Cmd+C/V/X/A/Z and Shift+Cmd+Z work in Settings and HUD text inputs
        let editMenuItem = NSMenuItem()
        let editMenu = NSMenu(title: "Edit")
        editMenu.addItem(withTitle: "Undo", action: Selector(("undo:")), keyEquivalent: "z")
        let redoItem = NSMenuItem(title: "Redo", action: Selector(("redo:")), keyEquivalent: "z")
        redoItem.keyEquivalentModifierMask = [.command, .shift]
        editMenu.addItem(redoItem)
        editMenu.addItem(.separator())
        editMenu.addItem(withTitle: "Cut", action: #selector(NSText.cut(_:)), keyEquivalent: "x")
        editMenu.addItem(withTitle: "Copy", action: #selector(NSText.copy(_:)), keyEquivalent: "c")
        editMenu.addItem(withTitle: "Paste", action: #selector(NSText.paste(_:)), keyEquivalent: "v")
        editMenu.addItem(withTitle: "Select All", action: #selector(NSText.selectAll(_:)), keyEquivalent: "a")
        editMenuItem.submenu = editMenu
        mainMenu.addItem(editMenuItem)

        // Window menu
        let windowMenuItem = NSMenuItem()
        let windowMenu = NSMenu(title: "Window")
        let clearHUDWindowItem = NSMenuItem(
            title: "Clear HUD",
            action: #selector(handleClearHUD),
            keyEquivalent: "k"
        )
        clearHUDWindowItem.target = self
        windowMenu.addItem(clearHUDWindowItem)
        windowMenu.addItem(.separator())
        windowMenu.addItem(
            withTitle: "Close",
            action: #selector(NSWindow.performClose(_:)),
            keyEquivalent: "w"
        )
        windowMenuItem.submenu = windowMenu
        mainMenu.addItem(windowMenuItem)

        NSApp.mainMenu = mainMenu
        NSApp.windowsMenu = windowMenu
    }

    private func setupMenuBar() {
        let item = NSStatusBar.system.statusItem(withLength: NSStatusItem.variableLength)
        if let button = item.button {
            button.image = NSImage(systemSymbolName: "waveform.and.magnifyingglass", accessibilityDescription: "Cue")
            button.image?.isTemplate = true
        }
        item.menu = buildMenu()
        self.statusItem = item
    }

    private func buildMenu() -> NSMenu {
        let menu = NSMenu()
        menu.autoenablesItems = false

        let updateBanner = NSMenuItem(
            title: "Update Available…",
            action: #selector(handleOpenUpdateInSettings),
            keyEquivalent: ""
        )
        updateBanner.target = self
        updateBanner.image = NSImage(systemSymbolName: "arrow.down.circle.fill", accessibilityDescription: "Update Available")
        updateBanner.isHidden = true
        menu.addItem(updateBanner)
        self.statusUpdateBannerItem = updateBanner

        let updateSeparator = NSMenuItem.separator()
        updateSeparator.isHidden = true
        menu.addItem(updateSeparator)
        self.statusUpdateBannerSeparator = updateSeparator

        let toggleHUD = NSMenuItem(title: "Show / Focus Cue HUD", action: #selector(handleShowHUD), keyEquivalent: "h")
        toggleHUD.keyEquivalentModifierMask = [.command, .shift]
        toggleHUD.target = self
        menu.addItem(toggleHUD)

        let startLive = NSMenuItem(title: "Start Live Call Assist", action: #selector(handleStartLive), keyEquivalent: "l")
        startLive.keyEquivalentModifierMask = [.command, .shift]
        startLive.target = self
        menu.addItem(startLive)

        let stopCall = NSMenuItem(title: "End Call & Export Markdown", action: #selector(handleStopCall), keyEquivalent: "")
        stopCall.target = self
        menu.addItem(stopCall)

        let clearHUD = NSMenuItem(title: "Clear HUD", action: #selector(handleClearHUD), keyEquivalent: "k")
        clearHUD.target = self
        menu.addItem(clearHUD)

        menu.addItem(.separator())

        let openExports = NSMenuItem(title: "Open Saved Call Notes Folder", action: #selector(handleOpenExports), keyEquivalent: "")
        openExports.target = self
        menu.addItem(openExports)

        let openMemory = NSMenuItem(title: "Open Memory Folder", action: #selector(handleOpenMemoryFolder), keyEquivalent: "")
        openMemory.target = self
        menu.addItem(openMemory)

        let openLogs = NSMenuItem(title: "Open Diagnostic Log (cue.log)", action: #selector(handleOpenLogs), keyEquivalent: "")
        openLogs.target = self
        menu.addItem(openLogs)

        let openLogsDir = NSMenuItem(title: "Open Logs & Traces Folder", action: #selector(handleOpenLogsFolder), keyEquivalent: "")
        openLogsDir.target = self
        menu.addItem(openLogsDir)

        let settingsItem = NSMenuItem(title: "Settings…", action: #selector(handleOpenSettings), keyEquivalent: ",")
        settingsItem.target = self
        menu.addItem(settingsItem)

        let checkUpdatesItem = NSMenuItem(title: "Check for Updates…", action: #selector(handleCheckForUpdates), keyEquivalent: "")
        checkUpdatesItem.target = self
        menu.addItem(checkUpdatesItem)
        self.statusCheckForUpdatesItem = checkUpdatesItem

        menu.addItem(.separator())

        let quitItem = NSMenuItem(title: "Quit Cue", action: #selector(handleQuit), keyEquivalent: "q")
        quitItem.target = self
        menu.addItem(quitItem)

        return menu
    }

    private func setupCallDetector() {
        callDetector.onCallDetected = { [weak self] detected in
            guard let self else { return }
            guard self.settingsStore.settings.autoDetectCalls, self.orchestrator.state == .idle else { return }
            self.detectedCallState.activeCall = detected
            self.bannerController.show(
                call: detected,
                stealth: self.settingsStore.settings.stealthModeEnabled,
                onStart: { [weak self] in
                    self?.startSession(for: detected)
                },
                onDismiss: { [weak self] in
                    self?.dismissDetectedCall()
                }
            )
        }

        callDetector.onCallEnded = { [weak self] in
            self?.detectedCallState.activeCall = nil
            self?.bannerController.dismissCallDetected()
        }

        callDetector.onMonitoringSnapshot = { [weak self] snapshot in
            self?.orchestrator.handleCallMonitoringSnapshot(snapshot)
        }

        callDetector.onTrackedAppTerminated = { [weak self] familyKey in
            self?.orchestrator.handleTrackedAppTerminated(familyKey)
        }

        callDetector.onSystemWillSleep = { [weak self] date in
            self?.orchestrator.handleSystemWillSleep(at: date)
        }

        callDetector.onSystemDidWake = { [weak self] date, sleepDuration in
            self?.orchestrator.handleSystemDidWake(at: date, sleepDuration: sleepDuration)
        }

        callDetector.setMode(.idleDiscovery)
        syncCallDetectorPolling()
    }

    private func syncCallDetectorPolling() {
        let settings = settingsStore.settings
        let shouldPoll = orchestrator.state == .idle
            ? settings.autoDetectCalls
            : settings.autoEndCalls
        if shouldPoll {
            callDetector.start()
        } else {
            callDetector.stop()
            if orchestrator.state == .idle {
                detectedCallState.activeCall = nil
                bannerController.dismissCallDetected()
            }
        }
    }

    private func syncAutoEndBanner(for pending: PendingAutoEnd?) {
        guard let pending, !hudController.isVisible else {
            bannerController.dismissAutoEndCountdown()
            return
        }
        bannerController.showAutoEndCountdown(
            pending,
            stealth: settingsStore.settings.stealthModeEnabled,
            onKeepListening: { [weak self] in
                self?.orchestrator.keepListening()
            },
            onEndNow: { [weak self] in
                guard let self else { return }
                self.bannerController.dismissAutoEndCountdown()
                Task {
                    await self.orchestrator.confirmAutoEndNow()
                }
            }
        )
    }

    private func handleStealthChanged(_ stealth: Bool) {
        hudController.updateStealth(stealth)
        bannerController.updateStealth(stealth)
    }

    private func handleAutoDetectCallsChanged(_ enabled: Bool) {
        syncCallDetectorPolling()
    }

    private func handleAutoEndCallsChanged(_ enabled: Bool) {
        orchestrator.handleAutoEndSettingChanged(enabled)
        syncCallDetectorPolling()
    }

    private func startSession(for detected: DetectedCall) {
        detectedCallState.activeCall = nil
        bannerController.dismiss()
        showHUD()
        Task {
            await orchestrator.startSession(
                callLabel: detected.appName,
                origin: .from(detected),
                enableAudioCapture: true
            )
        }
    }

    private func startManualOrDetectedSession() {
        if let active = detectedCallState.activeCall {
            startSession(for: active)
            return
        }
        detectedCallState.activeCall = nil
        bannerController.dismiss()
        showHUD()
        Task {
            await orchestrator.startSession(
                callLabel: "Live Call",
                origin: .manual,
                enableAudioCapture: true
            )
        }
    }

    private func stopActiveSession() {
        Task {
            if orchestrator.pendingAutoEnd != nil {
                await orchestrator.confirmAutoEndNow()
            } else {
                await orchestrator.stopSessionAndExport()
            }
        }
    }

    private func dismissDetectedCall() {
        detectedCallState.activeCall = nil
        bannerController.dismissCallDetected()
        callDetector.dismissCurrentDetection()
    }

    private func showHUD() {
        hudController.show(stealth: settingsStore.settings.stealthModeEnabled) {
            HUDView(
                orchestrator: orchestrator,
                settingsStore: settingsStore,
                detectedCallState: detectedCallState,
                onToggleStealth: { [weak self] stealth in
                    self?.handleStealthChanged(stealth)
                },
                onOpenSettings: { [weak self] in
                    self?.handleOpenSettings()
                },
                onStartDetectedCall: { [weak self] call in
                    self?.startSession(for: call)
                },
                onDismissDetectedCall: { [weak self] in
                    self?.dismissDetectedCall()
                },
                onCloseHUD: { [weak self] in
                    self?.hudController.hide()
                },
                onStartListening: { [weak self] in
                    self?.startManualOrDetectedSession()
                },
                onStopListening: { [weak self] in
                    self?.stopActiveSession()
                }
            )
        }
        bannerController.dismissAutoEndCountdown()
    }

    @objc private func handleShowHUD() {
        showHUD()
    }

    @objc private func handleStartLive() {
        startManualOrDetectedSession()
    }

    @objc private func handleStopCall() {
        stopActiveSession()
    }

    @objc private func handleClearHUD() {
        orchestrator.clearUI()
    }

    @objc private func handleOpenExports() {
        let dir = (settingsStore.settings.exportDirectory as NSString).expandingTildeInPath
        try? FileManager.default.createDirectory(atPath: dir, withIntermediateDirectories: true)
        NSWorkspace.shared.open(URL(fileURLWithPath: dir))
    }

    @objc private func handleOpenMemoryFolder() {
        let currentSettings = settingsStore.settings
        let store = MarkdownMemoryStore.shared(for: currentSettings.memoryDirectory)
        Task {
            try? await store.ensureVaultInitialized(
                userDisplayName: currentSettings.userDisplayName,
                userContext: currentSettings.userContext
            )
            let path = await store.directoryPath
            NSWorkspace.shared.open(URL(fileURLWithPath: path))
        }
    }

    @objc private func handleOpenLogs() {
        let path = CueLogger.shared.logPath
        if !FileManager.default.fileExists(atPath: path) {
            CueLogger.shared.info("app", "Opened diagnostic log")
        }
        NSWorkspace.shared.open(URL(fileURLWithPath: path))
    }

    @objc private func handleOpenLogsFolder() {
        NSWorkspace.shared.open(URL(fileURLWithPath: CueLogger.shared.logsDirectoryPath))
    }

    @objc private func handleOpenSettings() {
        if let settingsWindow {
            NSApp.activate(ignoringOtherApps: true)
            settingsWindow.makeKeyAndOrderFront(nil)
            return
        }

        let window = NSWindow(
            contentRect: NSRect(x: 0, y: 0, width: 540, height: 520),
            styleMask: [.titled, .closable, .miniaturizable, .resizable],
            backing: .buffered,
            defer: false
        )
        window.minSize = NSSize(width: 480, height: 440)
        window.title = "Cue Settings"
        window.center()
        window.isReleasedWhenClosed = false
        window.contentView = NSHostingView(rootView: SettingsView(
            settingsStore: settingsStore,
            releaseUpdater: releaseUpdater,
            orchestrator: orchestrator,
            onStealthChanged: { [weak self] stealth in
                self?.handleStealthChanged(stealth)
            },
            onAutoDetectCallsChanged: { [weak self] enabled in
                self?.handleAutoDetectCallsChanged(enabled)
            },
            onAutoEndCallsChanged: { [weak self] enabled in
                self?.handleAutoEndCallsChanged(enabled)
            }
        ))
        NSApp.activate(ignoringOtherApps: true)
        window.makeKeyAndOrderFront(nil)
        self.settingsWindow = window
    }

    private func scheduleBackgroundUpdateCheckIfNeeded() {
        guard settingsStore.settings.autoCheckForUpdates else { return }
        guard Bundle.main.bundleURL.pathExtension.lowercased() == "app" else { return }

        startupUpdateTask?.cancel()
        startupUpdateTask = Task { [weak self] in
            try? await Task.sleep(for: .seconds(5))
            guard !Task.isCancelled, let self else { return }
            guard self.settingsStore.settings.autoCheckForUpdates else { return }
            await self.releaseUpdater.checkForUpdates(userInitiated: false)
        }
    }

    private func refreshUpdateMenuItems(for state: UpdateState) {
        switch state {
        case .available(let release):
            let versionLabel = "v\(release.version)"
            statusUpdateBannerItem?.title = "Update Available: Cue \(versionLabel)…"
            statusUpdateBannerItem?.isHidden = false
            statusUpdateBannerItem?.isEnabled = true
            statusUpdateBannerSeparator?.isHidden = false

            statusCheckForUpdatesItem?.title = "Check for Updates… (\(versionLabel) Ready)"
            statusCheckForUpdatesItem?.isEnabled = true

            appUpdateMenuItem?.title = "Update Available (\(versionLabel))…"
            appUpdateMenuItem?.isEnabled = true

            if let button = statusItem?.button {
                button.title = " •"
                button.imagePosition = .imageLeading
                button.toolTip = "Cue — Update \(versionLabel) available"
            }

        case .checking:
            statusCheckForUpdatesItem?.title = "Checking for Updates…"
            statusCheckForUpdatesItem?.isEnabled = false
            appUpdateMenuItem?.title = "Checking for Updates…"
            appUpdateMenuItem?.isEnabled = false

        case .downloading(let progress):
            let percent = Int((progress * 100).rounded())
            statusUpdateBannerItem?.title = "Downloading Cue Update (\(percent)%)…"
            statusUpdateBannerItem?.isHidden = false
            statusUpdateBannerItem?.isEnabled = true
            statusUpdateBannerSeparator?.isHidden = false
            statusCheckForUpdatesItem?.isEnabled = false
            appUpdateMenuItem?.isEnabled = false

        case .installing:
            statusUpdateBannerItem?.title = "Installing Cue Update…"
            statusUpdateBannerItem?.isHidden = false
            statusUpdateBannerItem?.isEnabled = true
            statusUpdateBannerSeparator?.isHidden = false
            statusCheckForUpdatesItem?.isEnabled = false
            appUpdateMenuItem?.isEnabled = false

        case .idle, .upToDate, .failed:
            statusUpdateBannerItem?.isHidden = true
            statusUpdateBannerSeparator?.isHidden = true

            statusCheckForUpdatesItem?.title = "Check for Updates…"
            statusCheckForUpdatesItem?.isEnabled = true

            appUpdateMenuItem?.title = "Check for Updates…"
            appUpdateMenuItem?.isEnabled = true

            if let button = statusItem?.button {
                button.title = ""
                button.toolTip = "Cue"
            }
        }
    }

    @objc private func handleCheckForUpdates() {
        handleOpenSettings()
        Task { [weak self] in
            await self?.releaseUpdater.checkForUpdates(userInitiated: true)
        }
    }

    @objc private func handleOpenUpdateInSettings() {
        handleOpenSettings()
    }

    @objc private func handleQuit() {
        callDetector.stop()
        ManagedProcessRegistry.shared.terminateAll()
        NSApp.terminate(nil)
    }
}
