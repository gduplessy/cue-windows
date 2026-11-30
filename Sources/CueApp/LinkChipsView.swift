import AppKit
import CueCore
import SwiftUI

/// Renders a wrapping or horizontal strip of validated clickable doc/resource chips
/// (Docs, Sheets, Slides, Drive, GitHub, Web URLs, and Local Files) with one-click Open and Copy URL.
struct LinkChipsView: View {
    let links: [CardLink]
    var horizontalScroll: Bool = false

    private var validatedLinks: [CardLink] {
        links.filter { $0.validatedURL != nil }
    }

    var body: some View {
        if !validatedLinks.isEmpty {
            if horizontalScroll {
                ScrollView(.horizontal, showsIndicators: false) {
                    HStack(spacing: 6) {
                        ForEach(validatedLinks) { link in
                            LinkChipButton(link: link)
                        }
                    }
                }
            } else {
                FlowChipsLayout(spacing: 6) {
                    ForEach(validatedLinks) { link in
                        LinkChipButton(link: link)
                    }
                }
            }
        }
    }
}

struct LinkChipButton: View {
    let link: CardLink
    @State private var copied = false
    @State private var isHovering = false
    @State private var isHoveringCopy = false

    private var tint: Color {
        switch link.kind {
        case .googleDoc: return .blue
        case .googleSheet: return .green
        case .googleSlides: return .orange
        case .googleDrive: return .teal
        case .gmail: return .red
        case .github: return .purple
        case .granola: return .mint
        case .notion: return .white
        case .linear: return .indigo
        case .figma: return .pink
        case .localFile: return .cyan
        case .web: return .secondary
        }
    }

    private var isLocalFileURL: Bool {
        link.validatedURL?.isFileURL == true
    }

    var body: some View {
        HStack(spacing: 0) {
            Button(action: openLink) {
                HStack(spacing: 4.5) {
                    Image(systemName: link.kind.symbolName)
                        .font(.system(size: 9.5, weight: .semibold))
                        .foregroundStyle(tint)
                    Text(link.label)
                        .font(.system(size: 10.5, weight: .medium))
                        .foregroundStyle(.primary.opacity(isHovering ? 1.0 : 0.9))
                        .lineLimit(1)
                        .frame(maxWidth: 165, alignment: .leading)
                }
                .padding(.leading, 8)
                .padding(.trailing, 6)
                .padding(.vertical, 4.5)
                .contentShape(Rectangle())
            }
            .buttonStyle(.plain)
            .disabled(link.validatedURL == nil)
            .help(isLocalFileURL ? "Click to open • Option-click to reveal in Finder\n\(link.urlString)" : "Open \(link.urlString)")

            Rectangle()
                .fill(Color.white.opacity(isHovering ? 0.22 : 0.12))
                .frame(width: 0.75, height: 11)

            Button(action: copyLink) {
                Image(systemName: copied ? "checkmark" : "doc.on.doc")
                    .font(.system(size: 8.5, weight: .semibold))
                    .foregroundStyle(copied ? .green : (isHoveringCopy ? .primary : .secondary))
                    .contentTransition(.symbolEffect(.replace))
                    .padding(.horizontal, 6.5)
                    .padding(.vertical, 4.5)
                    .background(isHoveringCopy ? Color.white.opacity(0.08) : Color.clear)
                    .contentShape(Rectangle())
            }
            .buttonStyle(.plain)
            .onHover { isHoveringCopy = $0 }
            .help(copied ? "Copied!" : "Copy link to clipboard")
        }
        .background(tint.opacity(isHovering ? 0.22 : 0.12))
        .clipShape(Capsule())
        .overlay(
            Capsule()
                .strokeBorder(tint.opacity(isHovering ? 0.48 : 0.26), lineWidth: 0.75)
        )
        .contentShape(Capsule())
        .onHover { isHovering = $0 }
        .animation(.snappy(duration: 0.16), value: isHovering)
        .animation(.snappy(duration: 0.16), value: isHoveringCopy)
        .animation(.snappy(duration: 0.18), value: copied)
    }

    private func openLink() {
        // Strictly open allowlisted, validated URLs only.
        guard let url = link.validatedURL else { return }
        let optionHeld = NSEvent.modifierFlags.contains(.option)
        if optionHeld && url.isFileURL {
            NSWorkspace.shared.activateFileViewerSelecting([url])
        } else {
            NSWorkspace.shared.open(url)
        }
    }

    private func copyLink() {
        NSPasteboard.general.clearContents()
        NSPasteboard.general.setString(link.urlString, forType: .string)
        copied = true
        Task {
            try? await Task.sleep(nanoseconds: 1_400_000_000)
            copied = false
        }
    }
}

/// Simple wrapping horizontal layout for compact chip groups inside tip cards.
struct FlowChipsLayout: Layout {
    var spacing: CGFloat = 6

    func sizeThatFits(proposal: ProposedViewSize, subviews: Subviews, cache: inout ()) -> CGSize {
        let maxWidth = max(1, proposal.width ?? 340)
        var x: CGFloat = 0
        var y: CGFloat = 0
        var rowHeight: CGFloat = 0

        for subview in subviews {
            let raw = subview.sizeThatFits(.unspecified)
            let size = raw.width > maxWidth
                ? subview.sizeThatFits(ProposedViewSize(width: maxWidth, height: nil))
                : raw
            if x > 0 && x + size.width > maxWidth {
                x = 0
                y += rowHeight + spacing
                rowHeight = 0
            }
            x += size.width + spacing
            rowHeight = max(rowHeight, size.height)
        }
        return CGSize(width: maxWidth, height: y + rowHeight)
    }

    func placeSubviews(in bounds: CGRect, proposal: ProposedViewSize, subviews: Subviews, cache: inout ()) {
        let maxWidth = max(1, bounds.width)
        var x = bounds.minX
        var y = bounds.minY
        var rowHeight: CGFloat = 0

        for subview in subviews {
            let raw = subview.sizeThatFits(.unspecified)
            let size = raw.width > maxWidth
                ? subview.sizeThatFits(ProposedViewSize(width: maxWidth, height: nil))
                : raw
            if x > bounds.minX && x + size.width > bounds.maxX {
                x = bounds.minX
                y += rowHeight + spacing
                rowHeight = 0
            }
            subview.place(at: CGPoint(x: x, y: y), proposal: ProposedViewSize(size))
            x += size.width + spacing
            rowHeight = max(rowHeight, size.height)
        }
    }
}
