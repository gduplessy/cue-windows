import CueCore
import SwiftUI

/// Collapsible section showing anticipated upcoming questions.
/// Strictly displays ONLY questions that have a non-empty prepared answer.
struct HUDPreemptedQuestionsView: View {
    let questions: [PreemptedQuestion]
    let isPreempting: Bool
    @Binding var isExpanded: Bool

    private var answeredQuestions: [PreemptedQuestion] {
        questions.filter {
            !$0.preparedAnswer.trimmingCharacters(in: .whitespacesAndNewlines).isEmpty
        }
    }

    var body: some View {
        if !answeredQuestions.isEmpty {
            VStack(alignment: .leading, spacing: 7) {
                Button {
                    isExpanded.toggle()
                } label: {
                    HStack(spacing: 6) {
                        Image(systemName: "sparkles")
                            .font(.system(size: 10.5, weight: .semibold))
                            .foregroundStyle(.purple)

                        Text("LIKELY NEXT")
                            .font(.system(size: 9.5, weight: .bold))
                            .tracking(0.6)
                            .foregroundStyle(.secondary)

                        Text("\(answeredQuestions.count)")
                            .font(.system(size: 9.5, weight: .bold).monospacedDigit())
                            .foregroundStyle(.purple)
                            .padding(.horizontal, 6)
                            .padding(.vertical, 1.5)
                            .background(Color.purple.opacity(0.18))
                            .clipShape(Capsule())

                        if isPreempting {
                            ProgressView()
                                .controlSize(.mini)
                                .scaleEffect(0.68)
                        }

                        Spacer()

                        Image(systemName: "chevron.down")
                            .font(.system(size: 9.5, weight: .semibold))
                            .foregroundStyle(.secondary)
                            .rotationEffect(.degrees(isExpanded ? 0 : -90))
                    }
                    .padding(.horizontal, 2)
                    .padding(.vertical, 2)
                    .contentShape(Rectangle())
                }
                .buttonStyle(.plain)

                if isExpanded {
                    VStack(spacing: 7) {
                        ForEach(answeredQuestions) { item in
                            VStack(alignment: .leading, spacing: 6) {
                                Text(item.question)
                                    .font(.system(size: 12, weight: .semibold))
                                    .foregroundStyle(.primary)
                                    .fixedSize(horizontal: false, vertical: true)

                                Text(item.preparedAnswer)
                                    .font(.system(size: 11.5))
                                    .foregroundStyle(.primary.opacity(0.78))
                                    .lineSpacing(2)
                                    .fixedSize(horizontal: false, vertical: true)

                                if !item.supportingFacts.isEmpty {
                                    FlowChipsLayout(spacing: 5) {
                                        ForEach(item.supportingFacts, id: \.self) { fact in
                                            Text(fact)
                                                .font(.system(size: 10, weight: .medium))
                                                .foregroundStyle(.purple.opacity(0.95))
                                                .lineLimit(2)
                                                .padding(.horizontal, 7.5)
                                                .padding(.vertical, 3)
                                                .background(Color.purple.opacity(0.14))
                                                .clipShape(Capsule())
                                                .overlay(
                                                    Capsule()
                                                        .strokeBorder(Color.purple.opacity(0.24), lineWidth: 0.5)
                                                )
                                        }
                                    }
                                    .padding(.top, 1)
                                }
                            }
                            .padding(10)
                            .frame(maxWidth: .infinity, alignment: .leading)
                            .background(Color.purple.opacity(0.09))
                            .clipShape(RoundedRectangle(cornerRadius: HUDTheme.cardCornerRadius, style: .continuous))
                            .overlay(
                                RoundedRectangle(cornerRadius: HUDTheme.cardCornerRadius, style: .continuous)
                                    .strokeBorder(Color.purple.opacity(0.22), lineWidth: 0.75)
                            )
                        }
                    }
                    .transition(.opacity.combined(with: .scale(scale: 0.98, anchor: .top)))
                }
            }
        }
    }
}
