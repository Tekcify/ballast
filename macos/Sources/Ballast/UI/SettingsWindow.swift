import AppKit
import SwiftUI

enum SettingsSection: String, CaseIterable, Identifiable {
    case general = "General"
    case headsUp = "Heads-up"
    case alerts = "Alerts"
    case storage = "Storage"
    case checkup = "Checkup"
    case advanced = "Advanced"
    case about = "About"

    var id: String { rawValue }

    var symbol: String {
        switch self {
        case .general: "gearshape"
        case .headsUp: "capsule.portrait"
        case .alerts: "bell"
        case .storage: "internaldrive"
        case .checkup: "checklist"
        case .advanced: "slider.horizontal.3"
        case .about: "info.circle"
        }
    }
}

/// The full settings, in a window of its own. The popover keeps the handful of
/// switches you reach for often.
@MainActor
final class SettingsWindowController {
    static let shared = SettingsWindowController()

    private var window: NSWindow?
    private let selection = SettingsSelection()

    func show(monitor: Monitor, section: SettingsSection? = nil) {
        // The island only collapses on clicks outside Ballast, and this window
        // is Ballast's own, so shrink it back to the pill before opening.
        (monitor.headsUp as? IslandController)?.collapsePanel()
        if let section { selection.section = section }
        let window = window ?? Self.makeWindow(
            rootView: SettingsWindowView(monitor: monitor, selection: selection)
        )
        self.window = window
        if !window.isVisible { window.center() }
        NSApp.activate()
        window.makeKeyAndOrderFront(nil)
    }

    /// Shared with the render diagnostic, so previews get the real title bar
    /// and the safe area it adds above the content.
    static func makeWindow(rootView: some View) -> NSWindow {
        let window = NSWindow(
            contentRect: NSRect(x: 0, y: 0, width: 760, height: 560),
            styleMask: [.titled, .closable, .miniaturizable, .fullSizeContentView],
            backing: .buffered,
            defer: false
        )
        window.title = "Ballast Settings"
        window.titleVisibility = .hidden
        window.titlebarAppearsTransparent = true
        window.isReleasedWhenClosed = false
        window.contentView = NSHostingView(rootView: rootView)
        return window
    }
}

@MainActor
@Observable
final class SettingsSelection {
    var section: SettingsSection = .general
}

struct SettingsWindowView: View {
    var monitor: Monitor
    var selection: SettingsSelection
    @Environment(\.staticRender) private var staticRender

    var body: some View {
        HStack(alignment: .top, spacing: 0) {
            sidebar
            Rectangle().fill(Theme.hairline).frame(width: 1).ignoresSafeArea()
            if staticRender {
                page
            } else {
                ScrollView { page }
                    .scrollBounceBehavior(.basedOnSize)
            }
        }
        .frame(width: 760)
        .frame(minHeight: 560, maxHeight: staticRender ? nil : 560)
        .background(Color(nsColor: .windowBackgroundColor))
    }

    private var page: some View {
        VStack(alignment: .leading, spacing: 18) {
            Text(selection.section.rawValue)
                .font(Theme.font(20, 620))
            detail
        }
        .padding(.horizontal, 20)
        .padding(.top, 8)
        .padding(.bottom, 20)
        .frame(maxWidth: .infinity, alignment: .leading)
    }

    private var sidebar: some View {
        VStack(alignment: .leading, spacing: 2) {
            HStack(spacing: 8) {
                Image(systemName: "memorychip")
                    .font(.system(size: 13, weight: .semibold))
                    .foregroundStyle(Theme.appMemory)
                Text("Ballast").font(Theme.font(14, 620))
            }
            .padding(.horizontal, 10)
            .padding(.bottom, 12)

            ForEach(SettingsSection.allCases) { section in
                SidebarRow(section: section, selected: selection.section == section) {
                    selection.section = section
                }
            }
            Spacer()
        }
        .padding(.horizontal, 10)
        .padding(.top, 8)
        .frame(width: 190)
        .frame(maxHeight: .infinity, alignment: .top)
        .background(Theme.fill)
    }

    @ViewBuilder
    private var detail: some View {
        switch selection.section {
        case .general: GeneralSettings(monitor: monitor)
        case .headsUp: HeadsUpSettings(monitor: monitor)
        case .alerts: AlertSettings(monitor: monitor)
        case .storage: StorageSettings(monitor: monitor)
        case .checkup: CheckupSettings(monitor: monitor)
        case .advanced: AdvancedSettings(monitor: monitor)
        case .about: AboutSettings(monitor: monitor)
        }
    }
}

private struct SidebarRow: View {
    var section: SettingsSection
    var selected: Bool
    var action: () -> Void
    @State private var hovering = false

    var body: some View {
        Button(action: action) {
            HStack(spacing: 9) {
                Image(systemName: section.symbol)
                    .font(.system(size: 12, weight: .medium))
                    .frame(width: 16)
                    .foregroundStyle(selected ? Theme.appMemory : .secondary)
                Text(section.rawValue)
                    .font(Theme.font(12.5, selected ? 580 : 480))
                    .foregroundStyle(selected ? .primary : .secondary)
                Spacer(minLength: 0)
            }
            .padding(.horizontal, 10)
            .padding(.vertical, 6)
            .background(
                RoundedRectangle(cornerRadius: 6, style: .continuous)
                    .fill(selected ? Theme.appMemory.opacity(0.14) : (hovering ? Theme.fill : .clear))
            )
            .contentShape(Rectangle())
        }
        .buttonStyle(.plain)
        .onHover { hovering = $0 }
        .accessibilityAddTraits(selected ? .isSelected : [])
    }
}

