import Charts
import CueCore
import SwiftUI

/// Native SwiftUI + Swift Charts renderer for Cue's 6 typed visual card primitives.
struct VisualCardView: View {
    let visual: CardVisual
    let onToggleChecklistItem: (UUID) -> Void

    @State private var showAllTableRows = false
    @State private var isHoveringTableToggle = false

    var body: some View {
        switch visual {
        case .metrics(let items):
            metricsView(items)
        case .table(let table):
            tableView(table)
        case .chart(let chart):
            chartView(chart)
        case .quote(let quote):
            quoteView(quote)
        case .person(let person):
            personView(person)
        case .checklist(let items):
            checklistView(items)
        }
    }

    // MARK: - 1. Metrics Strip

    @ViewBuilder
    private func metricsView(_ items: [MetricItem]) -> some View {
        if !items.isEmpty {
            let columnCount = max(1, min(items.count, 3))
            let columns = Array(repeating: GridItem(.flexible(), spacing: 7), count: columnCount)
            LazyVGrid(columns: columns, spacing: 7) {
                ForEach(items) { item in
                    let tint = colorFromName(item.accent)
                    VStack(alignment: .leading, spacing: 3) {
                        Text(item.label.uppercased())
                            .font(.system(size: 8.5, weight: .bold))
                            .tracking(0.45)
                            .foregroundStyle(.secondary)
                            .lineLimit(1)
                        Text(item.value)
                            .font(.system(size: 16, weight: .bold).monospacedDigit())
                            .foregroundStyle(tint)
                            .lineLimit(1)
                            .minimumScaleFactor(0.75)
                        if let note = item.note, !note.isEmpty {
                            Text(note)
                                .font(.system(size: 9.5, weight: .medium).monospacedDigit())
                                .foregroundStyle(.secondary)
                                .lineLimit(1)
                        }
                    }
                    .padding(.horizontal, 9)
                    .padding(.vertical, 8)
                    .frame(maxWidth: .infinity, alignment: .leading)
                    .background(tint.opacity(0.10))
                    .clipShape(RoundedRectangle(cornerRadius: 8, style: .continuous))
                    .overlay(
                        RoundedRectangle(cornerRadius: 8, style: .continuous)
                            .strokeBorder(
                                LinearGradient(
                                    colors: [tint.opacity(0.32), tint.opacity(0.14)],
                                    startPoint: .top,
                                    endPoint: .bottom
                                ),
                                lineWidth: 0.75
                            )
                    )
                }
            }
        }
    }

    // MARK: - 2. Compact Table

    @ViewBuilder
    private func tableView(_ table: TableVisual) -> some View {
        if !table.headers.isEmpty, !table.rows.isEmpty {
            let maxCompactRows = 5
            let visibleRows = showAllTableRows ? table.rows : Array(table.rows.prefix(maxCompactRows))

            VStack(alignment: .leading, spacing: 5) {
                VStack(spacing: 0) {
                    // Header row
                    HStack(spacing: 8) {
                        ForEach(Array(table.headers.enumerated()), id: \.offset) { idx, header in
                            Text(header.uppercased())
                                .font(.system(size: 8.5, weight: .bold))
                                .tracking(0.45)
                                .foregroundStyle(.secondary)
                                .frame(maxWidth: .infinity, alignment: idx == 0 ? .leading : .trailing)
                                .lineLimit(1)
                        }
                    }
                    .padding(.horizontal, 9)
                    .padding(.vertical, 6)
                    .background(Color.white.opacity(0.07))

                    Rectangle()
                        .fill(Color.white.opacity(0.08))
                        .frame(height: 0.5)

                    // Data rows
                    ForEach(Array(visibleRows.enumerated()), id: \.offset) { rowIdx, row in
                        HStack(spacing: 8) {
                            ForEach(Array(table.headers.indices), id: \.self) { colIdx in
                                let cell = colIdx < row.count ? row[colIdx] : ""
                                Text(cell)
                                    .font(.system(size: 11, weight: colIdx == 0 ? .medium : .regular).monospacedDigit())
                                    .foregroundStyle(.primary.opacity(colIdx == 0 ? 1.0 : 0.76))
                                    .frame(maxWidth: .infinity, alignment: colIdx == 0 ? .leading : .trailing)
                                    .lineLimit(2)
                            }
                        }
                        .padding(.horizontal, 9)
                        .padding(.vertical, 5.5)
                        .background(rowIdx.isMultiple(of: 2) ? Color.clear : Color.white.opacity(0.028))
                    }
                }
                .background(Color.white.opacity(0.03))
                .clipShape(RoundedRectangle(cornerRadius: 8, style: .continuous))
                .overlay(
                    RoundedRectangle(cornerRadius: 8, style: .continuous)
                        .strokeBorder(Color.white.opacity(0.10), lineWidth: 0.75)
                )
                .animation(.snappy(duration: 0.2), value: showAllTableRows)

                if (table.caption != nil && !(table.caption ?? "").isEmpty) || table.rows.count > maxCompactRows {
                    HStack {
                        if let caption = table.caption, !caption.isEmpty {
                            Text(caption)
                                .font(.system(size: 9.5))
                                .foregroundStyle(.secondary)
                        }
                        Spacer()
                        if table.rows.count > maxCompactRows {
                            Button {
                                withAnimation(.snappy(duration: 0.2)) {
                                    showAllTableRows.toggle()
                                }
                            } label: {
                                HStack(spacing: 3) {
                                    Text(showAllTableRows ? "Show less" : "Show all \(table.rows.count) rows")
                                    Image(systemName: "chevron.down")
                                        .font(.system(size: 8, weight: .semibold))
                                        .rotationEffect(.degrees(showAllTableRows ? 180 : 0))
                                }
                                .font(.system(size: 10, weight: .medium))
                                .foregroundStyle(isHoveringTableToggle ? Color.accentColor : Color.accentColor.opacity(0.85))
                                .padding(.horizontal, 5)
                                .padding(.vertical, 2)
                                .background(isHoveringTableToggle ? Color.accentColor.opacity(0.12) : Color.clear)
                                .clipShape(Capsule())
                            }
                            .buttonStyle(.plain)
                            .onHover { isHoveringTableToggle = $0 }
                            .animation(.snappy(duration: 0.15), value: isHoveringTableToggle)
                        }
                    }
                }
            }
        }
    }

