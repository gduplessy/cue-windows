import CueCore
import SwiftUI

/// Renders a single coaching, answer, contradiction, or research tip card.
struct HUDTipCardView: View {
    let card: TipCard
    let accent: Color
    let isExpanded: Bool
    let onToggleExpand: () -> Void
    let onTogglePin: () -> Void
    let onDismiss: () -> Void
    let onToggleChecklistItem: (UUID) -> Void

    @State private var isHovering = false
    @State private var showUpdatedGlow = false
    @State private var updatedGlowTask: Task<Void, Never>?

    private var hasExpandableContent: Bool {
        if let detail = card.detail, !detail.trimmingCharacters(in: .whitespacesAndNewlines).isEmpty {
            return true
        }
        return !card.sources.isEmpty && card.links.isEmpty
    }

    var body: some View {
        HStack(spacing: 0) {
            Rectangle()
                .fill(accent.opacity(showUpdatedGlow ? 1.0 : 0.85))
                .frame(width: 2.5)

            VStack(alignment: .leading, spacing: 7) {
                HStack(spacing: 6) {
                    HStack(spacing: 4) {
                        Image(systemName: card.kind.symbolName)
                            .font(.system(size: 9, weight: .semibold))
                        Text(card.kind.displayName.uppercased())
                            .font(.system(size: 9, weight: .bold))
                            .tracking(0.45)
                    }
                    .foregroundStyle(accent)
                    .padding(.horizontal, 6.5)
                    .padding(.vertical, 2.5)
                    .background(accent.opacity(0.14))
                    .clipShape(Capsule())
                    .overlay(
                        Capsule()
                            .strokeBorder(accent.opacity(0.24), lineWidth: 0.5)
                    )
                    .lineLimit(1)
                    .fixedSize(horizontal: true, vertical: false)

                    if card.isUpdating {
                        HUDCardUpdatingPill(accent: accent)
                    } else if card.revision > 1 {
                        if showUpdatedGlow {
                            HStack(spacing: 3.5) {
                                Circle()
                                    .fill(Color.mint)
                                    .frame(width: 4.5, height: 4.5)
                                Text("Updated")
                                    .font(.system(size: 9, weight: .semibold))
                                    .foregroundStyle(.white)
                            }
                            .padding(.horizontal, 6.5)
                            .padding(.vertical, 2.5)
                            .background(
                                Capsule()
                                    .fill(Color.black.opacity(0.36))
                                    .overlay(
                                        Capsule()
                                            .fill(
                                                LinearGradient(
                                                    colors: [Color.mint.opacity(0.32), Color.cyan.opacity(0.28)],
                                                    startPoint: .leading,
                                                    endPoint: .trailing
                                                )
                                            )
                                    )
                            )
                            .overlay(
                                Capsule()
                                    .strokeBorder(Color.mint.opacity(0.55), lineWidth: 0.5)
                            )
                            .shadow(color: Color.cyan.opacity(0.24), radius: 4, y: 0)
                            .lineLimit(1)
                            .fixedSize(horizontal: true, vertical: false)
                            .transition(.opacity.combined(with: .scale(scale: 0.92)))
                        } else {
                            Text("v\(card.revision)")
                                .font(.system(size: 9, weight: .semibold).monospacedDigit())
                                .foregroundStyle(.primary.opacity(0.78))
                                .padding(.horizontal, 5.5)
                                .padding(.vertical, 2)
                                .background(Color.white.opacity(0.08))
                                .clipShape(Capsule())
                                .overlay(
                                    Capsule()
                                        .strokeBorder(Color.white.opacity(0.14), lineWidth: 0.5)
                                )
                                .lineLimit(1)
                                .fixedSize(horizontal: true, vertical: false)
                                .transition(.opacity.combined(with: .scale(scale: 0.92)))
                        }
                    }

                    HUDRelativeTimestampText(date: card.updatedAt)

                    Spacer(minLength: 4)

                    if hasExpandableContent {
                        Image(systemName: "chevron.down")
                            .font(.system(size: 9, weight: .semibold))
                            .foregroundStyle(isHovering ? Color.primary.opacity(0.75) : Color.secondary.opacity(0.7))
                            .rotationEffect(.degrees(isExpanded ? 180 : 0))
                            .padding(.trailing, 2)
                            .animation(.snappy(duration: 0.2), value: isExpanded)
                    }

                    HUDHoverIconButton(
                        systemName: card.isPinned ? "pin.fill" : "pin",
                        foregroundOverride: card.isPinned ? .yellow : nil,
                        size: 21,
                        iconSize: 9.5,
                        helpText: card.isPinned ? "Unpin" : "Pin card",
                        action: onTogglePin
                    )
                    .opacity(card.isPinned || isHovering ? 1 : 0.65)

                    HUDHoverIconButton(
                        systemName: "xmark",
                        size: 21,
                        iconSize: 9,
                        iconWeight: .semibold,
                        helpText: "Dismiss card",
                        action: onDismiss
                    )
                    .opacity(isHovering ? 1 : 0.6)
                }

                Text(card.title)
                    .font(.system(size: 13, weight: .semibold))
                    .foregroundStyle(.primary)
                    .lineSpacing(1.5)
                    .fixedSize(horizontal: false, vertical: true)

                if let visual = card.visual {
                    VisualCardView(visual: visual, onToggleChecklistItem: onToggleChecklistItem)
                        .padding(.top, 1)
                }

                if !card.bullets.isEmpty {
                    VStack(alignment: .leading, spacing: 4) {
                        ForEach(card.bullets, id: \.self) { bullet in
                            HStack(alignment: .top, spacing: 6) {
                                Circle()
                                    .fill(accent.opacity(0.85))
                                    .frame(width: 4, height: 4)
                                    .padding(.top, 5.5)
                                Text(bullet)
                                    .font(.system(size: 12))
                                    .foregroundStyle(.primary.opacity(0.9))
                                    .lineSpacing(2)
                                    .fixedSize(horizontal: false, vertical: true)
                            }
                        }
                    }
                }

                if !card.links.isEmpty {
                    LinkChipsView(links: card.links)
                        .padding(.top, 2)
                }

                if isExpanded, let detail = card.detail, !detail.trimmingCharacters(in: .whitespacesAndNewlines).isEmpty {
                    VStack(alignment: .leading, spacing: 6) {
                        Rectangle()
                            .fill(HUDTheme.hairlineColor)
                            .frame(height: 0.5)
                        Text(detail)
                            .font(.system(size: 11.5))
                            .foregroundStyle(.secondary)
                            .lineSpacing(2)
                            .fixedSize(horizontal: false, vertical: true)
                    }
                    .padding(.top, 2)
                    .transition(.opacity.combined(with: .move(edge: .top)))
                }

                if !card.sources.isEmpty && card.links.isEmpty {
                    Text(card.sources.joined(separator: " · "))
                        .font(.system(size: 10))
                        .foregroundStyle(.secondary.opacity(0.85))
                        .lineLimit(isExpanded ? 4 : 1)
                }
            }
            .padding(11)
        }
        .background(isHovering ? HUDTheme.subtleSurfaceHover : HUDTheme.subtleSurface)
        .clipShape(RoundedRectangle(cornerRadius: HUDTheme.cardCornerRadius, style: .continuous))
        .overlay(
            RoundedRectangle(cornerRadius: HUDTheme.cardCornerRadius, style: .continuous)
                .strokeBorder(
                    showUpdatedGlow
                        ? accent.opacity(0.55)
                        : (card.isPinned
                            ? Color.yellow.opacity(0.32)
                            : (isHovering ? HUDTheme.subtleBorderHover : HUDTheme.subtleBorder)),
                    lineWidth: showUpdatedGlow ? 1.0 : 0.75
                )
        )
        .contentShape(RoundedRectangle(cornerRadius: HUDTheme.cardCornerRadius, style: .continuous))
        .onHover { isHovering = $0 }
        .onTapGesture {
            guard hasExpandableContent else { return }
            onToggleExpand()
        }
        .onChange(of: card.revision) { _, newValue in
            guard newValue > 1 else { return }
            triggerUpdatedGlow()
        }
        .onDisappear {
            updatedGlowTask?.cancel()
            updatedGlowTask = nil
        }
        .animation(.snappy(duration: 0.16), value: isHovering)
        .animation(.snappy(duration: 0.22), value: isExpanded)
        .animation(.snappy(duration: 0.25), value: showUpdatedGlow)
        .animation(.snappy(duration: 0.2), value: card.isUpdating)
        .animation(.snappy(duration: 0.2), value: card.revision)
    }