// MARK: Building blocks

/// One quiet group of rows, the way System Settings lays them out.
struct SettingsGroup<Content: View>: View {
    var title: String?
    var footer: String?
    @ViewBuilder var content: Content

    var body: some View {
        VStack(alignment: .leading, spacing: 7) {
            if let title {
                Text(title)
                    .font(Theme.font(11.5, 580))
                    .foregroundStyle(.secondary)
                    .padding(.leading, 2)
            }
            VStack(alignment: .leading, spacing: 11) { content }
                .padding(.horizontal, 14)
                .padding(.vertical, 12)
                .background(RoundedRectangle(cornerRadius: 10, style: .continuous).fill(Theme.fill))
            if let footer {
                Text(footer)
                    .font(Theme.font(10.5, 440))
                    .foregroundStyle(.tertiary)
                    .fixedSize(horizontal: false, vertical: true)
                    .padding(.horizontal, 2)
            }
        }
    }
}

struct SettingsToggle: View {
    var title: String
    var detail: String?
    @Binding var isOn: Bool

    var body: some View {
        HStack(alignment: .center, spacing: 10) {
            VStack(alignment: .leading, spacing: 2) {
                Text(title).font(Theme.font(12.5, 500))
                if let detail {
                    Text(detail)
                        .font(Theme.caption)
                        .foregroundStyle(.secondary)
                        .fixedSize(horizontal: false, vertical: true)
                }
            }
            Spacer(minLength: 8)
            Switch(isOn: $isOn)
        }
    }
}

struct SettingsSlider: View {
    var title: String
    @Binding var value: Double
    var range: ClosedRange<Double>
    var step: Double = 1
    var unit: String = "pt"
    var enabled: Bool = true
    @Environment(\.staticRender) private var staticRender

    var body: some View {
        HStack(spacing: 12) {
            Text(title).font(Theme.font(12.5, 500))
                .frame(width: 110, alignment: .leading)
            if staticRender {
                renderedSlider
            } else {
                Slider(
                    value: Binding(get: { shown }, set: { value = ($0 / step).rounded() * step }),
                    in: range
                )
                .tint(Theme.appMemory)
                .controlSize(.small)
            }
            Text("\(Int(shown.rounded())) \(unit)")
                .font(Theme.number)
                .frame(width: 52, alignment: .trailing)
        }
        .opacity(enabled ? 1 : 0.4)
        .disabled(!enabled)
    }

    /// A stored value outside the range shows, and acts, as the nearest end.
    private var shown: Double { min(max(value, range.lowerBound), range.upperBound) }

    /// Offscreen renders draw a stand-in, since the AppKit slider only draws once
    /// it is in a visible window.
    private var renderedSlider: some View {
        GeometryReader { proxy in
            let fraction = (shown - range.lowerBound) / (range.upperBound - range.lowerBound)
            ZStack(alignment: .leading) {
                Capsule().fill(Theme.track).frame(height: 4)
                Capsule().fill(Theme.appMemory).frame(width: proxy.size.width * fraction, height: 4)
                Circle()
                    .fill(Color.white)
                    .shadow(color: .black.opacity(0.2), radius: 1, y: 0.5)
                    .frame(width: 14, height: 14)
                    .offset(x: proxy.size.width * fraction - 7)
            }
            .frame(maxHeight: .infinity)
        }
        .frame(height: 16)
    }
}

struct SettingsDivider: View {
    var body: some View { Hairline().padding(.horizontal, -14) }
}

// MARK: Sections

private struct GeneralSettings: View {
    var monitor: Monitor

    private var prefs: Preferences { monitor.prefs }
    private var loginStatus: LoginItem.Status { monitor.loginStatus }

    var body: some View {
        VStack(alignment: .leading, spacing: 18) {
            SettingsGroup(title: "Startup") {
                SettingsToggle(
                    title: "Start Ballast at login",
                    detail: loginDetail,
                    isOn: Binding(
                        get: { loginStatus != .off },
                        set: { monitor.setStartAtLogin($0) }
                    )
                )
                if loginStatus == .needsApproval {
                    SettingsDivider()
                    HStack {
                        Text("macOS wants your OK before Ballast can launch on its own.")
                            .font(Theme.caption)
                            .foregroundStyle(Theme.warning)
                        Spacer(minLength: 8)
                        QuietButton(title: "Open Login Items", tint: Theme.appMemory) {
                            LoginItem.openSystemSettings()
                        }
                    }
                }
            }

            SettingsGroup(title: "Updates") {
                UpdateRow(updater: monitor.updater)
                SettingsDivider()
                SettingsToggle(
                    title: "Check for updates automatically",
                    detail: "Ballast looks once at launch and every few hours, and asks before installing.",
                    isOn: Binding(get: { prefs.checkForUpdates }, set: { monitor.updater.setAutomatic($0) })
                )
            }

            SettingsGroup(title: "Menu bar") {
                HStack(spacing: 8) {
                    VStack(alignment: .leading, spacing: 2) {
                        Text("Next to the icon").font(Theme.font(12.5, 500))
                        Text("The graph draws the last 14 readings, newest on the right.")
                            .font(Theme.caption)
                            .foregroundStyle(.secondary)
                            .fixedSize(horizontal: false, vertical: true)
                    }
                    Spacer(minLength: 8)
                    Segmented(
                        options: Preferences.MenuBarStyle.allCases.map { ($0, $0.label) },
                        selection: Binding(get: { prefs.menuBarStyle }, set: { prefs.menuBarStyle = $0 })
                    )
                }
                SettingsDivider()
                ValueStepper(
                    emphasized: true,
                    label: "Refresh memory every",
                    value: Binding(get: { prefs.refreshSeconds }, set: { prefs.refreshSeconds = $0 }),
                    range: 2...60, step: 1, format: { "\(Int($0)) s" }
                )
            }

            SettingsGroup(title: "Notifications", footer: "Delivering through \(monitor.alerter.describePath()).") {
                SettingsToggle(
                    title: "Send banners",
                    detail: "For leaks, low disk and swap. Memory pressure goes to the heads-up instead.",
                    isOn: Binding(get: { prefs.notificationsEnabled }, set: { prefs.notificationsEnabled = $0 })
                )
            }
        }
        .onAppear { monitor.refreshLoginStatus() }
        .onReceive(NotificationCenter.default.publisher(for: NSApplication.didBecomeActiveNotification)) { _ in
            monitor.refreshLoginStatus()
        }
    }

