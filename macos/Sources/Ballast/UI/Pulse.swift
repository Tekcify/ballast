import AppKit
import SwiftUI

struct HistoryChart: View {
    var points: [MemoryHistory.Point]
    var height: CGFloat = 40

    var body: some View {
        Canvas { context, size in
            guard points.count >= 2, let first = points.first, let last = points.last else { return }
            let span = max(last.at.timeIntervalSince(first.at), 1)
            let range = HistoryChart.range(points)
            func position(_ point: MemoryHistory.Point) -> CGPoint {
                let value = (point.usedFraction - range.lowerBound) / (range.upperBound - range.lowerBound)
                return CGPoint(
                    x: size.width * point.at.timeIntervalSince(first.at) / span,
                    y: 3 + (size.height - 6) * (1 - min(max(value, 0), 1))
                )
            }

            for index in 1..<points.count {
                let a = position(points[index - 1])
                let b = position(points[index])
                let tint = HistoryChart.tint(points[index].pressure)
                var area = Path()
                area.move(to: CGPoint(x: a.x, y: size.height))
                area.addLine(to: a)
                area.addLine(to: b)
                area.addLine(to: CGPoint(x: b.x, y: size.height))
                area.closeSubpath()
                context.fill(area, with: .color(tint.opacity(0.16)))
                var line = Path()
                line.move(to: a)
                line.addLine(to: b)
                context.stroke(line, with: .color(tint), style: StrokeStyle(lineWidth: 1.5, lineCap: .round, lineJoin: .round))
            }

            let end = position(last)
            let dot = CGRect(x: end.x - 3, y: end.y - 3, width: 6, height: 6)
            context.fill(Path(ellipseIn: dot), with: .color(HistoryChart.tint(last.pressure)))
        }
        .frame(height: height)
        .padding(.trailing, 3)
        .accessibilityElement()
        .accessibilityLabel(accessibilitySummary)
    }

    static func range(_ points: [MemoryHistory.Point]) -> ClosedRange<Double> {
        let values = points.map(\.usedFraction)
        let low = values.min() ?? 0
        let high = values.max() ?? 1
        let pad = max((high - low) * 0.25, 0.02)
        var lower = max(low - pad, 0)
        var upper = min(high + pad, 1)
        if upper - lower < 0.2 {
            let middle = (upper + lower) / 2
            lower = max(middle - 0.1, 0)
            upper = min(lower + 0.2, 1)
            lower = upper - 0.2
        }
        return lower...upper
    }

    static func tint(_ pressure: Probes.Pressure) -> Color {
        switch pressure {
        case .normal: Theme.appMemory
        case .warning: Theme.warning
        case .critical: Theme.critical
        }
    }

    private var accessibilitySummary: String {
        guard let first = points.first, let last = points.last else { return "Memory history" }
        let peak = points.map(\.usedFraction).max() ?? last.usedFraction
        return "Memory over the last \(Fmt.duration(last.at.timeIntervalSince(first.at))). Now \(Fmt.percent(last.usedFraction)), peak \(Fmt.percent(peak))."
    }
}

struct Vital: View {
    var label: String
    var value: String
    var tint: Color? = nil

    var body: some View {
        HStack(alignment: .firstTextBaseline, spacing: 4) {
            Text(label).font(Theme.caption).foregroundStyle(.secondary)
            Text(value).font(Theme.font(10.5, 560, tabular: true)).foregroundStyle(tint ?? .primary)
        }
    }
}

struct ToastBar: View {
    var toast: Monitor.Toast
    var onClose: () -> Void

    private var tint: Color {
        switch toast.tone {
        case .good: Theme.positive
        case .bad: Theme.critical
        case .neutral: Theme.appMemory
        }
    }

    var body: some View {
        HStack(alignment: .firstTextBaseline, spacing: 8) {
            Circle().fill(tint).frame(width: 6, height: 6).alignmentGuide(.firstTextBaseline) { $0[.bottom] - 1 }
            Text(toast.message)
                .font(Theme.font(11, 500))
                .fixedSize(horizontal: false, vertical: true)
            Spacer(minLength: 4)
            Button(action: onClose) {
                Image(systemName: "xmark")
                    .font(.system(size: 8, weight: .bold))
                    .foregroundStyle(.secondary)
                    .frame(width: 16, height: 16)
            }
            .buttonStyle(.plain)
            .accessibilityLabel("Dismiss")
        }
        .padding(.horizontal, 10)
        .padding(.vertical, 7)
        .background(RoundedRectangle(cornerRadius: 7, style: .continuous).fill(tint.opacity(0.12)))
        .accessibilityElement(children: .combine)
    }
}

enum Forecasting {
    static func line(_ forecast: DiskHistory.Forecast) -> String {
        guard let days = forecast.daysUntilFull else {
            return forecast.bytesPerDay <= 0
                ? "Free space is holding steady this week."
                : "Free space is barely moving this week."
        }
        return "Losing \(Fmt.bytes(forecast.bytesPerDay)) a day. Full in \(horizon(days))."
    }

    static func horizon(_ days: Double) -> String {
        switch days {
        case ..<1.5: "about a day"
        case ..<14: "about \(Int(days.rounded())) days"
        case ..<60: "about \(Int((days / 7).rounded())) weeks"
        case ..<365: "about \(Int((days / 30).rounded())) months"
        default: "over a year"
        }
    }

    static func tint(_ forecast: DiskHistory.Forecast) -> Color {
        guard let days = forecast.daysUntilFull else { return .secondary }
        return days < 7 ? Theme.critical : days < 21 ? Theme.warning : .secondary
    }
}

enum MenuBarGraph {
    static func image(_ points: [MemoryHistory.Point], pressure: Probes.Pressure) -> NSImage {
        let bars = 14
        let size = NSSize(width: CGFloat(bars) * 2.5, height: 16)
        let recent = Array(points.suffix(bars))
        let range = HistoryChart.range(recent)
        let tinted = pressure != .normal
        let image = NSImage(size: size, flipped: false) { rect in
            let color: NSColor = switch pressure {
            case .normal: .black
            case .warning: NSColor(Theme.warning)
            case .critical: NSColor(Theme.critical)
            }
            let offset = bars - recent.count
            for index in 0..<bars {
                let x = CGFloat(index) * 2.5
                let value = index >= offset ? recent[index - offset].usedFraction : range.lowerBound
                let fraction = (value - range.lowerBound) / (range.upperBound - range.lowerBound)
                let height = max(3, (rect.height - 2) * CGFloat(min(max(fraction, 0), 1)))
                let bar = NSRect(x: x, y: 1, width: 1.6, height: index >= offset ? height : 1)
                color.withAlphaComponent(index >= offset ? 1 : 0.25).setFill()
                NSBezierPath(roundedRect: bar, xRadius: 0.8, yRadius: 0.8).fill()
            }
            return true
        }
        image.isTemplate = !tinted
        return image
    }
}
