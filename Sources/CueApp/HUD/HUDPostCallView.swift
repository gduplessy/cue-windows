import AppKit
import CueCore
import SwiftUI

/// Post-call summary card with Markdown export link, Markdown Memory controls, one-click `Sync Recap`, and optional `Resume` safety net.
struct HUDPostCallView: View {
    let report: PostCallReport
    let isSyncing: Bool
    var canResume: Bool = false
    let memoryEnabled: Bool
    let isUpdatingMemory: Bool
    let memoryStatusMessage: String?
    let onSyncRecap: () -> Void
    var onResume: (() -> Void)? = nil
    let onUpdateMemory: () -> Void
    let onUndoMemory: () -> Void
    let onOpenMemoryFolder: () -> Void

    var body: some View {
        VStack(alignment: .leading, spacing: 8) {
            HStack {
                Label("CALL SAVED", systemImage: "checkmark.seal.fill")
                    .font(.system(size: 9.5, weight: .bold))
                    .tracking(0.45)
                    .foregroundStyle(.green)
                    .padding(.horizontal, 7)
                    .padding(.vertical, 3)
                    .background(Color.green.opacity(0.14))
                    .clipShape(Capsule())

                Spacer()

                if !report.markdownPath.isEmpty {
                    Button("Open Markdown") {
                        let url = URL(fileURLWithPath: report.markdownPath)
                        if FileManager.default.fileExists(atPath: url.path) {
                            NSWorkspace.shared.open(url)
                        }
                    }
                    .buttonStyle(.bordered)
                    .controlSize(.mini)
                }
            }

            if let reasonLabel = report.autoEndReasonLabel, !reasonLabel.isEmpty {
                HStack(spacing: 4) {
                    Circle()
                        .fill(HUDTheme.amber.opacity(0.9))
                        .frame(width: 5, height: 5)
                    Text(reasonLabel)
                        .font(.system(size: 9.5, weight: .semibold))
                        .tracking(0.3)
                        .foregroundStyle(.secondary)
                        .lineLimit(1)
                        .truncationMode(.tail)
                }
                .padding(.horizontal, 7)
                .padding(.vertical, 2.5)
                .background(HUDTheme.subtleSurface)
                .clipShape(Capsule())
                .overlay(
                    Capsule()
                        .strokeBorder(HUDTheme.subtleBorder, lineWidth: 0.5)
                )
            }

            Text(report.title)
                .font(.system(size: 13, weight: .semibold))
                .foregroundStyle(.primary)

            if !report.summary.isEmpty {
                Text(report.summary)
                    .font(.system(size: 11.5))
                    .foregroundStyle(.secondary)
                    .lineSpacing(2)
            }

            if !report.actionItems.isEmpty {
                VStack(alignment: .leading, spacing: 3.5) {
                    Text("ACTION ITEMS")
                        .font(.system(size: 9, weight: .bold))
                        .tracking(0.45)
                        .foregroundStyle(.secondary)
                    ForEach(report.actionItems, id: \.self) { item in
                        HStack(alignment: .top, spacing: 5) {
                            Image(systemName: "square")
                                .font(.system(size: 9.5))
                                .foregroundStyle(.green.opacity(0.85))
                                .padding(.top, 2)
                            Text(item)
                                .font(.system(size: 11.5))
                                .foregroundStyle(.primary.opacity(0.92))
                                .fixedSize(horizontal: false, vertical: true)
                        }
                    }
                }
                .padding(8)
                .frame(maxWidth: .infinity, alignment: .leading)
                .background(Color.white.opacity(0.04))
                .clipShape(RoundedRectangle(cornerRadius: HUDTheme.innerCornerRadius, style: .continuous))
            }

            memoryStatusSection

            HStack(spacing: 8) {
                if report.syncedWithAgent {
                    Label("Recap Synced", systemImage: "checkmark.circle.fill")
                        .font(.system(size: 11, weight: .medium))
                        .foregroundStyle(.green)
                } else {
                    Button(action: onSyncRecap) {
                        if isSyncing {
                            HStack(spacing: 6) {
                                ProgressView().controlSize(.mini)
                                Text("Syncing Recap…")
                            }
                        } else {
                            Label("Sync Recap", systemImage: "arrow.triangle.2.circlepath")
                        }
                    }
                    .buttonStyle(.borderedProminent)
                    .controlSize(.small)
                    .disabled(isSyncing)
                }

                if canResume, let onResume {
                    Button(action: onResume) {
                        Label("Resume", systemImage: "play.fill")
                    }
                    .buttonStyle(.bordered)
                    .controlSize(.small)
                    .disabled(isSyncing || report.syncedWithAgent)
                    .help("Continue listening in this session without losing transcript or notes")
                }

                if memoryEnabled && !report.memoryUpdated && !report.memoryUndone && !isUpdatingMemory {
                    Button(action: onUpdateMemory) {
                        Label("Save to Memory", systemImage: "brain.head.profile")
                    }
                    .buttonStyle(.bordered)
                    .controlSize(.small)
                }

                Spacer()
            }

            if !isUpdatingMemory,
               !report.memoryUpdated,
               !report.memoryUndone,
               let status = memoryStatusMessage?.trimmingCharacters(in: .whitespacesAndNewlines),
               !status.isEmpty {
                Text(status)
                    .font(.system(size: 10.5))
                    .foregroundStyle(.secondary)
                    .lineLimit(2)
            }

            if let syncOut = report.syncOutput, !syncOut.isEmpty {
                Text(syncOut)
                    .font(.system(size: 10.5))
                    .foregroundStyle(.secondary)
                    .lineLimit(4)
            }
        }
        .padding(11)
        .background(Color.green.opacity(0.10))
        .clipShape(RoundedRectangle(cornerRadius: HUDTheme.cardCornerRadius, style: .continuous))
        .overlay(
            RoundedRectangle(cornerRadius: HUDTheme.cardCornerRadius, style: .continuous)
                .strokeBorder(Color.green.opacity(0.24), lineWidth: 0.75)
        )
    }