    // MARK: - 3. Native Swift Charts (Bar, Horizontal Bar, Line)

    @ViewBuilder
    private func chartView(_ chart: ChartVisual) -> some View {
        let validPoints = chart.points.filter { $0.value.isFinite }

        if !validPoints.isEmpty {
            VStack(alignment: .leading, spacing: 5) {
                Group {
                    switch chart.style {
                    case .bar:
                        Chart(validPoints) { pt in
                            let barColor = colorFromName(pt.accent)
                            BarMark(
                                x: .value("Label", pt.label),
                                y: .value("Value", pt.value)
                            )
                            .foregroundStyle(
                                LinearGradient(
                                    colors: [barColor, barColor.opacity(0.72)],
                                    startPoint: .top,
                                    endPoint: .bottom
                                )
                            )
                            .cornerRadius(4)
                            .annotation(position: .top, spacing: 3) {
                                Text(formatValue(pt.value, unit: chart.unit))
                                    .font(.system(size: 9.5, weight: .semibold).monospacedDigit())
                                    .foregroundStyle(.primary.opacity(0.85))
                            }
                        }
                        .chartYAxis(.hidden)
                        .chartXAxis {
                            AxisMarks { _ in
                                AxisValueLabel()
                                    .font(.system(size: 9.5, weight: .medium))
                                    .foregroundStyle(.secondary)
                            }
                        }
                        .frame(height: 118)

                    case .horizontalBar:
                        Chart(validPoints) { pt in
                            let barColor = colorFromName(pt.accent)
                            BarMark(
                                x: .value("Value", pt.value),
                                y: .value("Label", pt.label)
                            )
                            .foregroundStyle(
                                LinearGradient(
                                    colors: [barColor.opacity(0.75), barColor],
                                    startPoint: .leading,
                                    endPoint: .trailing
                                )
                            )
                            .cornerRadius(4)
                            .annotation(position: .trailing, spacing: 5) {
                                Text(formatValue(pt.value, unit: chart.unit))
                                    .font(.system(size: 9.5, weight: .semibold).monospacedDigit())
                                    .foregroundStyle(.primary.opacity(0.9))
                            }
                        }
                        .chartXAxis(.hidden)
                        .chartYAxis {
                            AxisMarks { _ in
                                AxisValueLabel()
                                    .font(.system(size: 10, weight: .medium))
                                    .foregroundStyle(.primary.opacity(0.84))
                            }
                        }
                        .frame(height: CGFloat(min(280, max(92, validPoints.count * 28))))

                    case .line:
                        Chart(validPoints) { pt in
                            if validPoints.count >= 2 {
                                AreaMark(
                                    x: .value("Label", pt.label),
                                    y: .value("Value", pt.value)
                                )
                                .foregroundStyle(
                                    LinearGradient(
                                        colors: [Color.cyan.opacity(0.18), Color.cyan.opacity(0.0)],
                                        startPoint: .top,
                                        endPoint: .bottom
                                    )
                                )
                                .interpolationMethod(.catmullRom)

                                LineMark(
                                    x: .value("Label", pt.label),
                                    y: .value("Value", pt.value)
                                )
                                .foregroundStyle(.cyan)
                                .lineStyle(StrokeStyle(lineWidth: 2, lineCap: .round))
                                .interpolationMethod(.catmullRom)
                            }

                            PointMark(
                                x: .value("Label", pt.label),
                                y: .value("Value", pt.value)
                            )
                            .foregroundStyle(.cyan)
                            .symbolSize(26)
                        }
                        .chartYAxis {
                            AxisMarks(values: .automatic(desiredCount: 3)) { _ in
                                AxisGridLine()
                                    .foregroundStyle(Color.white.opacity(0.07))
                                AxisValueLabel()
                                    .font(.system(size: 9.5).monospacedDigit())
                                    .foregroundStyle(.secondary)
                            }
                        }
                        .chartXAxis {
                            AxisMarks { _ in
                                AxisValueLabel()
                                    .font(.system(size: 9.5, weight: .medium))
                                    .foregroundStyle(.secondary)
                            }
                        }
                        .frame(height: 118)
                    }
                }
                .padding(10)
                .background(Color.white.opacity(0.035))
                .clipShape(RoundedRectangle(cornerRadius: 8, style: .continuous))
                .overlay(
                    RoundedRectangle(cornerRadius: 8, style: .continuous)
                        .strokeBorder(Color.white.opacity(0.09), lineWidth: 0.75)
                )

                if let caption = chart.caption, !caption.isEmpty {
                    Text(caption)
                        .font(.system(size: 9.5))
                        .foregroundStyle(.secondary)
                }
            }
        }
    }