    private var loginDetail: String {
        switch loginStatus {
        case .enabled: "On. Ballast starts watching as soon as you log in."
        case .needsApproval: "Waiting on your OK in System Settings."
        case .off: "Off. You'll have to open Ballast yourself after a restart."
        }
    }
}

private struct HeadsUpSettings: View {
    var monitor: Monitor

    private var prefs: Preferences { monitor.prefs }

    /// Every heads-up option goes through here so the live surface picks the
    /// change up straight away.
    private func bind<T>(_ keyPath: ReferenceWritableKeyPath<Preferences, T>) -> Binding<T> {
        Binding(
            get: { prefs[keyPath: keyPath] },
            set: {
                prefs[keyPath: keyPath] = $0
                monitor.applyHeadsUpSettings()
            }
        )
    }

    var body: some View {
        VStack(alignment: .leading, spacing: 18) {
            SettingsGroup {
                SettingsToggle(
                    title: "Pop up when memory gets cooked",
                    detail: "Shows up when pressure holds for a couple of samples, or right away when it's critical.",
                    isOn: bind(\.headsUpEnabled)
                )
            }

            VStack(alignment: .leading, spacing: 7) {
                Text("Look")
                    .font(Theme.font(11.5, 580))
                    .foregroundStyle(.secondary)
                    .padding(.leading, 2)
                HStack(spacing: 12) {
                    LookTile(style: .island, selected: prefs.headsUpStyle == .island) {
                        bind(\.headsUpStyle).wrappedValue = .island
                    }
                    LookTile(style: .card, selected: prefs.headsUpStyle == .card) {
                        bind(\.headsUpStyle).wrappedValue = .card
                    }
                }
            }

            if prefs.headsUpStyle == .island {
                IslandPreview(prefs: prefs, notch: detectedNotch?.size)

                SettingsGroup(title: "Shape", footer: notchFooter) {
                    SettingsToggle(
                        title: "Match my notch",
                        detail: "Sizes the middle of the island to your notch. The readouts sit either side of it.",
                        isOn: bind(\.islandMatchNotch)
                    )
                    SettingsDivider()
                    SettingsSlider(title: "Width", value: bind(\.islandWidth),
                                   range: IslandLayout.widthRange(notch: detectedNotch?.size),
                                   enabled: !prefs.islandMatchNotch)
                    SettingsSlider(title: "Height", value: bind(\.islandHeight),
                                   range: IslandLayout.heightRange(notch: detectedNotch?.size),
                                   enabled: !prefs.islandMatchNotch)
                    SettingsDivider()
                    SettingsSlider(title: "Readout space", value: bind(\.islandReadoutPadding),
                                   range: IslandLayout.readoutPaddingRange)
                    SettingsSlider(title: "Corner radius", value: bind(\.islandCornerRadius), range: 0...24)
                }

                SettingsGroup(title: "Where") {
                    HStack {
                        Text("Show on").font(Theme.font(12.5, 500))
                        Spacer(minLength: 8)
                        Segmented(
                            options: Preferences.IslandScreen.allCases.map { ($0, $0.label) },
                            selection: bind(\.islandScreen)
                        )
                    }
                }

                SettingsGroup(title: "Behaviour") {
                    SettingsToggle(title: "Expand when I hover", isOn: bind(\.islandExpandOnHover))
                    SettingsDivider()
                    SettingsToggle(
                        title: "Pop open on its own",
                        detail: "Expands for a few seconds when memory first gets cooked.",
                        isOn: bind(\.islandAutoExpand)
                    )
                    SettingsDivider()
                    SettingsToggle(
                        title: "Live activities",
                        detail: "Shows scan and cleanup progress around the notch.",
                        isOn: bind(\.islandLiveActivities)
                    )
                    SettingsDivider()
                    SettingsToggle(
                        title: "Live readout",
                        detail: "Cycles memory, CPU and free disk by the notch while things are chill.",
                        isOn: bind(\.islandAlwaysOn)
                    )
                    SettingsDivider()
                    SettingsToggle(title: "Haptic tap on the trackpad", isOn: bind(\.islandHaptics))
                }
            } else {
                SettingsGroup(footer: "The card floats under the Ballast icon and never steals focus from what you're typing.") {
                    HStack {
                        Text("Card")
                            .font(Theme.font(12.5, 500))
                        Spacer()
                    }
                }
            }

            HStack(spacing: 8) {
                PrimaryButton(title: "Preview on screen") { monitor.previewHeadsUp() }
                QuietButton(title: "Reset look") {
                    prefs.resetHeadsUpLook()
                    monitor.applyHeadsUpSettings()
                }
                Spacer()
            }
        }
    }

