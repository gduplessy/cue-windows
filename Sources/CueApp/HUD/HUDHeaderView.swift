import AppKit
import CueCore
import SwiftUI

struct HUDHeaderView: View {
    let state: CallSessionState
    let activeCallName: String
    let micLevel: Float
    let remoteLevel: Float
    let stealthModeEnabled: Bool
    let showTranscript: Bool
    let canClearHUD: Bool
    var isPendingAutoEnd: Bool = false
    let onToggleStealth: () -> Void
    let onToggleTranscript: () -> Void
    let onClearHUD: () -> Void
    let onOpenSettings: () -> Void
    let onStartListening: () -> Void
    let onStopListening: () -> Void
    let onCloseHUD: () -> Void

    var body: some View {
        HStack(spacing: 8) {
            HStack(spacing: 8) {
                LiveStatusDot(
                    color: HUDTheme.statusColor(for: state, isPendingAutoEnd: isPendingAutoEnd),
                    isPulsing: state == .active
                )

                Text(state == .active ? activeCallName : "Cue")
                    .font(.system(size: 13.5, weight: .semibold))
                    .foregroundStyle(.primary)
                    .lineLimit(1)
                    .truncationMode(.tail)

                if state == .active {
                    DualChannelMiniEqualizer(
                        micLevel: micLevel,
                        remoteLevel: remoteLevel
                    )
                    .fixedSize()
                    .transition(.opacity.combined(with: .scale(scale: 0.9)))
                }
            }
            .allowsHitTesting(false)

            Spacer(minLength: 4)

            HStack(spacing: 3) {
                StealthToggleButton(
                    isEnabled: stealthModeEnabled,
                    action: onToggleStealth
                )

                HUDHoverIconButton(
                    systemName: "text.alignleft",
                    isActive: showTranscript,
                    activeTint: .accentColor,
                    helpText: "Toggle live transcript",
                    action: onToggleTranscript
                )

                if canClearHUD {
                    HUDHoverIconButton(
                        systemName: "eraser",
                        helpText: "Clear HUD (⌘K)",
                        action: onClearHUD
                    )
                    .transition(.opacity.combined(with: .scale(scale: 0.9)))
                }

                HUDHoverIconButton(
                    systemName: "gearshape",
                    helpText: "Settings",
                    action: onOpenSettings
                )
            }
            .fixedSize()
            .layoutPriority(1)

            if state == .idle {
                HeaderPrimaryPillButton(
                    title: "Listen",
                    tint: .accentColor,
                    isDisabled: false,
                    action: onStartListening
                )
                .layoutPriority(2)
            } else {
                HeaderPrimaryPillButton(
                    title: state == .finishing ? "Saving…" : "End",
                    tint: .red,
                    isDisabled: state == .finishing,
                    action: onStopListening
                )
                .layoutPriority(2)
            }

            HUDHoverIconButton(
                systemName: "xmark",
                size: 22,
                iconSize: 9.5,
                iconWeight: .bold,
                helpText: "Hide HUD",
                action: onCloseHUD
            )
            .fixedSize()
            .layoutPriority(2)
        }
        .padding(.horizontal, HUDTheme.horizontalPadding)
        .padding(.vertical, 10)
        .background(WindowDragHandle())
    }
}

// MARK: - Header Controls & Indicators

private struct LiveStatusDot: View {
    let color: Color
    let isPulsing: Bool

    @State private var pulse = false

    var body: some View {
        ZStack {
            if isPulsing {
                Circle()
                    .stroke(color.opacity(pulse ? 0.0 : 0.45), lineWidth: 1.5)
                    .frame(width: 8, height: 8)
                    .scaleEffect(pulse ? 2.2 : 1.0)
                    .onAppear {
                        pulse = false
                        withAnimation(.easeOut(duration: 1.8).repeatForever(autoreverses: false)) {
                            pulse = true
                        }
                    }
                    .onDisappear {
                        pulse = false
                    }
            }

            Circle()
                .fill(color)
                .frame(width: 8, height: 8)
                .shadow(color: isPulsing ? color.opacity(0.45) : .clear, radius: 3)
        }
        .frame(width: 12, height: 12)
    }
}

private struct DualChannelMiniEqualizer: View {
    let micLevel: Float
    let remoteLevel: Float

