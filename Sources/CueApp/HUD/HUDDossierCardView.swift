import CueCore
import SwiftUI

/// Renders the pre-call brief dossier card with attendees, key facts, open commitments,
/// visuals, and linked documents.
struct HUDDossierCardView: View {
    let card: TipCard
    let dossier: CallDossier?
    let isExpanded: Bool
    let onToggleExpand: () -> Void
    let onTogglePin: () -> Void
    let onDismiss: () -> Void
    let onToggleChecklistItem: (UUID) -> Void

    @State private var isHovering = false

    private let accent = HUDTheme.accentColor(for: .dossier)

    private var attendees: [String] {
        (dossier?.attendees ?? [])
            .map { $0.trimmingCharacters(in: .whitespacesAndNewlines) }
            .filter { !$0.isEmpty }
    }

    private var likelyTopics: [String] {
        (dossier?.likelyTopics ?? [])
            .map { $0.trimmingCharacters(in: .whitespacesAndNewlines) }
            .filter { !$0.isEmpty }
    }

    private var hasExpandableContent: Bool {
        if let detail = card.detail, !detail.trimmingCharacters(in: .whitespacesAndNewlines).isEmpty {
            return true
        }
        if !likelyTopics.isEmpty {
            return true
        }
        return !card.sources.isEmpty && card.links.isEmpty
    }

    var body: some View {
        HStack(spacing: 0) {
            Rectangle()
                .fill(accent.opacity(0.85))
                .frame(width: 2.5)

            VStack(alignment: .leading, spacing: 7) {
                HStack(spacing: 6) {
                    HStack(spacing: 4) {
                        Image(systemName: TipKind.dossier.symbolName)
                            .font(.system(size: 9, weight: .semibold))
                        Text("CALL BRIEF")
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
                        helpText: card.isPinned ? "Unpin" : "Pin brief",
                        action: onTogglePin
                    )
                    .opacity(card.isPinned || isHovering ? 1 : 0.65)

                    HUDHoverIconButton(
                        systemName: "xmark",
                        size: 21,
                        iconSize: 9,
                        iconWeight: .semibold,
                        helpText: "Dismiss brief",
                        action: onDismiss
                    )
                    .opacity(isHovering ? 1 : 0.6)
                }

                Text(card.title)
                    .font(.system(size: 13, weight: .semibold))
                    .foregroundStyle(.primary)
                    .lineSpacing(1.5)
                    .fixedSize(horizontal: false, vertical: true)

                if !attendees.isEmpty {
                    FlowChipsLayout(spacing: 5) {
                        ForEach(Array(attendees.prefix(6)), id: \.self) { attendee in
                            HStack(spacing: 3.5) {
                                Image(systemName: "person.fill")
                                    .font(.system(size: 8.5))
                                    .foregroundStyle(accent.opacity(0.9))
                                Text(attendee)
                                    .font(.system(size: 10, weight: .medium))
                                    .foregroundStyle(.primary.opacity(0.88))
                                    .lineLimit(1)
                            }
                            .padding(.horizontal, 7)
                            .padding(.vertical, 2.5)
                            .background(accent.opacity(0.12))
                            .clipShape(Capsule())
                            .overlay(
                                Capsule()
                                    .strokeBorder(accent.opacity(0.22), lineWidth: 0.5)
                            )
                        }
                    }
                }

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

                if isExpanded {
                    if let detail = card.detail, !detail.trimmingCharacters(in: .whitespacesAndNewlines).isEmpty {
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

                    if !likelyTopics.isEmpty {
                        VStack(alignment: .leading, spacing: 4) {
                            Text("LIKELY TOPICS")
                                .font(.system(size: 8.5, weight: .bold))
                                .tracking(0.45)
                                .foregroundStyle(.secondary)
                            Text(likelyTopics.joined(separator: " · "))
                                .font(.system(size: 11))
                                .foregroundStyle(.primary.opacity(0.82))
                                .fixedSize(horizontal: false, vertical: true)
                        }
                        .padding(.top, 2)
                        .transition(.opacity.combined(with: .move(edge: .top)))
                    }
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
        .background(accent.opacity(isHovering ? 0.10 : 0.075))
        .clipShape(RoundedRectangle(cornerRadius: HUDTheme.cardCornerRadius, style: .continuous))
        .overlay(
            RoundedRectangle(cornerRadius: HUDTheme.cardCornerRadius, style: .continuous)
                .strokeBorder(
                    card.isPinned
                        ? Color.yellow.opacity(0.32)
                        : accent.opacity(isHovering ? 0.30 : 0.20),
                    lineWidth: 0.75
                )
        )
        .contentShape(RoundedRectangle(cornerRadius: HUDTheme.cardCornerRadius, style: .continuous))
        .onHover { isHovering = $0 }
        .onTapGesture {
            guard hasExpandableContent else { return }
            onToggleExpand()
        }
        .animation(.snappy(duration: 0.16), value: isHovering)
        .animation(.snappy(duration: 0.22), value: isExpanded)
        .animation(.snappy(duration: 0.2), value: card.isUpdating)
    }
}