    private var detectedNotch: (size: CGSize, name: String)? {
        for screen in NSScreen.screens {
            if let size = IslandLayout.notchSize(
                screenWidth: screen.frame.width,
                safeTop: screen.safeAreaInsets.top,
                leftWidth: screen.auxiliaryTopLeftArea?.width,
                rightWidth: screen.auxiliaryTopRightArea?.width
            ) {
                return (size, screen.localizedName)
            }
        }
        return nil
    }

    private var notchFooter: String {
        guard let notch = detectedNotch else {
            let core = IslandLayout.fallbackCore
            return "No notch on your displays, so matching uses \(Int(core.width)) × \(Int(core.height)) pt."
        }
        return "Found a \(Int(notch.size.width)) × \(Int(notch.size.height)) pt notch on \(notch.name). The island never goes smaller than it, so the readouts stay visible."
    }
}

/// Picks between the island and the card, each drawn as a small picture.
private struct LookTile: View {
    var style: Preferences.HeadsUpStyle
    var selected: Bool
    var action: () -> Void
    @State private var hovering = false

    var body: some View {
        Button(action: action) {
            VStack(alignment: .leading, spacing: 9) {
                ZStack(alignment: style == .island ? .top : .topTrailing) {
                    RoundedRectangle(cornerRadius: 7, style: .continuous)
                        .fill(Color(white: 0.16))
                    Rectangle()
                        .fill(Color.white.opacity(0.08))
                        .frame(height: 9)
                        .frame(maxHeight: .infinity, alignment: .top)
                        .clipShape(UnevenRoundedRectangle(topLeadingRadius: 7, topTrailingRadius: 7))
                    if style == .island {
                        IslandShape(shoulder: 3, radius: 7)
                            .fill(Color.black)
                            .frame(width: 92, height: 15)
                            .overlay(alignment: .leading) {
                                Image(systemName: "flame.fill")
                                    .font(.system(size: 6.5))
                                    .foregroundStyle(Theme.warning)
                                    .padding(.leading, 10)
                            }
                            .overlay(alignment: .trailing) {
                                Text("82%")
                                    .font(Theme.font(6.5, 600))
                                    .foregroundStyle(Theme.warning)
                                    .padding(.trailing, 9)
                            }
                    } else {
                        RoundedRectangle(cornerRadius: 5, style: .continuous)
                            .fill(Color(white: 0.92))
                            .frame(width: 76, height: 42)
                            .overlay(alignment: .topLeading) {
                                VStack(alignment: .leading, spacing: 4) {
                                    Capsule().fill(Theme.warning).frame(width: 40, height: 3.5)
                                    Capsule().fill(Color.black.opacity(0.2)).frame(width: 58, height: 3)
                                    Capsule().fill(Color.black.opacity(0.2)).frame(width: 46, height: 3)
                                }
                                .padding(7)
                            }
                            .padding(.top, 13)
                            .padding(.trailing, 12)
                    }
                }
                .frame(height: 74)

                VStack(alignment: .leading, spacing: 2) {
                    Text(style.label).font(Theme.font(12.5, 580))
                    Text(style == .island ? "Grows out of the notch, live activity style" : "Floats under the menu bar icon")
                        .font(Theme.caption)
                        .foregroundStyle(.secondary)
                }
            }
            .padding(10)
            .background(
                RoundedRectangle(cornerRadius: 10, style: .continuous)
                    .fill(selected ? Theme.appMemory.opacity(0.1) : (hovering ? Color.primary.opacity(0.07) : Theme.fill))
            )
            .overlay(
                RoundedRectangle(cornerRadius: 10, style: .continuous)
                    .strokeBorder(selected ? Theme.appMemory : .clear, lineWidth: 1.5)
            )
            .contentShape(Rectangle())
        }
        .buttonStyle(.plain)
        .onHover { hovering = $0 }
        .accessibilityLabel("\(style.label) look")
        .accessibilityAddTraits(selected ? .isSelected : [])
    }
}

/// The resting island at real size, redrawn as the shape options change.
struct IslandPreview: View {
    var prefs: Preferences
    var notch: CGSize?

    private var core: CGSize {
        IslandLayout.core(
            notch: notch,
            matchNotch: prefs.islandMatchNotch,
            custom: CGSize(width: prefs.islandWidth, height: prefs.islandHeight)
        )
    }

    var body: some View {
        ZStack(alignment: .top) {
            RoundedRectangle(cornerRadius: 10, style: .continuous)
                .fill(Color(white: 0.14))
            Rectangle()
                .fill(Color.white.opacity(0.07))
                .frame(height: core.height)
                .frame(maxHeight: .infinity, alignment: .top)
                .clipShape(UnevenRoundedRectangle(topLeadingRadius: 10, topTrailingRadius: 10))
            IslandWings(middle: core.width, padding: prefs.islandReadoutPadding) {
                Image(systemName: "flame.fill")
                    .font(.system(size: 12, weight: .semibold))
                Text("82%")
                    .font(Theme.font(12, 600, tabular: true))
                    .fixedSize()
            }
            .foregroundStyle(Theme.warning)
            .frame(height: core.height)
            .background(IslandShape(shoulder: IslandLayout.shoulder, radius: prefs.islandCornerRadius).fill(Color.black))
            .animation(.easeOut(duration: 0.15), value: prefs.islandCornerRadius)
            .animation(.easeOut(duration: 0.15), value: core)
            .animation(.easeOut(duration: 0.15), value: prefs.islandReadoutPadding)
        }
        .frame(height: max(core.height + 46, 90))
        .accessibilityLabel("Preview of the island, \(Int(core.height)) points tall")
    }
}

