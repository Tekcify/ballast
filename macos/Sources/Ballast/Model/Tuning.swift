import Foundation

/// How eager Ballast is. Light stays quiet and light on the machine, Max warns
/// and acts early. Safety rules never change with the mode.
nonisolated enum TuningMode: String, CaseIterable, Identifiable, Sendable {
    case light, balanced, max

    var id: String { rawValue }

    var label: String {
        switch self {
        case .light: "Light"
        case .balanced: "Balanced"
        case .max: "Max"
        }
    }
}

/// The hardware facts every tuned value is worked out from.
nonisolated struct MachineProfile: Sendable, Equatable {
    var ramGB: Double
    /// Memory apps can never use: wired kernel memory and graphics carved out of RAM.
    var reservedGB: Double
    var performanceCores: Int
    var efficiencyCores: Int
    var diskGB: Double
    var onBattery: Bool
    var isArm: Bool
    var model: String = ""

    var usableGB: Double { Swift.max(ramGB - reservedGB, 0) }

    /// An efficiency core counts as half a performance core.
    var effectiveCores: Double {
        Double(Swift.max(performanceCores, 0)) + 0.5 * Double(Swift.max(efficiencyCores, 0))
    }
}

/// One tuned setting, with the reason shown beside it.
nonisolated struct TunedValue: Sendable, Equatable, Identifiable {
    var key: String
    var label: String
    /// Flags are 1 for on and 0 for off.
    var value: Double
    var unit: String
    var why: String
    var isFlag = false

    var id: String { key }

    /// The value as shown beside its label, such as "4.3 GB", "20%" or "yes".
    var display: String {
        if isFlag { return value != 0 ? "yes" : "no" }
        let number = Tuner.number(value)
        if unit.isEmpty { return number }
        return unit.hasPrefix("%") ? number + unit : "\(number) \(unit)"
    }
}