    @MainActor
    private func triggerUpdatedGlow() {
        updatedGlowTask?.cancel()
        showUpdatedGlow = true
        updatedGlowTask = Task { @MainActor in
            try? await Task.sleep(for: .seconds(4.5))
            guard !Task.isCancelled else { return }
            showUpdatedGlow = false
            updatedGlowTask = nil
        }
    }
}

// MARK: - Inline Card Updating Pill

struct HUDCardUpdatingPill: View {
    let accent: Color

    var body: some View {
        HStack(spacing: 4) {
            ProgressView()
                .controlSize(.mini)
                .scaleEffect(0.62)
                .frame(width: 10, height: 10)
                .tint(.white)
            Text("Updating…")
                .font(.system(size: 9, weight: .semibold))
                .foregroundStyle(.white)
        }
        .padding(.horizontal, 6.5)
        .padding(.vertical, 2.5)
        .background(
            Capsule()
                .fill(Color.black.opacity(0.45))
                .overlay(Capsule().fill(accent.opacity(0.32)))
        )
        .overlay(
            Capsule()
                .strokeBorder(accent.opacity(0.55), lineWidth: 0.5)
        )
        .lineLimit(1)
        .fixedSize(horizontal: true, vertical: false)
        .transition(.opacity.combined(with: .scale(scale: 0.92)))
    }
}