private struct AlertSettings: View {
    var monitor: Monitor

    private var prefs: Preferences { monitor.prefs }

    var body: some View {
        VStack(alignment: .leading, spacing: 18) {
            SettingsGroup(title: "When to speak up") {
                VStack(spacing: 10) {
                    ValueStepper(
                        emphasized: true,
                        label: "Warn when one app passes",
                        value: Binding(get: { prefs.perAppThresholdGB }, set: { prefs.perAppThresholdGB = $0 }),
                        range: 1...20, step: 1, format: { "\(Int($0)) GB" }
                    )
                    ValueStepper(
                        emphasized: true,
                        label: "Warn when swap passes",
                        value: Binding(get: { prefs.swapThresholdGB }, set: { prefs.swapThresholdGB = $0 }),
                        range: 1...32, step: 1, format: { "\(Int($0)) GB" }
                    )
                    ValueStepper(
                        emphasized: true,
                        label: "Call it a leak above",
                        value: Binding(get: { prefs.growthMBPerMinute }, set: { prefs.growthMBPerMinute = $0 }),
                        range: 20...1000, step: 20, format: { "\(Int($0)) MB/min" }
                    )
                    ValueStepper(
                        emphasized: true,
                        label: "Warn when free disk drops under",
                        value: Binding(get: { prefs.lowDiskGB }, set: { prefs.lowDiskGB = $0 }),
                        range: 5...200, step: 5, format: { "\(Int($0)) GB" }
                    )
                    ValueStepper(
                        emphasized: true,
                        label: "Treat an app as idle after",
                        value: Binding(get: { prefs.idleMinutes }, set: { prefs.idleMinutes = $0 }),
                        range: 5...180, step: 5, format: { "\(Int($0)) min" }
                    )
                }
            }

            SettingsGroup(title: "Never suggest") {
                if prefs.ignoredApps.isEmpty {
                    Text("Right-click an app in the Memory tab and pick Never suggest quitting it. Ballast still lists it, it just stops telling you to quit it.")
                        .font(Theme.body)
                        .foregroundStyle(.secondary)
                        .fixedSize(horizontal: false, vertical: true)
                } else {
                    VStack(spacing: 0) {
                        ForEach(Array(prefs.ignoredApps.enumerated()), id: \.element) { index, name in
                            if index > 0 { SettingsDivider() }
                            HStack(spacing: 8) {
                                AppIcon(bundlePath: monitor.groups.first { $0.name == name }?.bundlePath)
                                Text(name).font(Theme.font(12.5, 500))
                                Spacer(minLength: 8)
                                QuietButton(title: "Remove") { monitor.setIgnored(name, false) }
                            }
                            .padding(.vertical, 6)
                        }
                    }
                }
            }

            SettingsGroup(title: "Repeats", footer: "The heads-up stays quiet for 15 minutes after you dismiss it, unless things get worse.") {
                ValueStepper(
                    emphasized: true,
                    label: "Repeat the same banner at most every",
                    value: Binding(get: { prefs.cooldownMinutes }, set: { prefs.cooldownMinutes = $0 }),
                    range: 5...180, step: 5, format: { "\(Int($0)) min" }
                )
            }
        }
    }
}

private struct StorageSettings: View {
    var monitor: Monitor

    private var prefs: Preferences { monitor.prefs }

    var body: some View {
        VStack(alignment: .leading, spacing: 18) {
            SettingsGroup(title: "Scanning", footer: monitor.lastScanAt.map { "Last scan \(Fmt.duration(Date().timeIntervalSince($0))) ago." }) {
                SettingsToggle(
                    title: "Measure storage in the background",
                    detail: "Never in the first five minutes after launch.",
                    isOn: Binding(get: { prefs.autoScanEnabled }, set: { prefs.autoScanEnabled = $0 })
                )
                SettingsDivider()
                ValueStepper(
                    emphasized: true,
                    label: "Measure every",
                    value: Binding(get: { prefs.autoScanHours }, set: { prefs.autoScanHours = $0 }),
                    range: 6...168, step: 6, format: { "\(Int($0)) h" }
                )
                SettingsDivider()
                SettingsToggle(
                    title: "Also measure node_modules",
                    detail: "Slow. Smart pick only takes them from projects you haven't worked on lately.",
                    isOn: Binding(get: { prefs.includeDependencyFolders }, set: { prefs.includeDependencyFolders = $0 })
                )
                SettingsDivider()
                ValueStepper(
                    emphasized: true,
                    label: "A project counts as active for",
                    value: Binding(get: { prefs.activeProjectDays }, set: { prefs.activeProjectDays = $0 }),
                    range: 1...60, step: 1, format: { "\(Int($0)) day\(Int($0) == 1 ? "" : "s")" }
                )
            }

            SettingsGroup(title: "List") {
                HStack {
                    Text("Show results").font(Theme.font(12.5, 500))
                    Spacer(minLength: 8)
                    Segmented(
                        options: [(true, "Biggest first"), (false, "By type")],
                        selection: Binding(get: { prefs.rankStorageBySize }, set: { prefs.rankStorageBySize = $0 })
                    )
                }
            }

            HStack(spacing: 8) {
                PrimaryButton(title: monitor.isScanning ? "Scanning…" : "Scan now", enabled: !monitor.isScanning && !monitor.isCleaning) {
                    monitor.scan()
                }
                QuietButton(title: "Open storage manager") { monitor.showStorageWindow() }
                QuietButton(title: "Cleanup log") { monitor.revealInFinder(Cleaner.logURL.path) }
                Spacer()
            }
        }
    }
}