/// The shared rule sheet, `shared/tuning/tuning.json`. The app carries a
/// generated copy (`TuningSheetJSON`); a test keeps the two identical.
nonisolated struct TuningSheet: Sendable {
    nonisolated enum Setting: Decodable, Sendable, Equatable {
        case number(Double)
        case flag(Bool)

        init(from decoder: any Decoder) throws {
            let container = try decoder.singleValueContainer()
            if let number = try? container.decode(Double.self) {
                self = .number(number)
            } else {
                self = .flag(try container.decode(Bool.self))
            }
        }
    }

    nonisolated struct Fast: Decodable, Sendable {
        var mode: String
        var seconds: Double
        var minCores: Double
    }

    nonisolated struct Rule: Decodable, Sendable {
        var kind: String
        var label: String
        var basis: String?
        var unit: String
        var step: Double?
        var factor: [String: Double]?
        var min: Double
        var max: Double
        var gbPerJob: Double
        var coresPerJob: Double
        var add: [String: Double]?
        var batteryAdd: Double
        var seconds: [String: Double]?
        var fast: Fast?
        var value: [String: Setting]?

        private enum CodingKeys: String, CodingKey {
            case kind, label, basis, unit, step, factor, min, max, gbPerJob, coresPerJob, add, batteryAdd, seconds, fast, value
        }

        init(from decoder: any Decoder) throws {
            let c = try decoder.container(keyedBy: CodingKeys.self)
            kind = try c.decode(String.self, forKey: .kind)
            label = try c.decodeIfPresent(String.self, forKey: .label) ?? ""
            basis = try c.decodeIfPresent(String.self, forKey: .basis)
            unit = try c.decodeIfPresent(String.self, forKey: .unit) ?? ""
            step = try c.decodeIfPresent(Double.self, forKey: .step)
            factor = try c.decodeIfPresent([String: Double].self, forKey: .factor)
            min = try c.decodeIfPresent(Double.self, forKey: .min) ?? 0
            max = try c.decodeIfPresent(Double.self, forKey: .max) ?? .greatestFiniteMagnitude
            gbPerJob = try c.decodeIfPresent(Double.self, forKey: .gbPerJob) ?? 1
            coresPerJob = try c.decodeIfPresent(Double.self, forKey: .coresPerJob) ?? 1
            add = try c.decodeIfPresent([String: Double].self, forKey: .add)
            batteryAdd = try c.decodeIfPresent(Double.self, forKey: .batteryAdd) ?? 0
            seconds = try c.decodeIfPresent([String: Double].self, forKey: .seconds)
            fast = try c.decodeIfPresent(Fast.self, forKey: .fast)
            value = try c.decodeIfPresent([String: Setting].self, forKey: .value)
        }
    }

    nonisolated struct SheetError: Error, Sendable {
        var message: String
    }

    private nonisolated struct Raw: Decodable {
        var modes: [String]
        var settings: [String: Rule]
    }

    static let kinds: Set<String> = ["share", "heavyJobs", "scanJobs", "refresh", "fixed", "flag"]
    static let bases: Set<String> = ["usableGB", "usableMB", "ramGB", "diskGB", "effectiveCores"]

    var modes: [String]
    var settings: [String: Rule]
    /// Setting keys in the order the sheet lists them, which is the order shown.
    var order: [String]

    static let standard: TuningSheet? = try? parse(TuningSheetJSON.json)

    static func parse(_ json: String) throws -> TuningSheet {
        let raw = try JSONDecoder().decode(Raw.self, from: Data(json.utf8))
        for mode in TuningMode.allCases where !raw.modes.contains(mode.rawValue) {
            throw SheetError(message: "mode \(mode.rawValue) is missing")
        }
        for (key, rule) in raw.settings {
            guard kinds.contains(rule.kind) else { throw SheetError(message: "\(key): unknown kind \(rule.kind)") }
            guard !rule.label.trimmingCharacters(in: .whitespaces).isEmpty else { throw SheetError(message: "\(key): no label") }
            let perMode: [String: Any]? = switch rule.kind {
            case "share": rule.factor
            case "heavyJobs", "scanJobs": rule.add
            case "refresh": rule.seconds
            default: rule.value
            }
            if raw.modes.contains(where: { perMode?[$0] == nil }) {
                throw SheetError(message: "\(key): a mode has no value")
            }
            if rule.kind == "share" {
                guard let basis = rule.basis, bases.contains(basis) else { throw SheetError(message: "\(key): unknown basis") }
                guard (rule.step ?? 0) > 0 else { throw SheetError(message: "\(key): step must be positive") }
            }
        }
        // Only the desktop settings, which come before the "chrome" section.
        let desktop = json.range(of: "\"chrome\"").map { json[..<$0.lowerBound] } ?? Substring(json)
        let order = raw.settings.keys.sorted {
            (desktop.range(of: "\"\($0)\"")?.lowerBound ?? desktop.endIndex)
                < (desktop.range(of: "\"\($1)\"")?.lowerBound ?? desktop.endIndex)
        }
        return TuningSheet(modes: raw.modes, settings: raw.settings, order: order)
    }
}