    // MARK: - 4. Verbatim Quote Evidence

    @ViewBuilder
    private func quoteView(_ quote: QuoteVisual) -> some View {
        let trimmedText = quote.text.trimmingCharacters(in: .whitespacesAndNewlines)
        if !trimmedText.isEmpty {
            HStack(alignment: .top, spacing: 9) {
                RoundedRectangle(cornerRadius: 2, style: .continuous)
                    .fill(Color.cyan.opacity(0.75))
                    .frame(width: 2.5)
                VStack(alignment: .leading, spacing: 4) {
                    Text("“\(trimmedText)”")
                        .font(.system(size: 11.5).italic())
                        .foregroundStyle(.primary.opacity(0.94))
                        .lineSpacing(2)
                        .fixedSize(horizontal: false, vertical: true)
                    let meta = [quote.speaker, quote.timestamp]
                        .compactMap { $0 }
                        .filter { !$0.isEmpty }
                        .joined(separator: " · ")
                    if !meta.isEmpty {
                        Text("— \(meta)")
                            .font(.system(size: 10, weight: .medium).monospacedDigit())
                            .foregroundStyle(.secondary)
                    }
                }
            }
            .padding(.horizontal, 10)
            .padding(.vertical, 8)
            .frame(maxWidth: .infinity, alignment: .leading)
            .background(Color.cyan.opacity(0.075))
            .clipShape(RoundedRectangle(cornerRadius: 8, style: .continuous))
            .overlay(
                RoundedRectangle(cornerRadius: 8, style: .continuous)
                    .strokeBorder(Color.cyan.opacity(0.18), lineWidth: 0.75)
            )
        }
    }

    // MARK: - 5. Person / Attendee Dossier

    private func personView(_ person: PersonVisual) -> some View {
        let trimmedName = person.name.trimmingCharacters(in: .whitespacesAndNewlines)
        let initial = trimmedName.first.map { String($0).uppercased() } ?? "?"

        return VStack(alignment: .leading, spacing: 7) {
            HStack(spacing: 9) {
                ZStack {
                    Circle()
                        .fill(
                            LinearGradient(
                                colors: [Color.blue.opacity(0.32), Color.blue.opacity(0.18)],
                                startPoint: .topLeading,
                                endPoint: .bottomTrailing
                            )
                        )
                        .frame(width: 28, height: 28)
                        .overlay(
                            Circle()
                                .strokeBorder(Color.blue.opacity(0.38), lineWidth: 0.75)
                        )
                    Text(initial)
                        .font(.system(size: 12, weight: .bold))
                        .foregroundStyle(.blue)
                }
                VStack(alignment: .leading, spacing: 1.5) {
                    Text(trimmedName.isEmpty ? "Unknown" : trimmedName)
                        .font(.system(size: 12.5, weight: .semibold))
                        .foregroundStyle(.primary)
                    let sub = [person.role, person.org]
                        .compactMap { $0 }
                        .filter { !$0.isEmpty }
                        .joined(separator: " · ")
                    if !sub.isEmpty {
                        Text(sub)
                            .font(.system(size: 10.5))
                            .foregroundStyle(.secondary)
                            .lineLimit(1)
                    }
                }
                Spacer(minLength: 4)
                if let last = person.lastInteraction, !last.isEmpty {
                    Text(last)
                        .font(.system(size: 9.5, weight: .medium))
                        .foregroundStyle(.secondary)
                        .padding(.horizontal, 7)
                        .padding(.vertical, 2.5)
                        .background(Color.white.opacity(0.07))
                        .clipShape(Capsule())
                        .overlay(
                            Capsule()
                                .strokeBorder(Color.white.opacity(0.09), lineWidth: 0.5)
                        )
                }
            }

            if !person.facts.isEmpty {
                VStack(alignment: .leading, spacing: 3) {
                    ForEach(person.facts.prefix(3), id: \.self) { fact in
                        HStack(alignment: .top, spacing: 5) {
                            Text("•")
                                .font(.system(size: 11, weight: .bold))
                                .foregroundStyle(.blue.opacity(0.85))
                            Text(fact)
                                .font(.system(size: 11))
                                .foregroundStyle(.primary.opacity(0.88))
                                .lineSpacing(1.5)
                                .fixedSize(horizontal: false, vertical: true)
                        }
                    }
                }
            }
        }
        .padding(9)
        .background(Color.blue.opacity(0.08))
        .clipShape(RoundedRectangle(cornerRadius: 8, style: .continuous))
        .overlay(
            RoundedRectangle(cornerRadius: 8, style: .continuous)
                .strokeBorder(Color.blue.opacity(0.20), lineWidth: 0.75)
        )
    }

