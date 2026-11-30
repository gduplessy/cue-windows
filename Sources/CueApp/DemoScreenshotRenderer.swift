import AppKit
import CueCore
import SwiftUI

/// Internal offscreen SwiftUI snapshot renderer used exclusively by the
/// `--export-demo-screenshots <dir>` CLI flag to produce marketing/README
/// screenshots from 100% fictional demo data.
@MainActor
enum DemoScreenshotRenderer {
    static func renderAndExit(to outputDirectory: String) -> Never {
        let app = NSApplication.shared
        app.setActivationPolicy(.accessory)
        app.finishLaunching()

        do {
            try render(to: outputDirectory)
            exit(0)
        } catch {
            fputs("Error exporting demo screenshots: \(error.localizedDescription)\n", stderr)
            exit(1)
        }
    }

    static func render(to outputDirectory: String) throws {
        let dirURL = URL(fileURLWithPath: outputDirectory, isDirectory: true)
        try FileManager.default.createDirectory(at: dirURL, withIntermediateDirectories: true)

        let suiteName = "com.cueapp.Cue.demoScreenshot.\(UUID().uuidString)"
        guard let demoDefaults = UserDefaults(suiteName: suiteName) else {
            throw NSError(
                domain: "DemoScreenshotRenderer",
                code: 1,
                userInfo: [NSLocalizedDescriptionKey: "Could not create isolated UserDefaults suite."]
            )
        }
        defer {
            demoDefaults.removePersistentDomain(forName: suiteName)
        }

        let settingsStore = makeDemoSettingsStore(userDefaults: demoDefaults)

        // 1. Render HUD hero screenshot
        let hudView = makeFramedHUDView(settingsStore: settingsStore)
        let hudSize = CGSize(width: 680, height: 1244)
        let hudURL = dirURL.appendingPathComponent("cue-hud.png")
        try snapshotView(hudView, size: hudSize, scale: 2.0, to: hudURL)
        print("Exported HUD screenshot: \(hudURL.path) (\(Int(hudSize.width * 2))x\(Int(hudSize.height * 2)))")

        // 2. Render Settings screenshot
        let settingsView = makeFramedSettingsView(settingsStore: settingsStore)
        let settingsSize = CGSize(width: 720, height: 1068)
        let settingsURL = dirURL.appendingPathComponent("cue-settings.png")
        try snapshotView(settingsView, size: settingsSize, scale: 2.0, to: settingsURL)
        print("Exported Settings screenshot: \(settingsURL.path) (\(Int(settingsSize.width * 2))x\(Int(settingsSize.height * 2)))")
    }

    // MARK: - Fictional Northwind Labs Demo State

    private static func makeDemoSettingsStore(userDefaults: UserDefaults) -> SettingsStore {
        let store = SettingsStore(userDefaults: userDefaults)
        store.settings = AppSettings(
            backendChoice: .claudeOnly,
            claudeCLIPath: "",
            codexCLIPath: "",
            claudeFastModel: "claude-haiku-4-5",
            claudeDeepModel: "sonnet",
            codexModel: "",
            stealthModeEnabled: true,
            autoDetectCalls: true,
            autoCheckForUpdates: true,
            allowWebSearch: true,
            useOnDeviceExtractor: true,
            coachIntervalSeconds: 3,
            preemptIntervalSeconds: 45,
            maxConcurrentWorkers: 3,
            exportDirectory: "~/Documents/Cue Calls",
            workingDirectory: "~",
            userDisplayName: "Sam Rivera",
            customVocabulary: "Northwind, GraphQL, SOC 2, Priya Nair, Jordan Lee"
        )
        return store
    }

