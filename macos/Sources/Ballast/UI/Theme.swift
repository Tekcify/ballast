import AppKit
import CoreText
import SwiftUI

enum Theme {
    static let panelWidth: CGFloat = 404
    /// Primary and quiet buttons share a height and corner, so side by side they
    /// read as one family.
    static let buttonHeight: CGFloat = 24
    static let buttonRadius: CGFloat = 6
    static let gutter: CGFloat = 16

    // MARK: Type

    private static let weightAxis = 0x77676874
    private static let family = "AspektaVariable-Regular"
    private static let hasAspekta = NSFont(name: family, size: 12) != nil

    /// Aspekta is a variable font, so weight comes from the wght axis rather than
    /// a synthesised bold. Falls back to the system face if the font is missing.
    static func font(_ size: CGFloat, _ weight: CGFloat, tabular: Bool = false) -> Font {
        guard hasAspekta else {
            return .system(size: size, weight: systemWeight(weight))
        }
        var attributes: [CFString: Any] = [
            kCTFontNameAttribute: family,
            kCTFontVariationAttribute: [weightAxis: weight],
        ]
        if tabular {
            attributes[kCTFontFeatureSettingsAttribute] = [[
                kCTFontOpenTypeFeatureTag: "tnum",
                kCTFontOpenTypeFeatureValue: 1,
            ]]
        }
        let descriptor = CTFontDescriptorCreateWithAttributes(attributes as CFDictionary)
        return Font(CTFontCreateWithFontDescriptor(descriptor, size, nil))
    }

    private static func systemWeight(_ weight: CGFloat) -> Font.Weight {
        switch weight {
        case ..<350: .light
        case ..<450: .regular
        case ..<550: .medium
        case ..<650: .semibold
        default: .bold
        }
    }

    static let display = font(32, 600, tabular: true)
    static let sectionTitle = font(11, 580)
    static let rowTitle = font(12.5, 520)
    static let body = font(11.5, 400)
    static let number = font(12, 520, tabular: true)
    static let caption = font(10.5, 480, tabular: true)

    /// Registers the copy bundled with the app so it does not depend on the
    /// font staying installed in the user's Fonts folder.
    static func registerBundledFont() {
        guard let url = Bundle.main.url(forResource: "AspektaVF", withExtension: "ttf") else { return }
        CTFontManagerRegisterFontsForURL(url as CFURL, .process, nil)
    }

    // MARK: Colour

    /// Data colours stay fixed so the legend means the same thing in either theme.
    static let appMemory = Color(red: 0.357, green: 0.424, blue: 0.839)
    static let wired = Color(red: 0.541, green: 0.565, blue: 0.608)
    static let compressed = Color(red: 0.831, green: 0.525, blue: 0.247)
    static let cached = Color(red: 0.420, green: 0.608, blue: 0.561)

    static let warning = Color(red: 0.776, green: 0.478, blue: 0.180)
    static let critical = Color(red: 0.741, green: 0.286, blue: 0.251)
    static let positive = Color(red: 0.325, green: 0.557, blue: 0.396)

    /// Status colours for small text. The fills above sit near 3:1 on the panel,
    /// too faint for a caption, so text takes a shade that clears 4.5:1 in each theme.
    static let warningText = adaptive(light: (0.561, 0.322, 0.031), dark: (0.941, 0.627, 0.314))
    static let criticalText = adaptive(light: (0.659, 0.212, 0.173), dark: (1.0, 0.561, 0.522))

    /// A tint as words on its own faint fill: darkened in light mode and lifted
    /// in dark mode, so blue, green, amber and red labels clear 4.5:1 on the
    /// panel. On the see-through panel over a pale desktop nothing coloured
    /// reaches that, so status lines put their colour in a glyph instead.
    static func readable(_ tint: Color) -> Color {
        let base = NSColor(tint)
        return Color(nsColor: NSColor(name: nil) { appearance in
            let dark = appearance.bestMatch(from: [.aqua, .darkAqua]) == .darkAqua
            return base.usingColorSpace(.sRGB)?.blended(withFraction: dark ? 0.4 : 0.3, of: dark ? .white : .black) ?? base
        })
    }

