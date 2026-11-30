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
                headerButton

                if isExpanded {
                    VStack(spacing: 7) {
                        ForEach(answeredQuestions) { item in
                            questionCard(for: item)
                        }
                    }
                    .transition(.opacity.combined(with: .scale(scale: 0.98, anchor: .top)))
                }
            }
        }
    }

    private static let lavenderAccent = Color(red: 0.80, green: 0.62, blue: 1.0)

    private var headerButton: some View {
        Button {
            isExpanded.toggle()
        } label: {
            HStack(spacing: 6) {
                Image(systemName: "sparkles")
                    .font(.system(size: 10.5, weight: .semibold))
                    .foregroundStyle(Self.lavenderAccent)

                Text("LIKELY NEXT")
                    .font(.system(size: 9.5, weight: .bold))
                    .tracking(0.6)
                    .foregroundStyle(.white.opacity(0.76))

                Text("\(answeredQuestions.count)")
                    .font(.system(size: 9.5, weight: .bold).monospacedDigit())
                    .foregroundStyle(.white.opacity(0.96))
                    .padding(.horizontal, 6)
                    .padding(.vertical, 1.5)
                    .background(Color.purple.opacity(0.55))
                    .clipShape(Capsule())
                    .overlay(
                        Capsule()
                            .strokeBorder(Self.lavenderAccent.opacity(0.45), lineWidth: 0.5)
                    )

                if isPreempting {
                    ProgressView()
                        .controlSize(.mini)
                        .scaleEffect(0.68)
                }

                Spacer()

                Image(systemName: "chevron.down")
                    .font(.system(size: 9.5, weight: .semibold))
                    .foregroundStyle(.white.opacity(0.72))
                    .rotationEffect(.degrees(isExpanded ? 0 : -90))
            }
            .padding(.horizontal, 2)
            .padding(.vertical, 2)
            .contentShape(Rectangle())
        }
        .buttonStyle(.plain)
    }

    private func questionCard(for item: PreemptedQuestion) -> some View {
        VStack(alignment: .leading, spacing: 6) {
            Text(item.question)
                .font(.system(size: 12, weight: .semibold))
                .foregroundStyle(.white.opacity(0.96))
                .fixedSize(horizontal: false, vertical: true)

            Text(item.preparedAnswer)
                .font(.system(size: 11.5))
                .foregroundStyle(.white.opacity(0.86))
                .lineSpacing(2)
                .fixedSize(horizontal: false, vertical: true)

            if !item.supportingFacts.isEmpty {
                FlowChipsLayout(spacing: 5) {
                    ForEach(item.supportingFacts, id: \.self) { fact in
                        factChip(fact)
                    }
                }
                .padding(.top, 1)
            }
        }
        .padding(10)
        .frame(maxWidth: .infinity, alignment: .leading)
        .background {
            ZStack {
                Color.black.opacity(0.24)
                Color.purple.opacity(0.14)
            }
        }
        .clipShape(RoundedRectangle(cornerRadius: HUDTheme.cardCornerRadius, style: .continuous))
        .overlay(
            RoundedRectangle(cornerRadius: HUDTheme.cardCornerRadius, style: .continuous)
                .strokeBorder(Self.lavenderAccent.opacity(0.32), lineWidth: 0.75)
        )
    }

    private func factChip(_ fact: String) -> some View {
        Text(fact)
            .font(.system(size: 10, weight: .medium))
            .foregroundStyle(.white.opacity(0.92))
            .lineLimit(2)
            .padding(.horizontal, 8)
            .padding(.vertical, 3.5)
            .background {
                ZStack {
                    Color.black.opacity(0.32)
                    Color.purple.opacity(0.24)
                }
            }
            .clipShape(Capsule())
            .overlay(
                Capsule()
                    .strokeBorder(Self.lavenderAccent.opacity(0.42), lineWidth: 0.6)
            )
    }
}