    private static func makeDemoOrchestrator(settingsStore: SettingsStore) -> CallOrchestrator {
        let orchestrator = CallOrchestrator(settingsStore: settingsStore)
        let now = Date()

        orchestrator.state = .active
        orchestrator.activeCallName = "Northwind Labs — Q3 Review"
        orchestrator.startedAt = now.addingTimeInterval(-420)
        orchestrator.micLevel = 0.64
        orchestrator.remoteLevel = 0.82

        let briefLink = CardLink(
            label: "Account Brief",
            urlString: "https://docs.google.com/document/d/example-northwind-brief",
            kind: .googleDoc
        )
        let slaSheetLink = CardLink(
            label: "SLA Sheet",
            urlString: "https://docs.google.com/spreadsheets/d/example-northwind-sla",
            kind: .googleSheet
        )
        let rfcLink = CardLink(
            label: "Platform RFC",
            urlString: "https://github.com/example/platform-rfc",
            kind: .github
        )

        orchestrator.referencedLinks = [rfcLink, slaSheetLink, briefLink]

        orchestrator.workers = [
            ResearchWorkerStatus(
                query: "Q3 SLA & ARR metrics",
                sourceHint: "Sheets",
                backendName: "Claude",
                state: .completed,
                startedAt: now.addingTimeInterval(-95),
                finishedAt: now.addingTimeInterval(-88)
            ),
            ResearchWorkerStatus(
                query: "GraphQL migration RFC",
                sourceHint: "GitHub",
                backendName: "Claude",
                state: .completed,
                startedAt: now.addingTimeInterval(-50),
                finishedAt: now.addingTimeInterval(-44)
            )
        ]

        orchestrator.dossier = CallDossier(
            meetingTitle: "Northwind Labs — Q3 Platform Review",
            attendees: ["Jordan Lee (VP Eng)", "Priya Nair (Product)"],
            summary: "Quarterly platform review covering enterprise renewal, SLA tier upgrade, and GraphQL gateway migration.",
            keyFacts: [
                "140-seat enterprise plan ($1.84M ARR) renewing in Q4.",
                "Multi-region failover lands Oct 18 to reach 99.95% SLA."
            ],
            openCommitments: [
                "Share 30-day p95 latency benchmarks and SOC 2 Type II bridge letter."
            ],
            likelyTopics: ["99.95% SLA", "GraphQL Canary", "Q4 Expansion"],
            links: [briefLink, rfcLink],
            generatedAt: now.addingTimeInterval(-360)
        )

        orchestrator.preemptedQuestions = [
            PreemptedQuestion(
                question: "Can we commit to a 99.95% SLA before Q4 renewal?",
                preparedAnswer: "90-day uptime is 99.94%; multi-region failover ships Oct 18 to close the gap.",
                supportingFacts: ["99.94% 90d uptime", "Failover Oct 18"],
                createdAt: now.addingTimeInterval(-30)
            ),
            PreemptedQuestion(
                question: "When does the GraphQL gateway canary start for Tier-1?",
                preparedAnswer: "Zero-downtime dual-write starts Nov 4; Jordan approved the 3-week rollout.",
                supportingFacts: ["Canary Nov 4", "RFC #418 approved"],
                createdAt: now.addingTimeInterval(-25)
            )
        ]

        let briefCard = TipCard(
            kind: .dossier,
            title: "Northwind Labs — Q3 Platform Review",
            bullets: [
                "Renewing 140-seat enterprise plan; evaluating multi-region SLA tier for Q4."
            ],
            detail: "Open commitment from Aug sync: share updated p95 latency report and SOC 2 Type II bridge letter.",
            links: [briefLink],
            visual: .metrics([
                MetricItem(label: "Uptime", value: "99.94%", note: "90-day SLA", accent: "green"),
                MetricItem(label: "Latency", value: "42ms", note: "p95 gateway", accent: "cyan"),
                MetricItem(label: "Account ARR", value: "$1.84M", note: "+28% YoY", accent: "blue")
            ]),
            priority: .high,
            createdAt: now.addingTimeInterval(-180),
            isPinned: true
        )

        let growthChartCard = TipCard(
            kind: .research,
            title: "Enterprise ARR Growth Trajectory (Q1–Q4)",
            bullets: [
                "180-seat expansion + multi-region tier lifts Q4 projected ARR to $2.3M."
            ],
            links: [slaSheetLink],
            visual: .chart(
                ChartVisual(
                    style: .bar,
                    unit: "M",
                    points: [
                        ChartPoint(label: "Q1", value: 1.1, accent: "blue"),
                        ChartPoint(label: "Q2", value: 1.4, accent: "cyan"),
                        ChartPoint(label: "Q3", value: 1.8, accent: "green"),
                        ChartPoint(label: "Q4", value: 2.3, accent: "purple")
                    ],
                    caption: "Northwind Enterprise ARR ($M) · Q4 projected"
                )
            ),
            priority: .high,
            createdAt: now.addingTimeInterval(-20)
        )

        let latencyTableCard = TipCard(
            kind: .answer,
            title: "Gateway Latency & Service SLOs",
            bullets: [
                "Edge caching cut GraphQL p95 by 24ms ahead of the Q4 canary rollout."
            ],
            links: [rfcLink],
            visual: .table(
                TableVisual(
                    headers: ["Service", "p95", "Uptime"],
                    rows: [
                        ["GraphQL API", "42ms", "99.94%"],
                        ["Auth Edge", "18ms", "99.99%"],
                        ["Webhook Bus", "61ms", "99.92%"]
                    ],
                    caption: "30-day production telemetry · RFC #418"
                )
            ),
            priority: .medium,
            createdAt: now.addingTimeInterval(-75)
        )

        orchestrator.tips = [briefCard, growthChartCard, latencyTableCard]
        return orchestrator
    }