    @ViewBuilder
    private var memoryStatusSection: some View {
        if isUpdatingMemory {
            HStack(spacing: 6) {
                ProgressView()
                    .controlSize(.mini)
                Text("Updating memory…")
                    .font(.system(size: 11, weight: .medium))
                    .foregroundStyle(.secondary)
                Spacer(minLength: 4)
            }
            .padding(.horizontal, 8)
            .padding(.vertical, 6)
            .frame(maxWidth: .infinity, alignment: .leading)
            .background(Color.cyan.opacity(0.08))
            .clipShape(RoundedRectangle(cornerRadius: HUDTheme.innerCornerRadius, style: .continuous))
            .overlay(
                RoundedRectangle(cornerRadius: HUDTheme.innerCornerRadius, style: .continuous)
                    .strokeBorder(Color.cyan.opacity(0.18), lineWidth: 0.75)
            )
        } else if report.memoryUpdated && !report.memoryUndone {
            VStack(alignment: .leading, spacing: 4) {
                HStack(spacing: 6) {
                    Image(systemName: "brain.head.profile")
                        .font(.system(size: 10.5, weight: .semibold))
                        .foregroundStyle(.cyan)

                    Text("Memory updated")
                        .font(.system(size: 11, weight: .semibold))
                        .foregroundStyle(.primary.opacity(0.95))

                    Spacer(minLength: 4)

                    Button("Open", action: onOpenMemoryFolder)
                        .buttonStyle(.bordered)
                        .controlSize(.mini)

                    if report.canUndoMemory {
                        Button("Undo", action: onUndoMemory)
                            .buttonStyle(.bordered)
                            .controlSize(.mini)
                    }
                }

                if !report.memoryChanges.isEmpty {
                    Text(report.memoryChanges.joined(separator: " · "))
                        .font(.system(size: 10.5))
                        .foregroundStyle(.secondary)
                        .lineLimit(2)
                        .fixedSize(horizontal: false, vertical: true)
                }
            }
            .padding(.horizontal, 8)
            .padding(.vertical, 6)
            .frame(maxWidth: .infinity, alignment: .leading)
            .background(Color.cyan.opacity(0.10))
            .clipShape(RoundedRectangle(cornerRadius: HUDTheme.innerCornerRadius, style: .continuous))
            .overlay(
                RoundedRectangle(cornerRadius: HUDTheme.innerCornerRadius, style: .continuous)
                    .strokeBorder(Color.cyan.opacity(0.22), lineWidth: 0.75)
            )
        } else if report.memoryUndone {
            HStack(spacing: 6) {
                Image(systemName: "arrow.uturn.backward.circle")
                    .font(.system(size: 10.5))
                    .foregroundStyle(.secondary)

                Text("Memory update reverted")
                    .font(.system(size: 11))
                    .foregroundStyle(.secondary)

                Spacer(minLength: 4)

                if memoryEnabled {
                    Button("Save to Memory", action: onUpdateMemory)
                        .buttonStyle(.bordered)
                        .controlSize(.mini)
                }
            }
            .padding(.horizontal, 8)
            .padding(.vertical, 5)
            .frame(maxWidth: .infinity, alignment: .leading)
            .background(Color.white.opacity(0.04))
            .clipShape(RoundedRectangle(cornerRadius: HUDTheme.innerCornerRadius, style: .continuous))
        }
    }
}