    private static func adaptive(light: (CGFloat, CGFloat, CGFloat), dark: (CGFloat, CGFloat, CGFloat)) -> Color {
        Color(nsColor: NSColor(name: nil) { appearance in
            let rgb = appearance.bestMatch(from: [.aqua, .darkAqua]) == .darkAqua ? dark : light
            return NSColor(srgbRed: rgb.0, green: rgb.1, blue: rgb.2, alpha: 1)
        })
    }

    static let track = Color.primary.opacity(0.09)
    static let hairline = Color.primary.opacity(0.08)
    static let fill = Color.primary.opacity(0.045)

    static func severityColor(_ severity: Advice.Severity) -> Color {
        switch severity {
        case .info: .secondary
        case .warning: warning
        case .critical: critical
        }
    }

    static func riskColor(_ risk: Risk) -> Color {
        switch risk {
        case .safe: positive
        case .review: appMemory
        case .caution: warning
        case .reportOnly: .secondary
        }
    }
}

// MARK: Shared pieces

struct SectionHeader<Trailing: View>: View {
    let title: String
    @ViewBuilder var trailing: Trailing

    var body: some View {
        HStack(alignment: .firstTextBaseline, spacing: 8) {
            Text(title.uppercased())
                .font(Theme.sectionTitle)
                .tracking(0.6)
                .foregroundStyle(.secondary)
            Spacer(minLength: 4)
            trailing
        }
    }
}

extension SectionHeader where Trailing == EmptyView {
    init(_ title: String) {
        self.title = title
        self.trailing = EmptyView()
    }
}

/// One thin bar showing how memory is actually divided, instead of several
/// large numbers spread across the panel.
struct MeterBar: View {
    struct Segment: Identifiable {
        let id = UUID()
        var color: Color
        var fraction: Double
    }

    var segments: [Segment]
    var height: CGFloat = 7

    var body: some View {
        GeometryReader { proxy in
            HStack(spacing: 1.5) {
                ForEach(segments) { segment in
                    Rectangle()
                        .fill(segment.color)
                        .frame(width: max(proxy.size.width * segment.fraction, 0))
                }
                Rectangle().fill(Color.clear)
            }
        }
        .frame(height: height)
        .background(Theme.track)
        .clipShape(RoundedRectangle(cornerRadius: height / 2, style: .continuous))
    }
}

/// Two columns rather than one row: at the panel's width four labelled values
/// on one line forces "Compressed" to wrap mid-word.
struct Legend: View {
    var items: [(color: Color, label: String, value: String)]

    private let columns = [
        GridItem(.flexible(), spacing: 10, alignment: .leading),
        GridItem(.flexible(), spacing: 10, alignment: .leading),
    ]

    var body: some View {
        LazyVGrid(columns: columns, alignment: .leading, spacing: 5) {
            ForEach(items.indices, id: \.self) { index in
                let item = items[index]
                HStack(spacing: 5) {
                    Circle().fill(item.color).frame(width: 6, height: 6)
                    Text(item.label).font(Theme.caption).foregroundStyle(.secondary)
                    Text(item.value).font(Theme.caption)
                    Spacer(minLength: 0)
                }
            }
        }
    }
}

/// Compact switch matching the panel's scale. The system switch is built for a
/// settings window and sits oversized next to this type.
struct Switch: View {
    @Binding var isOn: Bool
    var enabled: Bool = true

    var body: some View {
        Button { if enabled { isOn.toggle() } } label: {
            ZStack(alignment: isOn ? .trailing : .leading) {
                Capsule()
                    .fill(isOn ? Theme.appMemory : Theme.track)
                    .frame(width: 26, height: 15)
                Circle()
                    .fill(.white)
                    .overlay(Circle().strokeBorder(Color.black.opacity(0.08), lineWidth: 0.5))
                    .frame(width: 11, height: 11)
                    .padding(.horizontal, 2)
            }
            .opacity(enabled ? 1 : 0.4)
        }
        .buttonStyle(.plain)
        .disabled(!enabled)
    }
}