    // MARK: - Framed Showcase Compositions

    private static func makeFramedHUDView(settingsStore: SettingsStore) -> some View {
        let orchestrator = makeDemoOrchestrator(settingsStore: settingsStore)
        let detectedCallState = DetectedCallState()

        return DemoShowcaseBackdrop {
            HUDView(
                orchestrator: orchestrator,
                settingsStore: settingsStore,
                detectedCallState: detectedCallState,
                onToggleStealth: { _ in },
                onOpenSettings: {},
                onStartDetectedCall: { _ in },
                onDismissDetectedCall: {},
                onCloseHUD: {}
            )
            .background(
                RoundedRectangle(cornerRadius: HUDTheme.panelCornerRadius, style: .continuous)
                    .fill(Color(red: 0.085, green: 0.105, blue: 0.140).opacity(0.92))
            )
            .frame(width: 516, height: 1158)
            .shadow(color: Color.black.opacity(0.62), radius: 34, x: 0, y: 18)
            .shadow(color: Color(red: 0.08, green: 0.78, blue: 0.58).opacity(0.10), radius: 22, x: 0, y: 4)
        }
    }

    private static func makeFramedSettingsView(settingsStore: SettingsStore) -> some View {
        let releaseUpdater = ReleaseUpdater(repository: "maccman/cue", currentVersion: "1.0.0")

        return DemoShowcaseBackdrop {
            VStack(spacing: 0) {
                // Native-style macOS titlebar chrome
                ZStack {
                    HStack(spacing: 8) {
                        Circle().fill(Color(red: 1.0, green: 0.37, blue: 0.34)).frame(width: 12, height: 12)
                        Circle().fill(Color(red: 0.99, green: 0.74, blue: 0.18)).frame(width: 12, height: 12)
                        Circle().fill(Color(red: 0.16, green: 0.79, blue: 0.25)).frame(width: 12, height: 12)
                        Spacer()
                    }
                    .padding(.horizontal, 14)

                    Text("Cue Settings")
                        .font(.system(size: 13, weight: .semibold))
                        .foregroundStyle(.primary.opacity(0.92))
                }
                .frame(height: 36)
                .background(Color(red: 0.15, green: 0.165, blue: 0.195))

                Rectangle()
                    .fill(Color.white.opacity(0.08))
                    .frame(height: 0.75)

                SettingsView(
                    settingsStore: settingsStore,
                    releaseUpdater: releaseUpdater,
                    onStealthChanged: { _ in }
                )
                .tabViewStyle(.grouped)
                .toggleStyle(DemoActiveSwitchStyle())
                .overlay(alignment: .top) {
                    // Cleanly renders the selected "General" tab label over macOS 26's
                    // offscreen cacheDisplay Liquid Glass tab glitch.
                    HStack(spacing: 0) {
                        Text("General")
                            .font(.system(size: 12.5, weight: .medium))
                            .foregroundStyle(.white)
                            .frame(width: 78, height: 22)
                            .background(
                                RoundedRectangle(cornerRadius: 5.5, style: .continuous)
                                    .fill(Color.white.opacity(0.18))
                            )
                        Text("Prompts")
                            .font(.system(size: 12.5, weight: .regular))
                            .foregroundStyle(.white.opacity(0.82))
                            .frame(width: 78, height: 22)
                    }
                    .padding(2)
                    .background(
                        RoundedRectangle(cornerRadius: 7, style: .continuous)
                            .fill(Color(red: 0.145, green: 0.153, blue: 0.165))
                    )
                    .overlay(
                        RoundedRectangle(cornerRadius: 7, style: .continuous)
                            .strokeBorder(Color.white.opacity(0.10), lineWidth: 0.75)
                    )
                    .padding(.top, 8)
                }
            }
            .frame(width: 580, height: 976)
            .background(Color(nsColor: .windowBackgroundColor))
            .clipShape(RoundedRectangle(cornerRadius: 14, style: .continuous))
            .overlay(
                RoundedRectangle(cornerRadius: 14, style: .continuous)
                    .strokeBorder(
                        LinearGradient(
                            colors: [Color.white.opacity(0.24), Color.white.opacity(0.08)],
                            startPoint: .top,
                            endPoint: .bottom
                        ),
                        lineWidth: 1
                    )
            )
            .shadow(color: Color.black.opacity(0.60), radius: 32, x: 0, y: 18)
            .shadow(color: Color(red: 0.08, green: 0.78, blue: 0.58).opacity(0.08), radius: 20, x: 0, y: 4)
        }
    }