/// What tuning would set on this Mac, and why. A preview: the limits on the
/// other pages stay in charge until tuning is switched on.
private struct AdvancedSettings: View {
    var monitor: Monitor
    @State private var machine = Probes.machineProfile()

    private var prefs: Preferences { monitor.prefs }

    private var values: [TunedValue] { Tuner.derive(machine, prefs.tuningMode) }

    private var chip: String {
        let cores = machine.efficiencyCores > 0
            ? "\(machine.performanceCores) performance + \(machine.efficiencyCores) efficiency cores"
            : "\(machine.performanceCores) cores"
        return "\(machine.isArm ? "Apple silicon" : "Intel") · \(cores)"
    }

    private var memory: String {
        "\(Tuner.number(machine.ramGB)) GB memory, \(Tuner.number(machine.reservedGB)) GB held by macOS, "
            + "\(Tuner.number(machine.usableGB)) GB for apps"
    }

    private var modeDetail: String {
        switch prefs.tuningMode {
        case .light: "Warns late and stays out of the way."
        case .balanced: "Warns when it matters. The default."
        case .max: "Warns early, so you can act before your Mac slows down."
        }
    }

    var body: some View {
        VStack(alignment: .leading, spacing: 18) {
            SettingsGroup(footer: "Read from this Mac each time you open this page.") {
                HStack(spacing: 12) {
                    Image(systemName: "desktopcomputer")
                        .font(.system(size: 20, weight: .semibold))
                        .foregroundStyle(Theme.appMemory)
                    VStack(alignment: .leading, spacing: 2) {
                        Text("\(machine.model) · \(chip)").font(Theme.font(13, 580))
                        Text(memory).font(Theme.caption).foregroundStyle(.secondary)
                        Text("\(Tuner.number(machine.diskGB)) GB disk\(machine.onBattery ? " · on battery" : "")")
                            .font(Theme.caption).foregroundStyle(.secondary)
                    }
                    Spacer()
                }
            }

            SettingsGroup(title: "Mode", footer: "Safety rules never change with the mode: what can be deleted, and what is never touched, stay the same.") {
                HStack(spacing: 10) {
                    VStack(alignment: .leading, spacing: 2) {
                        Text("Fit Ballast to this Mac").font(Theme.font(12.5, 500))
                        Text(modeDetail).font(Theme.caption).foregroundStyle(.secondary)
                    }
                    Spacer(minLength: 8)
                    Segmented(
                        options: TuningMode.allCases.map { ($0, $0.label) },
                        selection: Binding(get: { prefs.tuningMode }, set: { mode in
                            prefs.tuningMode = mode
                            GateSettingsFile.update { $0.mode = mode }
                        })
                    )
                }
            }

            GateSettings(machine: machine, mode: prefs.tuningMode)

            SettingsGroup(
                title: "What \(prefs.tuningMode.label) would set",
                footer: "A preview. The limits on the other pages stay in charge until tuning is switched on."
            ) {
                ForEach(Array(values.enumerated()), id: \.element.id) { index, value in
                    if index > 0 { SettingsDivider() }
                    HStack(alignment: .firstTextBaseline, spacing: 10) {
                        VStack(alignment: .leading, spacing: 2) {
                            Text(value.label).font(Theme.font(12.5, 500))
                            Text(value.why)
                                .font(Theme.caption)
                                .foregroundStyle(.secondary)
                                .fixedSize(horizontal: false, vertical: true)
                        }
                        Spacer(minLength: 8)
                        Text(value.display).font(Theme.number)
                    }
                }
            }
        }
    }
}

/// The limits ballast gate holds heavy jobs to, read by every gate call from
/// gate.json, and the one-step Claude Code setup. A limit left alone follows
/// the mode; one changed here stays until "Follow the mode".
private struct GateSettings: View {
    var machine: MachineProfile
    var mode: TuningMode
    @State private var file = GateSettingsFile.read()
    @State private var setUp = GateTool.isSetUp()
    @State private var steps: [String]?
    @State private var working = false
    @State private var note: String?

    var body: some View {
        VStack(alignment: .leading, spacing: 18) {
            SettingsGroup(
                title: "Heavy jobs",
                footer: "ballast gate reads these each time a type check, test run or build asks to start, from Claude Code or a terminal, so a change here applies to the next one."
            ) {
                let limits = file.limits(machine)
                limitRow("Heavy jobs at once", own: file.jobs != nil,
                         value: Binding(get: { Double(limits.jobs) }, set: { v in change { $0.jobs = Int(v) } }),
                         range: 1...8, step: 1, format: { "\(Int($0))" }) { $0.jobs = nil }
                SettingsDivider()
                limitRow("Hold them while load is above", own: file.load != nil,
                         value: Binding(get: { limits.load }, set: { v in change { $0.load = v } }),
                         range: 1...128, step: 1, format: { Tuner.number($0) }) { $0.load = nil }
                SettingsDivider()
                limitRow("Or while free memory is under", own: file.memoryFreePercent != nil,
                         value: Binding(get: { limits.memoryFreePercent }, set: { v in change { $0.memoryFreePercent = v } }),
                         range: 0...60, step: 5, format: { "\(Int($0))%" }) { $0.memoryFreePercent = nil }
            }

            SettingsGroup(title: "Claude Code", footer: note) {
                claude
            }
        }
        .onAppear {
            // The app's mode is the one in charge; gate.json follows it.
            if file.mode != mode { change { $0.mode = mode } }
        }
        .onChange(of: mode) { _, new in file.mode = new }
    }