/// One label on the left, one control on the right, so switches and steppers
/// line up in the same column.
struct SettingRow<Control: View>: View {
    var label: String
    @ViewBuilder var control: Control

    var body: some View {
        HStack(spacing: 8) {
            Text(label).font(Theme.body).foregroundStyle(.secondary)
            Spacer(minLength: 4)
            control
        }
    }
}

/// A status colour in a small symbol. The panel is see-through, and over a light
/// desktop it turns mid-grey, where status colours drawn on words fall to about
/// 1.5:1. So the colour rides in this glyph and the words stay in a text colour.
struct StatusGlyph: View {
    var tint: Color
    var symbol = "exclamationmark.triangle.fill"
    var size: CGFloat = 9

    var body: some View {
        Image(systemName: symbol)
            .font(.system(size: size, weight: .semibold))
            .foregroundStyle(tint)
            .accessibilityHidden(true)
    }
}

/// A status line: the colour in a glyph, the words in the primary text colour.
/// Same pattern as `ForecastLine`.
struct FlaggedText: View {
    var text: String
    var tint: Color = Theme.warningText
    var symbol = "exclamationmark.triangle.fill"
    var font: Font = Theme.caption
    /// Wraps onto more lines; off for a row's one-line subtitle.
    var wraps = true

    var body: some View {
        HStack(alignment: .firstTextBaseline, spacing: 5) {
            StatusGlyph(tint: tint, symbol: symbol)
            Text(text)
                .font(font)
                .foregroundStyle(.primary)
                .lineLimit(wraps ? nil : 1)
                .fixedSize(horizontal: false, vertical: wraps)
        }
        .accessibilityElement(children: .combine)
    }
}

struct Hairline: View {
    var body: some View {
        Rectangle().fill(Theme.hairline).frame(height: 1)
    }
}

/// Quiet text button. Deliberately not a filled pill: the panel only has one
/// primary action at a time.
struct QuietButton: View {
    var title: String
    var tint: Color = .secondary
    var action: () -> Void
    @State private var hovering = false

    private var isNeutral: Bool { tint == .secondary }

    /// The tint in a shade that reads as words: darker in light mode, lifted in dark.
    private var label: Color {
        if isNeutral { return hovering ? .primary : .secondary }
        return Theme.readable(tint)
    }

    var body: some View {
        Button(action: action) {
            Text(title)
                .font(Theme.font(10.5, 560, tabular: true))
                .foregroundStyle(label)
                .padding(.horizontal, 8)
                .frame(height: Theme.buttonHeight)
                .background(
                    RoundedRectangle(cornerRadius: Theme.buttonRadius, style: .continuous)
                        .fill(isNeutral
                              ? (hovering ? Theme.fill.opacity(1.4) : Theme.fill)
                              : tint.opacity(hovering ? 0.32 : 0.22))
                )
        }
        .buttonStyle(.plain)
        .onHover { hovering = $0 }
    }
}

/// Two or three short options in one quiet track, for switching a view mode.
struct Segmented<Value: Hashable>: View {
    var options: [(value: Value, label: String)]
    @Binding var selection: Value

    var body: some View {
        HStack(spacing: 1) {
            ForEach(options.indices, id: \.self) { index in
                let option = options[index]
                let selected = option.value == selection
                Button { selection = option.value } label: {
                    Text(option.label)
                        .font(Theme.font(10.5, selected ? 560 : 460))
                        .foregroundStyle(selected ? .primary : .secondary)
                        .padding(.horizontal, 8)
                        .padding(.vertical, 3)
                        .background(
                            RoundedRectangle(cornerRadius: 4.5, style: .continuous)
                                .fill(selected ? Color(nsColor: .controlBackgroundColor) : .clear)
                                .shadow(color: .black.opacity(selected ? 0.08 : 0), radius: 0.5, y: 0.5)
                        )
                }
                .buttonStyle(.plain)
                .accessibilityAddTraits(selected ? .isSelected : [])
            }
        }
        .padding(1.5)
        .background(RoundedRectangle(cornerRadius: 6, style: .continuous).fill(Theme.fill))
    }
}

