import SwiftUI

struct BatteryPane: View {
    @Bindable var monitor: Monitor

    var body: some View {
        VStack(alignment: .leading, spacing: 0) {
            if let battery = monitor.battery {
                header(battery)
                SectionGap()
                stats(battery)
                if monitor.batteryHistory.points.count > 2 {
                    SectionGap()
                    chart
                }
                if !busiest.isEmpty {
                    SectionGap()
                    drains
                }
            } else {
                SectionHeader("Battery")
                Text("This Mac has no battery.")
                    .font(Theme.body).foregroundStyle(.secondary).padding(.top, 8)
            }
        }
    }

    private func tint(_ battery: BatteryReading) -> Color {
        switch battery.state {
        case .charging, .full, .pluggedIn: Theme.positive
        case .onBattery: battery.percent <= 10 ? Theme.critical : battery.percent <= 20 ? Theme.warning : Theme.appMemory
        }
    }

    private func header(_ battery: BatteryReading) -> some View {
        VStack(alignment: .leading, spacing: 10) {
            SectionHeader(title: "Battery") {
                if monitor.lowPowerMode {
                    FlaggedText(text: "Low Power Mode", symbol: "circle.fill", font: Theme.font(9.5, 560), wraps: false)
                }
            }
            HStack(alignment: .lastTextBaseline, spacing: 7) {
                Text("\(battery.percent)%").font(Theme.display)
                Text(caption(battery)).font(Theme.body).foregroundStyle(.secondary)
            }
            MeterBar(segments: [.init(color: tint(battery), fraction: Double(battery.percent) / 100)])
        }
    }

    private func caption(_ battery: BatteryReading) -> String {
        let time = battery.minutesRemaining.map { Self.hours($0) }
        switch battery.state {
        case .full: return "fully charged"
        case .charging: return time.map { "\($0) until full" } ?? "charging"
        case .pluggedIn: return "on power, not charging"
        case .onBattery: return time.map { "\($0) left" } ?? "on battery"
        }
    }

    static func hours(_ minutes: Int) -> String {
        minutes < 60 ? "\(minutes)m" : "\(minutes / 60)h \(minutes % 60)m"
    }

    private func stats(_ battery: BatteryReading) -> some View {
        let columns = [GridItem(.flexible(), spacing: 8), GridItem(.flexible(), spacing: 8)]
        return VStack(alignment: .leading, spacing: 8) {
            LazyVGrid(columns: columns, spacing: 8) {
                StatCard(
                    label: "Health",
                    value: battery.healthPercent.map { "\($0)%" } ?? "n/a",
                    note: battery.needsService ? "Service recommended" : "of original capacity",
                    tint: battery.needsService ? Theme.warningText : nil
                )
                StatCard(
                    label: "Cycles",
                    value: battery.cycleCount.map(String.init) ?? "n/a",
                    note: "charge cycles"
                )
                StatCard(
                    label: battery.state == .charging ? "Charging at" : "Power draw",
                    value: battery.watts.map { String(format: "%.1f W", abs($0)) } ?? "n/a",
                    note: battery.adapterWatts.map { "\($0) W adapter" } ?? (battery.isPluggedIn ? "adapter connected" : "on battery")
                )
                if let celsius = battery.temperatureCelsius {
                    StatCard(
                        label: "Temperature",
                        value: String(format: "%.0f°C", celsius),
                        note: celsius >= 38 ? "Running warm" : "normal",
                        tint: celsius >= 38 ? Theme.warningText : nil
                    )
                } else {
                    StatCard(
                        label: "Voltage",
                        value: battery.volts.map { String(format: "%.2f V", $0) } ?? "n/a",
                        note: "at the pack"
                    )
                }
            }
            if let max = battery.maxCapacitymAh, let design = battery.designCapacitymAh {
                Text("Holds \(max) mAh now, \(design) mAh when new.")
                    .font(Theme.caption).foregroundStyle(.tertiary)
            }
        }
    }

    private var chart: some View {
        VStack(alignment: .leading, spacing: 8) {
            SectionHeader("Charge since you opened Ballast")
            BatteryChart(points: monitor.batteryHistory.points)
                .frame(height: 54)
        }
    }

    private var busiest: [AppGroup] {
        monitor.groups
            .filter { !Grouping.isEssential($0) && $0.cpuPercent >= 1 }
            .sorted { $0.cpuPercent > $1.cpuPercent }
            .prefix(5).map { $0 }
    }

    private var drains: some View {
        VStack(alignment: .leading, spacing: 8) {
            SectionHeader("Working hardest right now")
            VStack(spacing: 7) {
                ForEach(busiest) { group in
                    HStack(spacing: 8) {
                        AppIcon(bundlePath: group.bundlePath, size: 16)
                        Text(group.name).font(Theme.rowTitle).lineLimit(1)
                        Spacer(minLength: 4)
                        Text(String(format: "%.0f%% CPU", group.cpuPercent)).font(Theme.number).foregroundStyle(.secondary)
                    }
                }
            }
            Text("CPU is the closest signal to battery drain for any one app.")
                .font(Theme.caption).foregroundStyle(.tertiary)
        }
    }
}

private struct BatteryChart: View {
    var points: [BatteryHistory.Point]

    var body: some View {
        GeometryReader { proxy in
            let w = proxy.size.width, h = proxy.size.height
            let start = points.first?.at.timeIntervalSince1970 ?? 0
            let span = max((points.last?.at.timeIntervalSince1970 ?? 1) - start, 1)
            let position: (BatteryHistory.Point) -> CGPoint = {
                CGPoint(
                    x: w * ($0.at.timeIntervalSince1970 - start) / span,
                    y: h - h * CGFloat($0.percent) / 100
                )
            }
            ZStack {
                ForEach([25, 50, 75], id: \.self) { mark in
                    Rectangle().fill(Theme.hairline).frame(height: 1)
                        .position(x: w / 2, y: h - h * CGFloat(mark) / 100)
                }
                Path { path in
                    for (index, point) in points.enumerated() {
                        index == 0 ? path.move(to: position(point)) : path.addLine(to: position(point))
                    }
                }
                .stroke(Theme.appMemory, style: StrokeStyle(lineWidth: 1.6, lineCap: .round, lineJoin: .round))
            }
        }
        .accessibilityLabel("Battery charge over time")
    }
}