    private func change(_ edit: (inout GateSettingsFile) -> Void) {
        GateSettingsFile.update(edit)
        file = GateSettingsFile.read()
    }

    private func limitRow(
        _ label: String, own: Bool, value: Binding<Double>, range: ClosedRange<Double>, step: Double,
        format: @escaping (Double) -> String, reset: @escaping (inout GateSettingsFile) -> Void
    ) -> some View {
        VStack(alignment: .leading, spacing: 4) {
            ValueStepper(emphasized: true, label: label, value: value, range: range, step: step, format: format)
            HStack(spacing: 8) {
                Text(own ? "Set by you" : "Follows \(mode.label) mode")
                    .font(Theme.caption).foregroundStyle(.secondary)
                Spacer(minLength: 6)
                if own { QuietButton(title: "Follow the mode") { change(reset) } }
            }
        }
    }

    @ViewBuilder private var claude: some View {
        if GateTool.helper == nil {
            Text("This build of Ballast has no ballast tool inside it, so it can't set Claude Code up.")
                .font(Theme.caption).foregroundStyle(.secondary)
        } else if let steps {
            VStack(alignment: .leading, spacing: 8) {
                ForEach(steps, id: \.self) { step in
                    Text(step).font(Theme.caption).foregroundStyle(.secondary).fixedSize(horizontal: false, vertical: true)
                }
                HStack(spacing: 8) {
                    Spacer(minLength: 0)
                    QuietButton(title: "Nah") { self.steps = nil }
                    PrimaryButton(title: working ? "Setting up…" : "Set up", enabled: !working) { Task { await apply() } }
                }
            }
        } else {
            HStack(alignment: .firstTextBaseline, spacing: 10) {
                VStack(alignment: .leading, spacing: 2) {
                    Text(setUp ? "Its Bash commands go through the gate" : "Not set up").font(Theme.font(12.5, 500))
                    Text(setUp
                         ? "Heavy jobs wait their turn with the limits above. Undo puts Claude Code's settings back."
                         : "Adds one hook to Claude Code's settings, so the heavy jobs it starts wait their turn with the limits above.")
                        .font(Theme.caption).foregroundStyle(.secondary).fixedSize(horizontal: false, vertical: true)
                }
                Spacer(minLength: 8)
                if setUp {
                    QuietButton(title: working ? "Undoing…" : "Undo") { Task { await undo() } }.disabled(working)
                } else {
                    QuietButton(title: working ? "Checking…" : "Set up…", tint: Theme.appMemory) { Task { await preview() } }.disabled(working)
                }
            }
        }
    }

    private func preview() async {
        working = true
        defer { working = false }
        let result = await GateTool.run(["gate", "setup", "--dry-run"])
        guard result.status == 0 else { note = result.error.isEmpty ? "Couldn't check Claude Code's settings." : result.error; return }
        note = nil
        if result.output.hasPrefix("Already set up") { setUp = GateTool.isSetUp(); return }
        steps = result.lines
    }

    private func apply() async {
        working = true
        defer { working = false }
        let result = await GateTool.run(["gate", "setup"])
        steps = nil
        note = result.status == 0 ? nil : (result.error.isEmpty ? "Couldn't set Claude Code up." : result.error)
        setUp = GateTool.isSetUp()
        file = GateSettingsFile.read()
    }

    private func undo() async {
        working = true
        defer { working = false }
        let result = await GateTool.run(["gate", "setup", "--undo"])
        note = result.status == 0 ? nil : (result.error.isEmpty ? "Couldn't undo." : result.error)
        setUp = GateTool.isSetUp()
    }
}

/// The setup checkup: the settings outside Ballast that decide how well a
/// developer's Mac copes with memory. Reads other apps' settings, never edits them.
private struct CheckupSettings: View {
    var monitor: Monitor
    @State private var items: [CheckItem] = []
    @State private var confirming: CheckItem.Action?
    @State private var note: String?

    var body: some View {
        VStack(alignment: .leading, spacing: 18) {
            SettingsGroup(
                title: items.isEmpty ? "Checking" : Checkup.score(items),
                footer: note ?? "Ballast reads these settings and never changes another app's. Lines for tools you don't have are left out."
            ) {
                ForEach(Array(items.filter { $0.passed != nil }.enumerated()), id: \.element.id) { index, item in
                    if index > 0 { SettingsDivider() }
                    HStack(alignment: .firstTextBaseline, spacing: 10) {
                        Image(systemName: item.passed == true ? "checkmark.circle.fill" : "exclamationmark.circle.fill")
                            .foregroundStyle(item.passed == true ? Theme.appMemory : Theme.warning)
                            .accessibilityLabel(item.passed == true ? "Done" : "Needs a change")
                        VStack(alignment: .leading, spacing: 2) {
                            Text(item.title).font(Theme.font(12.5, 500))
                            Text(item.detail)
                                .font(Theme.caption)
                                .foregroundStyle(.secondary)
                                .fixedSize(horizontal: false, vertical: true)
                        }
                        Spacer(minLength: 8)
                        if let action = item.action, let title = item.actionTitle {
                            QuietButton(title: title, tint: Theme.appMemory) { confirming = action }
                        }
                    }
                }
            }

            SettingsGroup(title: "Docker cache", footer: "Clears the build cache and images nothing uses. Containers and volumes, so your local databases, are kept.") {
                HStack {
                    Text("Docker must be running.").font(Theme.caption).foregroundStyle(.secondary)
                    Spacer()
                    QuietButton(title: "Clear Docker cache", tint: Theme.appMemory) { confirming = .clearDockerCache }
                }
            }
        }
        .task { refresh() }
        .confirmationDialog(confirmTitle, isPresented: Binding(get: { confirming != nil }, set: { if !$0 { confirming = nil } })) {
            Button(confirmButton) { if let action = confirming { run(action) } }
            Button("Cancel", role: .cancel) {}
        } message: {
            Text(confirmMessage)
        }
    }