/// Small labelled stepper. Built here rather than using a native control so the
/// label, value and buttons sit on one aligned row at the panel's width.
struct ValueStepper: View {
    /// Matches the settings window's row titles instead of the popover's quieter labels.
    var emphasized = false
    var label: String
    @Binding var value: Double
    var range: ClosedRange<Double>
    var step: Double
    var format: (Double) -> String

    var body: some View {
        HStack(spacing: 8) {
            Text(label)
                .font(emphasized ? Theme.font(12.5, 500) : Theme.body)
                .foregroundStyle(emphasized ? .primary : .secondary)
            Spacer(minLength: 4)
            Text(format(value)).font(Theme.number)
            HStack(spacing: 2) {
                stepButton("minus") { value = max(range.lowerBound, value - step) }
                stepButton("plus") { value = min(range.upperBound, value + step) }
            }
        }
    }

    private func stepButton(_ symbol: String, action: @escaping () -> Void) -> some View {
        Button(action: action) {
            Image(systemName: symbol)
                .font(.system(size: 8, weight: .bold))
                .foregroundStyle(.secondary)
                .frame(width: 18, height: 16)
                .background(
                    RoundedRectangle(cornerRadius: 4, style: .continuous).fill(Theme.fill)
                )
        }
        .buttonStyle(.plain)
    }
}

struct PrimaryButton: View {
    var title: String
    var tint: Color = Theme.appMemory
    var enabled: Bool = true
    var action: () -> Void
    @State private var hovering = false

    var body: some View {
        Button(action: action) {
            Text(title)
                .font(Theme.font(11.5, 560))
                .foregroundStyle(enabled ? Color.white : Color.secondary)
                .padding(.horizontal, 12)
                .frame(height: Theme.buttonHeight)
                .background(
                    RoundedRectangle(cornerRadius: Theme.buttonRadius, style: .continuous)
                        .fill(enabled ? tint.opacity(hovering ? 1 : 0.9) : Theme.track)
                )
        }
        .buttonStyle(.plain)
        .disabled(!enabled)
        .onHover { hovering = $0 && enabled }
    }
}

/// Icons by bundle path, loaded once. Looking an icon up hits the disk, and rows
/// redraw on every sample and as they scroll into view; uncached, the Memory
/// pane stalled for a third of a second when its app list came into view.
@MainActor
enum AppIconCache {
    private static let cache: NSCache<NSString, NSImage> = {
        let cache = NSCache<NSString, NSImage>()
        cache.countLimit = 300
        return cache
    }()
    /// Paths with no app behind them, so a missing one isn't checked on every draw.
    private static var missing: Set<String> = []

    static func icon(for path: String) -> NSImage? {
        if let icon = cache.object(forKey: path as NSString) { return icon }
        if missing.contains(path) { return nil }
        guard FileManager.default.fileExists(atPath: path) else {
            missing.insert(path)
            return nil
        }
        let icon = NSWorkspace.shared.icon(forFile: path)
        cache.setObject(icon, forKey: path as NSString)
        return icon
    }
}

struct AppIcon: View {
    var bundlePath: String?
    var size: CGFloat = 16

    var body: some View {
        if let bundlePath, let icon = AppIconCache.icon(for: bundlePath) {
            Image(nsImage: icon)
                .resizable()
                .frame(width: size, height: size)
        } else {
            RoundedRectangle(cornerRadius: 3.5, style: .continuous)
                .fill(Theme.track)
                .frame(width: size, height: size)
                .overlay(
                    Image(systemName: "terminal")
                        .font(.system(size: size * 0.55, weight: .medium))
                        .foregroundStyle(.secondary)
                )
        }
    }
}


/// ImageRenderer does not draw the contents of a ScrollView, so the offscreen
/// layout previews ask the panes to lay their lists out in full instead.
private struct StaticRenderKey: EnvironmentKey {
    static let defaultValue = false
}

/// What the panel is drawn on, so a sticky header can hide the rows scrolling
/// under it: black in the island, the window colour in the heads-up card.
private struct PanelFillKey: EnvironmentKey {
    static let defaultValue = AnyShapeStyle(Color(nsColor: .windowBackgroundColor))
}