// MARK: - Active Research Workers Status Strip

struct HUDActiveWorkersStrip: View {
    let workers: [ResearchWorkerStatus]
    let isBriefingLoading: Bool

    var body: some View {
        ScrollView(.horizontal, showsIndicators: false) {
            HStack(spacing: 6) {
                if isBriefingLoading {
                    WorkerStatusPill(
                        state: .running,
                        text: "Preparing call brief…"
                    )
                    .transition(.opacity.combined(with: .scale(scale: 0.92)))
                }

                ForEach(workers.prefix(4)) { worker in
                    WorkerStatusPill(
                        state: worker.state,
                        text: worker.state == .running && !worker.sourceHint.isEmpty
                            ? "\(worker.query) · \(worker.sourceHint)"
                            : worker.query
                    )
                    .transition(.opacity.combined(with: .scale(scale: 0.92)))
                }
            }
            .padding(.horizontal, HUDTheme.horizontalPadding)
            .padding(.vertical, 7)
        }
        .background(Color.white.opacity(0.025))
    }
}

private struct WorkerStatusPill: View {
    let state: WorkerState
    let text: String

    private var tint: Color {
        switch state {
        case .running: return .accentColor
        case .completed: return .green
        case .failed: return .orange
        }
    }

    var body: some View {
        HStack(spacing: 5.5) {
            switch state {
            case .running:
                ProgressView()
                    .controlSize(.mini)
                    .scaleEffect(0.7)
                    .frame(width: 11, height: 11)
            case .completed:
                Image(systemName: "checkmark.circle.fill")
                    .font(.system(size: 10.5))
                    .foregroundStyle(.green)
            case .failed:
                Image(systemName: "exclamationmark.circle.fill")
                    .font(.system(size: 10.5))
                    .foregroundStyle(.orange)
            }

            Text(text)
                .font(.system(size: 10, weight: .medium))
                .foregroundStyle(state == .completed ? Color.secondary : Color.primary.opacity(0.92))
                .lineLimit(1)
                .truncationMode(.tail)
                .frame(maxWidth: 195, alignment: .leading)
        }
        .padding(.horizontal, 8.5)
        .padding(.vertical, 4)
        .background(
            Capsule()
                .fill(state == .running ? tint.opacity(0.18) : Color.white.opacity(0.06))
        )
        .overlay(
            Capsule()
                .strokeBorder(
                    state == .running ? tint.opacity(0.32) : HUDTheme.subtleBorder,
                    lineWidth: 0.5
                )
        )
        .opacity(state == .completed ? 0.72 : 1.0)
        .animation(.snappy(duration: 0.22), value: state)
    }
}

// MARK: - Persistent Referenced Docs Tray

struct HUDReferencedDocsTray: View {
    let links: [CardLink]

    var body: some View {
        HStack(spacing: 8) {
            HStack(spacing: 4) {
                Image(systemName: "doc.on.doc.fill")
                    .font(.system(size: 9.5, weight: .semibold))
                    .foregroundStyle(.blue)
                Text("DOCS")
                    .font(.system(size: 8.5, weight: .bold))
                    .tracking(0.55)
                    .foregroundStyle(.secondary)
            }
            LinkChipsView(links: links, horizontalScroll: true)
        }
        .padding(.horizontal, HUDTheme.horizontalPadding)
        .padding(.vertical, 6.5)
        .background(Color.blue.opacity(0.055))
    }
}