/// Works out every setting for one machine and mode from the shared sheet.
/// Pure arithmetic, mirroring `Tuner` in `windows/src/Ballast.Core`; both are
/// checked against `shared/tuning/machines.json`.
nonisolated enum Tuner {
    static func derive(_ machine: MachineProfile, _ mode: TuningMode, sheet: TuningSheet? = TuningSheet.standard) -> [TunedValue] {
        guard let sheet else { return [] }
        let key = mode.rawValue
        return sheet.order.compactMap { name in
            guard let rule = sheet.settings[name] else { return nil }
            var value: TunedValue
            switch rule.kind {
            case "share": value = share(name, rule, machine, key)
            case "heavyJobs": value = heavyJobs(name, rule, machine, key)
            case "scanJobs": value = scanJobs(name, rule, machine, key)
            case "refresh": value = refresh(name, rule, machine, mode)
            case "fixed":
                guard case .number(let number) = rule.value?[key] else { return nil }
                value = TunedValue(key: name, label: "", value: number, unit: rule.unit, why: modeReason(mode))
            default:
                guard case .flag(let on) = rule.value?[key] else { return nil }
                value = TunedValue(key: name, label: "", value: on ? 1 : 0, unit: rule.unit, why: modeReason(mode), isFlag: true)
            }
            value.label = rule.label
            return value
        }
    }

    /// Rounds to the rule's step. The tiny nudge makes an exact midpoint round
    /// up here exactly as it does in the C# and Python copies.
    static func roundToStep(_ value: Double, _ step: Double) -> Double {
        let rounded = (value / step + 0.5 + 1e-9).rounded(.down) * step
        return step < 1 ? (rounded * 1_000_000).rounded() / 1_000_000 : rounded.rounded()
    }

    /// At most one decimal, like .NET's "0.#".
    static func number(_ value: Double) -> String {
        let rounded = (value * 10).rounded() / 10
        if rounded == rounded.rounded(.towardZero) { return String(Int(rounded)) }
        return String(format: "%.1f", rounded)
    }

    private static func clamp(_ value: Double, _ rule: TuningSheet.Rule) -> Double {
        Swift.min(Swift.max(value, rule.min), rule.max)
    }

    private static func share(_ name: String, _ rule: TuningSheet.Rule, _ machine: MachineProfile, _ mode: String) -> TunedValue {
        let (basis, label): (Double, String) = switch rule.basis {
        case "usableGB": (machine.usableGB, "your usable \(number(machine.usableGB)) GB")
        case "usableMB": (machine.usableGB * 1024, "your usable \(number(machine.usableGB)) GB")
        case "ramGB": (machine.ramGB, "your \(number(machine.ramGB)) GB of memory")
        case "diskGB": (machine.diskGB, "your \(number(machine.diskGB)) GB disk")
        default: (machine.effectiveCores, "your \(number(machine.effectiveCores)) effective cores")
        }
        let factor = rule.factor?[mode] ?? 0
        let raw = basis * factor
        let value = roundToStep(clamp(raw, rule), rule.step ?? 1)
        let why = factor < 1
            ? "\(number(factor * 100))% of \(label)"
            : rule.basis == "effectiveCores"
                ? "\(number(factor)) × \(label)"
                : "\(number(factor)) \(rule.unit) for each GB of \(label)"
        return TunedValue(key: name, label: "", value: value, unit: rule.unit, why: why + clamped(raw, rule))
    }

    private static func heavyJobs(_ name: String, _ rule: TuningSheet.Rule, _ machine: MachineProfile, _ mode: String) -> TunedValue {
        let byMemory = (machine.usableGB / rule.gbPerJob).rounded(.down)
        let byCores = (machine.effectiveCores / rule.coresPerJob).rounded(.down)
        let add = rule.add?[mode] ?? 0
        let raw = Swift.min(byMemory, byCores) + add
        let why = "One per \(number(rule.gbPerJob)) GB of usable memory and \(number(rule.coresPerJob)) cores, whichever allows fewer"
            + adjusted(add)
        return TunedValue(key: name, label: "", value: clamp(raw, rule), unit: rule.unit, why: why + clamped(raw, rule))
    }

    private static func scanJobs(_ name: String, _ rule: TuningSheet.Rule, _ machine: MachineProfile, _ mode: String) -> TunedValue {
        let add = rule.add?[mode] ?? 0
        var raw = (machine.effectiveCores / rule.coresPerJob).rounded(.down) + add
        var why = "One per \(number(rule.coresPerJob)) effective cores" + adjusted(add)
        if machine.onBattery {
            raw += rule.batteryAdd
            why += ", fewer on battery"
        }
        return TunedValue(key: name, label: "", value: clamp(raw, rule), unit: rule.unit, why: why + clamped(raw, rule))
    }

    private static func refresh(_ name: String, _ rule: TuningSheet.Rule, _ machine: MachineProfile, _ mode: TuningMode) -> TunedValue {
        if let fast = rule.fast, fast.mode == mode.rawValue, machine.effectiveCores >= fast.minCores {
            return TunedValue(key: name, label: "", value: fast.seconds, unit: rule.unit,
                              why: "Faster in this mode on machines with \(number(fast.minCores)) or more effective cores")
        }
        return TunedValue(key: name, label: "", value: rule.seconds?[mode.rawValue] ?? 5, unit: rule.unit, why: modeReason(mode))
    }

    private static func adjusted(_ add: Double) -> String {
        if add > 0 { return ", plus \(number(add)) in this mode" }
        if add < 0 { return ", minus \(number(-add)) in this mode" }
        return ""
    }

    private static func clamped(_ raw: Double, _ rule: TuningSheet.Rule) -> String {
        let unit = rule.unit.isEmpty ? "" : " " + rule.unit
        if raw < rule.min { return ", raised to the \(number(rule.min))\(unit) minimum" }
        if raw > rule.max { return ", held at the \(number(rule.max))\(unit) maximum" }
        return ""
    }

    private static func modeReason(_ mode: TuningMode) -> String { "Set by \(mode.label) mode" }
}