extension EnvironmentValues {
    var panelFill: AnyShapeStyle {
        get { self[PanelFillKey.self] }
        set { self[PanelFillKey.self] = newValue }
    }

    var staticRender: Bool {
        get { self[StaticRenderKey.self] }
        set { self[StaticRenderKey.self] = newValue }
    }
}

/// Scrolls normally in the app, lays out in full when rendering a preview.
struct ListContainer<Content: View>: View {
    var maxHeight: CGFloat
    @ViewBuilder var content: Content
    @Environment(\.staticRender) private var staticRender

    var body: some View {
        if staticRender {
            VStack(spacing: 0) { content }
        } else {
            ScrollView {
                VStack(spacing: 0) { content }
            }
            .frame(maxHeight: maxHeight)
            .scrollIndicators(.automatic)
        }
    }
}


// MARK: Grouped list pieces

extension View {
    /// A rounded surface that rows sit in, separated by hairlines, like a group in System Settings.
    func card(radius: CGFloat = 10) -> some View {
        background(RoundedRectangle(cornerRadius: radius, style: .continuous).fill(Theme.fill))
            .clipShape(RoundedRectangle(cornerRadius: radius, style: .continuous))
            .overlay(RoundedRectangle(cornerRadius: radius, style: .continuous).strokeBorder(Theme.hairline, lineWidth: 0.5))
    }
}

/// Space between sections. Replaces the full-width rules, which made every pane read as one long list.
struct SectionGap: View {
    static let height: CGFloat = 20
    var body: some View { Color.clear.frame(height: Self.height) }
}

/// A coloured rounded square holding a symbol, used to mark a category or a row.
struct IconSquare: View {
    var symbol: String
    var color: Color
    var size: CGFloat = 22

    var body: some View {
        RoundedRectangle(cornerRadius: size * 0.28, style: .continuous)
            .fill(color)
            .frame(width: size, height: size)
            .overlay(
                Image(systemName: symbol)
                    .font(.system(size: size * 0.5, weight: .semibold))
                    .foregroundStyle(.white)
            )
            .accessibilityHidden(true)
    }
}

struct StatCard: View {
    var label: String
    var value: String
    var note: String
    var tint: Color?
    /// Wide and short, for a row that scrolls sideways: value and note share a line.
    var wide = false

    static let wideWidth: CGFloat = 112

    var body: some View {
        if wide { wideBody } else { tallBody }
    }

    /// The label, with a warning glyph beside it when the card is tinted. A tinted
    /// value or note fell to 1.5:1 on the see-through panel, so the colour moved here.
    private var labelRow: some View {
        HStack(spacing: 4) {
            Text(label.uppercased())
                .font(Theme.font(9.5, 580)).tracking(0.5).foregroundStyle(.secondary)
            if let tint { StatusGlyph(tint: tint, size: 8) }
        }
    }

    private var wideBody: some View {
        VStack(alignment: .leading, spacing: 2) {
            labelRow
            HStack(alignment: .firstTextBaseline, spacing: 6) {
                Text(value)
                    .font(Theme.font(16, 600, tabular: true)).foregroundStyle(.primary)
                    .lineLimit(1).fixedSize()
                Text(note).font(Theme.caption).foregroundStyle(tint == nil ? .secondary : .primary).lineLimit(1)
                    .truncationMode(.tail)
            }
        }
        .frame(width: Self.wideWidth, alignment: .leading)
        .padding(.horizontal, 10)
        .padding(.vertical, 7)
        .card()
        .accessibilityElement(children: .combine)
    }

    private var tallBody: some View {
        VStack(alignment: .leading, spacing: 3) {
            labelRow
            Text(value)
                .font(Theme.font(19, 600, tabular: true)).foregroundStyle(.primary)
                .lineLimit(1).minimumScaleFactor(0.7)
            Text(note).font(Theme.caption).foregroundStyle(tint == nil ? .secondary : .primary).lineLimit(1)
        }
        .frame(maxWidth: .infinity, alignment: .leading)
        .padding(.horizontal, 10)
        .padding(.vertical, 9)
        .card()
        .accessibilityElement(children: .combine)
    }
}