    var body: some View {
        HStack(spacing: 4) {
            MiniEqualizerChannel(level: micLevel, color: .cyan)
            Rectangle()
                .fill(Color.white.opacity(0.16))
                .frame(width: 0.75, height: 7)
            MiniEqualizerChannel(level: remoteLevel, color: .green)
        }
        .padding(.horizontal, 5.5)
        .padding(.vertical, 2.5)
        .background(Color.white.opacity(0.06))
        .clipShape(Capsule())
        .overlay(
            Capsule()
                .strokeBorder(Color.white.opacity(0.09), lineWidth: 0.5)
        )
        .help("Live audio — Mic (cyan) · Remote (green)")
    }
}

private struct MiniEqualizerChannel: View {
    let level: Float
    let color: Color

    private let weights: [CGFloat] = [0.58, 1.0, 0.72]

    var body: some View {
        let clamped = CGFloat(min(1, max(0, level)))
        HStack(alignment: .center, spacing: 1.5) {
            ForEach(0..<3, id: \.self) { idx in
                let barHeight = 2.5 + clamped * 7.5 * weights[idx]
                Capsule()
                    .fill(color.opacity(clamped > 0.04 ? 0.95 : 0.4))
                    .frame(width: 2, height: barHeight)
            }
        }
        .frame(height: 10, alignment: .center)
        .animation(.easeOut(duration: 0.1), value: level)
    }
}

private struct StealthToggleButton: View {
    let isEnabled: Bool
    let action: () -> Void

    @State private var isHovering = false

    var body: some View {
        Button(action: action) {
            HStack(spacing: 3.5) {
                Image(systemName: isEnabled ? "eye.slash.fill" : "eye")
                    .font(.system(size: 10.5, weight: .medium))
                    .foregroundStyle(isEnabled ? .green : (isHovering ? .primary : .secondary))
            }
            .frame(width: 26, height: 25)
            .background(
                Capsule()
                    .fill(
                        isEnabled
                            ? Color.green.opacity(isHovering ? 0.22 : 0.14)
                            : (isHovering ? Color.white.opacity(0.11) : Color.clear)
                    )
            )
            .overlay(
                Capsule()
                    .strokeBorder(
                        isEnabled ? Color.green.opacity(0.32) : (isHovering ? Color.white.opacity(0.12) : Color.clear),
                        lineWidth: 0.5
                    )
            )
            .contentShape(Capsule())
        }
        .buttonStyle(.plain)
        .onHover { isHovering = $0 }
        .animation(.snappy(duration: 0.15), value: isHovering)
        .animation(.snappy(duration: 0.18), value: isEnabled)
        .help(isEnabled ? "Stealth ON (hidden from screen shares)" : "Stealth OFF (visible in screen shares)")
    }
}

private struct HeaderPrimaryPillButton: View {
    let title: String
    let tint: Color
    let isDisabled: Bool
    let action: () -> Void

    @State private var isHovering = false

    var body: some View {
        Button(action: action) {
            Text(title)
                .font(.system(size: 11, weight: .semibold))
                .foregroundStyle(.white.opacity(isDisabled ? 0.7 : 1))
                .lineLimit(1)
                .fixedSize(horizontal: true, vertical: false)
                .padding(.horizontal, 10)
                .padding(.vertical, 4.5)
                .background(
                    Capsule()
                        .fill(tint.opacity(isDisabled ? 0.45 : (isHovering ? 1.0 : 0.86)))
                )
                .overlay(
                    Capsule()
                        .strokeBorder(Color.white.opacity(0.2), lineWidth: 0.5)
                )
                .contentShape(Capsule())
        }
        .buttonStyle(.plain)
        .fixedSize()
        .disabled(isDisabled)
        .onHover { isHovering = $0 }
        .animation(.snappy(duration: 0.15), value: isHovering)
    }
}

/// Native AppKit drag surface placed behind the HUD header bar so dragging anywhere
/// on the top bar smoothly moves the floating panel without blocking header buttons.
struct WindowDragHandle: NSViewRepresentable {
    func makeNSView(context: Context) -> DragSurfaceView {
        DragSurfaceView()
    }

    func updateNSView(_ nsView: DragSurfaceView, context: Context) {}

    final class DragSurfaceView: NSView {
        override var mouseDownCanMoveWindow: Bool { true }

        override func mouseDown(with event: NSEvent) {
            window?.performDrag(with: event)
        }
    }
}