    // MARK: - Offscreen Retina Snapshot Helper

    private static func snapshotView<V: View>(
        _ view: V,
        size: CGSize,
        scale: CGFloat,
        to url: URL
    ) throws {
        let hostingView = NSHostingView(
            rootView: view
                .frame(width: size.width, height: size.height)
                .environment(\.colorScheme, .dark)
        )
        hostingView.appearance = NSAppearance(named: .darkAqua)
        hostingView.frame = NSRect(origin: .zero, size: size)
        hostingView.wantsLayer = true

        let window = KeyableSnapshotWindow(
            contentRect: NSRect(origin: NSPoint(x: -20_000, y: -20_000), size: size),
            styleMask: [.borderless],
            backing: .buffered,
            defer: false
        )
        window.appearance = NSAppearance(named: .darkAqua)
        window.isOpaque = false
        window.backgroundColor = .clear
        window.hasShadow = false
        window.contentView = hostingView
        NSApp.activate(ignoringOtherApps: true)
        window.makeKeyAndOrderFront(nil)

        // Allow SwiftUI, Swift Charts, AppKit Form/TabView, and onAppear hooks to settle.
        hostingView.layoutSubtreeIfNeeded()
        window.displayIfNeeded()
        RunLoop.main.run(until: Date(timeIntervalSinceNow: 0.35))
        hostingView.layoutSubtreeIfNeeded()
        window.displayIfNeeded()
        RunLoop.main.run(until: Date(timeIntervalSinceNow: 0.15))

        let pixelWidth = Int((size.width * scale).rounded())
        let pixelHeight = Int((size.height * scale).rounded())

        guard let rep = NSBitmapImageRep(
            bitmapDataPlanes: nil,
            pixelsWide: pixelWidth,
            pixelsHigh: pixelHeight,
            bitsPerSample: 8,
            samplesPerPixel: 4,
            hasAlpha: true,
            isPlanar: false,
            colorSpaceName: .deviceRGB,
            bytesPerRow: 0,
            bitsPerPixel: 0
        ) else {
            window.orderOut(nil)
            throw NSError(
                domain: "DemoScreenshotRenderer",
                code: 2,
                userInfo: [NSLocalizedDescriptionKey: "Failed to allocate Retina bitmap representation."]
            )
        }
        rep.size = size

        hostingView.cacheDisplay(in: hostingView.bounds, to: rep)
        window.orderOut(nil)

        guard let pngData = rep.representation(using: .png, properties: [:]) else {
            throw NSError(
                domain: "DemoScreenshotRenderer",
                code: 3,
                userInfo: [NSLocalizedDescriptionKey: "Failed to encode PNG data for \(url.lastPathComponent)."]
            )
        }
        try pngData.write(to: url, options: .atomic)
    }
}