    private var confirmTitle: String {
        switch confirming {
        case .keepSpotlightOut(let folders): "Keep Spotlight out of \(folders.count) \(folders.count == 1 ? "folder" : "folders")?"
        case .clearDockerCache: "Clear Docker's build cache?"
        case nil: ""
        }
    }

    private var confirmButton: String {
        if case .clearDockerCache = confirming { return "Clear cache" }
        return "Keep Spotlight out"
    }

    private var confirmMessage: String {
        switch confirming {
        case .keepSpotlightOut(let folders):
            "Adds an empty .metadata_never_index file to " + folders.map { ($0 as NSString).lastPathComponent }.joined(separator: ", ")
                + ". Delete the file to undo."
        case .clearDockerCache:
            "Runs docker builder prune and docker image prune. The next build downloads and rebuilds what it needs. Containers and volumes are kept."
        case nil: ""
        }
    }

    private func refresh() {
        let ram = ProcessInfo.processInfo.physicalMemory
        let cores = ProcessInfo.processInfo.activeProcessorCount
        Task.detached(priority: .userInitiated) {
            let found = Checkup.gather(ramBytes: ram, cores: cores)
            await MainActor.run { items = found }
        }
    }

    private func run(_ action: CheckItem.Action) {
        switch action {
        case .keepSpotlightOut(let folders):
            let done = Checkup.keepSpotlightOut(folders)
            note = "Spotlight now skips \(done.count) of \(folders.count) folders."
            refresh()
        case .clearDockerCache:
            note = "Clearing Docker's cache…"
            Task.detached(priority: .userInitiated) {
                let freed = await Checkup.clearDockerCache()
                await MainActor.run {
                    note = freed.map { "Docker gave back \(Fmt.bytes($0))." } ?? "Docker isn't running, so there was nothing to clear."
                }
            }
        }
    }
}

private struct AboutSettings: View {
    var monitor: Monitor

    private var winsFooter: String? {
        guard let since = monitor.wins.since else { return nil }
        return "Since \(since.formatted(date: .abbreviated, time: .omitted)). Memory counts what each app held when it quit. Disk counts what was deleted, not what went to the Trash."
    }

    private func winStat(_ value: String, _ label: String) -> some View {
        VStack(alignment: .leading, spacing: 2) {
            Text(value).font(Theme.font(20, 620, tabular: true))
            Text(label).font(Theme.caption).foregroundStyle(.secondary)
        }
    }

    private var version: String {
        let info = Bundle.main.infoDictionary
        let short = info?["CFBundleShortVersionString"] as? String ?? "dev"
        let build = info?["CFBundleVersion"] as? String
        return build.map { "\(short) (\($0))" } ?? short
    }

    var body: some View {
        VStack(alignment: .leading, spacing: 18) {
            SettingsGroup {
                HStack(spacing: 12) {
                    Image(systemName: "memorychip")
                        .font(.system(size: 22, weight: .semibold))
                        .foregroundStyle(Theme.appMemory)
                    VStack(alignment: .leading, spacing: 2) {
                        Text("Ballast").font(Theme.font(15, 620))
                        Text("Version \(version)").font(Theme.caption).foregroundStyle(.secondary)
                    }
                    Spacer()
                }
            }

            if !monitor.wins.isEmpty {
                SettingsGroup(title: "Freed so far", footer: winsFooter) {
                    HStack(alignment: .firstTextBaseline, spacing: 24) {
                        winStat(Fmt.bytes(monitor.wins.memoryBytes), "of memory from \(monitor.wins.quits) quit\(monitor.wins.quits == 1 ? "" : "s")")
                        winStat(Fmt.bytes(monitor.wins.diskBytes), "of disk from \(monitor.wins.cleans) cleanup\(monitor.wins.cleans == 1 ? "" : "s")")
                        Spacer(minLength: 0)
                    }
                }
            }

            SettingsGroup(title: "How the numbers work") {
                Text("Per app figures are physical footprint, the same measure Activity Monitor shows. They're summed per app, so shared framework pages count once per process and the totals read higher than the system figure. \(monitor.approximateCount) system owned apps report resident size instead, because footprint needs elevated privileges.")
                    .font(Theme.body)
                    .foregroundStyle(.secondary)
                    .fixedSize(horizontal: false, vertical: true)
            }

            HStack(spacing: 8) {
                QuietButton(title: "Activity Monitor") { monitor.openActivityMonitor() }
                QuietButton(title: "Cleanup log") { monitor.revealInFinder(Cleaner.logURL.path) }
                QuietButton(title: "Source on GitHub") {
                    if let url = URL(string: "https://github.com/Tekcify/ballast") { NSWorkspace.shared.open(url) }
                }
                QuietButton(title: "Get updates by email") {
                    if let url = URL(string: "https://ballast.tekcify.com/updates") { NSWorkspace.shared.open(url) }
                }
                Spacer()
            }
        }
    }
}
