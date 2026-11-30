import CueCore
import SwiftUI

/// Collapsible live dual-channel transcript drawer at the bottom of the HUD.
struct HUDTranscriptDrawerView: View {
    let segments: [TranscriptSegment]
    let volatileLocalText: String
    let volatileRemoteText: String
    let userDisplayName: String

    var body: some View {
        VStack(alignment: .leading, spacing: 4) {
            HStack {
                Text("LIVE TRANSCRIPT")
                    .font(.system(size: 9, weight: .bold))
                    .tracking(0.55)
                    .foregroundStyle(.secondary)
                Spacer()
                Text("\(segments.count) turns")
                    .font(.system(size: 9.5, weight: .medium).monospacedDigit())
                    .foregroundStyle(.secondary)
            }
            .padding(.horizontal, HUDTheme.horizontalPadding)
            .padding(.top, 7)

            ScrollViewReader { proxy in
                ScrollView {
                    LazyVStack(alignment: .leading, spacing: 4.5) {
                        ForEach(segments.suffix(40)) { seg in
                            HStack(alignment: .top, spacing: 7) {
                                Text(seg.speakerLabel)
                                    .font(.system(size: 10.5, weight: .semibold))
                                    .foregroundStyle(seg.channel == .localMic ? .cyan : .green)
                                    .frame(width: 52, alignment: .trailing)
                                    .lineLimit(1)
                                Text(seg.text)
                                    .font(.system(size: 11))
                                    .foregroundStyle(.primary.opacity(0.9))
                                    .textSelection(.enabled)
                            }
                            .id(seg.id)
                        }

                        if !volatileRemoteText.isEmpty {
                            Text("Remote: \(volatileRemoteText)")
                                .font(.system(size: 11).italic())
                                .foregroundStyle(.green.opacity(0.75))
                                .padding(.leading, 59)
                        }

                        if !volatileLocalText.isEmpty {
                            Text("\(userDisplayName): \(volatileLocalText)")
                                .font(.system(size: 11).italic())
                                .foregroundStyle(.cyan.opacity(0.75))
                                .padding(.leading, 59)
                        }
                    }
                    .padding(.horizontal, HUDTheme.horizontalPadding)
                    .padding(.bottom, 8)
                }
                .frame(height: 132)
                .onChange(of: segments.count) { _, _ in
                    if let lastID = segments.last?.id {
                        withAnimation(.snappy(duration: 0.2)) {
                            proxy.scrollTo(lastID, anchor: .bottom)
                        }
                    }
                }
            }
        }
        .background(Color.black.opacity(0.22))
    }
}
