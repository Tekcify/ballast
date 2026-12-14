import AppKit
import ApplicationServices

/// Closes one editor window, such as the VS Code window for one project, by
/// pressing that window's own close button through macOS Accessibility. The
/// editor then behaves as if you clicked it: VS Code still asks about unsaved
/// files. Needs the Accessibility permission, which macOS asks for once.
///
/// A window is picked by its title, which editors build from the project's name
/// ("app.ts — shop — Visual Studio Code"). When no window, or more than one,
/// carries the name, nothing is closed.
@MainActor
enum WindowCloser {
    enum Outcome: Equatable {
        case closed
        case notTrusted
        case notFound
        case ambiguous
        case failed
    }

    static var isTrusted: Bool { AXIsProcessTrusted() }

    /// Shows macOS's own prompt pointing at Privacy & Security › Accessibility.
    static func requestTrust() {
        // The value of kAXTrustedCheckOptionPrompt, which Swift 6 won't read as a global.
        _ = AXIsProcessTrustedWithOptions(["AXTrustedCheckOptionPrompt": true] as CFDictionary)
    }

    /// The editor's main process among a group's pids: the one macOS knows as a regular app.
    static func appProcess(in pids: [pid_t]) -> pid_t? {
        pids.first { NSRunningApplication(processIdentifier: $0)?.activationPolicy == .regular }
    }

    static func close(appPid: pid_t, project: String) -> Outcome {
        guard isTrusted else { return .notTrusted }
        let app = AXUIElementCreateApplication(appPid)
        var value: CFTypeRef?
        guard AXUIElementCopyAttributeValue(app, kAXWindowsAttribute as CFString, &value) == .success,
              let windows = value as? [AXUIElement] else { return .failed }
        let matching = windows.filter { window in
            var title: CFTypeRef?
            guard AXUIElementCopyAttributeValue(window, kAXTitleAttribute as CFString, &title) == .success,
                  let text = title as? String else { return false }
            return titleNames(text, project: project)
        }
        guard !matching.isEmpty else { return .notFound }
        guard matching.count == 1, let window = matching.first else { return .ambiguous }
        var button: CFTypeRef?
        guard AXUIElementCopyAttributeValue(window, kAXCloseButtonAttribute as CFString, &button) == .success,
              let close = button, CFGetTypeID(close) == AXUIElementGetTypeID() else { return .failed }
        // The attribute is an AXUIElement once the type check above passes.
        return AXUIElementPerformAction(close as! AXUIElement, kAXPressAction as CFString) == .success ? .closed : .failed
    }

    /// Whether a window title names the project: one of its parts, split on the
    /// separators editors use, is exactly the project's name.
    nonisolated static func titleNames(_ title: String, project: String) -> Bool {
        guard !project.isEmpty else { return false }
        var parts = [title]
        for separator in [" — ", " – ", " - "] {
            parts = parts.flatMap { $0.components(separatedBy: separator) }
        }
        return parts.contains { $0.trimmingCharacters(in: .whitespaces) == project }
    }
}