    // MARK: - 6. Interactive Live Talk-Track Checklist

    @ViewBuilder
    private func checklistView(_ items: [ChecklistItem]) -> some View {
        if !items.isEmpty {
            VStack(alignment: .leading, spacing: 2) {
                ForEach(items) { item in
                    ChecklistRowButton(item: item) {
                        onToggleChecklistItem(item.id)
                    }
                }
            }
            .padding(6)
            .frame(maxWidth: .infinity, alignment: .leading)
            .background(Color.yellow.opacity(0.07))
            .clipShape(RoundedRectangle(cornerRadius: 8, style: .continuous))
            .overlay(
                RoundedRectangle(cornerRadius: 8, style: .continuous)
                    .strokeBorder(Color.yellow.opacity(0.18), lineWidth: 0.75)
            )
        }
    }

    // MARK: - Helpers

    private func colorFromName(_ name: String?) -> Color {
        switch name?.lowercased() {
        case "green": return .green
        case "cyan": return .cyan
        case "blue": return .blue
        case "purple": return .purple
        case "orange": return .orange
        case "red": return .red
        case "yellow": return .yellow
        default: return .cyan
        }
    }

    private func formatValue(_ val: Double, unit: String?) -> String {
        guard val.isFinite else { return "—" }
        let formatted: String
        if val.rounded() == val, abs(val) < Double(Int.max / 2) {
            formatted = String(Int(val))
        } else if abs(val) >= 1_000_000 {
            formatted = String(format: "%.1fM", val / 1_000_000)
        } else {
            formatted = String(format: "%.1f", val)
        }
        guard let unit, !unit.isEmpty else { return formatted }
        if unit.hasPrefix("$") {
            return "\(unit)\(formatted)"
        }
        return "\(formatted)\(unit)"
    }
}

private struct ChecklistRowButton: View {
    let item: ChecklistItem
    let onToggle: () -> Void

    @State private var isHovering = false

    var body: some View {
        Button {
            withAnimation(.snappy(duration: 0.18)) {
                onToggle()
            }
        } label: {
            HStack(alignment: .top, spacing: 8) {
                Image(systemName: item.isChecked ? "checkmark.circle.fill" : "circle")
                    .font(.system(size: 13))
                    .foregroundStyle(item.isChecked ? .green : (isHovering ? .yellow : .yellow.opacity(0.82)))
                    .contentTransition(.symbolEffect(.replace))
                    .padding(.top, 0.5)
                Text(item.text)
                    .font(.system(size: 11.5))
                    .strikethrough(item.isChecked, color: .secondary)
                    .foregroundStyle(item.isChecked ? Color.secondary : Color.primary.opacity(0.94))
                    .lineSpacing(1.5)
                    .multilineTextAlignment(.leading)
                    .fixedSize(horizontal: false, vertical: true)
                Spacer(minLength: 0)
            }
            .padding(.horizontal, 6)
            .padding(.vertical, 4.5)
            .background(isHovering ? Color.white.opacity(0.065) : Color.clear)
            .clipShape(RoundedRectangle(cornerRadius: 6, style: .continuous))
            .contentShape(RoundedRectangle(cornerRadius: 6, style: .continuous))
        }
        .buttonStyle(.plain)
        .onHover { isHovering = $0 }
        .animation(.snappy(duration: 0.15), value: isHovering)
        .animation(.snappy(duration: 0.18), value: item.isChecked)
    }
}
