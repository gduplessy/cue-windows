import AppKit
import CueCore
import SwiftUI

/// Post-call summary card with Markdown export link and one-click `Sync Recap` action.
struct HUDPostCallView: View {
    let report: PostCallReport
    let isSyncing: Bool
    let onSyncRecap: () -> Void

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

            HStack {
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
                Spacer()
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
}