/// Borderless offscreen window that reports active/key state so macOS AppKit controls
/// (TabView, segmented pickers, Toggle switches) render in full active accent styling.
private final class KeyableSnapshotWindow: NSWindow {
    override var canBecomeKey: Bool { true }
    override var canBecomeMain: Bool { true }
    override var isKeyWindow: Bool { true }
    override var isMainWindow: Bool { true }
}

/// Renders native-proportioned macOS switch toggles in active accent color during
/// headless offscreen snapshots where `NSApp.isActive` is false.
private struct DemoActiveSwitchStyle: ToggleStyle {
    func makeBody(configuration: Configuration) -> some View {
        HStack {
            configuration.label
            Spacer(minLength: 12)
            ZStack(alignment: configuration.isOn ? .trailing : .leading) {
                Capsule(style: .continuous)
                    .fill(
                        configuration.isOn
                            ? Color(red: 0.16, green: 0.56, blue: 0.98)
                            : Color.white.opacity(0.18)
                    )
                    .frame(width: 38, height: 22)
                Circle()
                    .fill(Color.white)
                    .frame(width: 18, height: 18)
                    .shadow(color: Color.black.opacity(0.28), radius: 1.5, x: 0, y: 0.75)
                    .padding(2)
            }
        }
    }
}

private struct DemoShowcaseBackdrop<Content: View>: View {
    @ViewBuilder let content: () -> Content

    var body: some View {
        ZStack {
            // Sleek dark-slate gradient macOS-style backdrop
            LinearGradient(
                colors: [
                    Color(red: 0.082, green: 0.114, blue: 0.165),
                    Color(red: 0.055, green: 0.078, blue: 0.118),
                    Color(red: 0.043, green: 0.060, blue: 0.094)
                ],
                startPoint: .topLeading,
                endPoint: .bottomTrailing
            )

            // Subtle emerald & cyan ambient glows echoing Cue's app icon palette
            RadialGradient(
                colors: [
                    Color(red: 0.09, green: 0.78, blue: 0.56).opacity(0.18),
                    Color(red: 0.06, green: 0.56, blue: 0.54).opacity(0.06),
                    Color.clear
                ],
                center: UnitPoint(x: 0.18, y: 0.14),
                startRadius: 20,
                endRadius: 440
            )

            RadialGradient(
                colors: [
                    Color(red: 0.09, green: 0.58, blue: 0.82).opacity(0.16),
                    Color(red: 0.28, green: 0.36, blue: 0.78).opacity(0.06),
                    Color.clear
                ],
                center: UnitPoint(x: 0.85, y: 0.84),
                startRadius: 20,
                endRadius: 440
            )

            content()
        }
        .preferredColorScheme(.dark)
    }
}
