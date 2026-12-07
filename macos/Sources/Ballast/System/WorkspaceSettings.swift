import Foundation

/// Turns Pylance off for one window by adding a single line to its settings:
/// `"python.languageServer": "None"`, the documented switch that stops VS Code
/// starting Pylance there once the window reloads. A folder window's settings are
/// its `.vscode/settings.json`; a window opened from a `.code-workspace` file
/// reads them from that file's `"settings"` object.
///
/// The edit is one inserted line right after the file's opening brace, so the
/// user's comments and formatting stay exactly as they were (VS Code reads the
/// file as JSON with comments and trailing commas). A project that already says
/// which language server to use is left alone. Undo removes exactly that line,
/// or the file and folder when Ballast created them.
nonisolated enum WorkspaceSettings {
    static let key = "\"python.languageServer\""
    static let line = "  \"python.languageServer\": \"None\","
    static let created = "{\n  \"python.languageServer\": \"None\"\n}\n"
    /// The line inside a workspace file's "settings".
    static let workspaceLine = "    \"python.languageServer\": \"None\","
    /// The whole "settings" entry, for a workspace file that has none.
    static let workspaceEntry = "  \"settings\": { \"python.languageServer\": \"None\" },"
    static let offText = "\"python.languageServer\": \"None\""

    /// What to undo later.
    struct Change: Sendable, Equatable {
        var file: String
        /// Exactly what went in, so Undo takes out only that.
        var inserted: String
        var createdFile: Bool
        var createdFolder: Bool
    }

    /// New text for a file, and the piece that was added to it.
    struct Edit: Equatable {
        var text: String
        var inserted: String
    }

    enum Failure: Error, Equatable {
        /// The project already picks a Python language server; Ballast won't override it.
        case alreadySet
        /// The file isn't an object Ballast can add a line to safely.
        case unreadable
    }

    static func settingsFile(in projectRoot: String) -> String {
        projectRoot + "/.vscode/settings.json"
    }

    /// The new text, or why it can't be changed.
    static func inserting(into text: String?) -> Result<String, Failure> {
        guard let text else { return .success(created) }
        if text.contains(key) { return .failure(.alreadySet) }
        guard let brace = openingBrace(in: text) else { return .failure(.unreadable) }
        let after = text.index(after: brace)
        return .success(String(text[..<after]) + "\n" + line + String(text[after...]))
    }

    /// The text with Ballast's line taken out again, or nil when it isn't there.
    static func removing(_ inserted: String = "\n" + line, from text: String) -> String? {
        guard let range = text.range(of: inserted) else { return nil }
        return text.replacingCharacters(in: range, with: "")
    }

    /// The new text of a .code-workspace file: the line goes first in its
    /// "settings" object, or a "settings" entry holding just the line goes first
    /// in the file when it has none.
    static func insertingIntoWorkspace(_ text: String) -> Result<Edit, Failure> {
        if text.contains(key) { return .failure(.alreadySet) }
        guard let root = openingBrace(in: text) else { return .failure(.unreadable) }
        let brace: String.Index
        let piece: String
        switch topLevelObject(named: "settings", in: text, from: root) {
        case .found(let index): (brace, piece) = (index, "\n" + workspaceLine)
        case .missing: (brace, piece) = (root, "\n" + workspaceEntry)
        case .unreadable: return .failure(.unreadable)
        }
        let after = text.index(after: brace)
        return .success(Edit(text: String(text[..<after]) + piece + String(text[after...]), inserted: piece))
    }

    enum Lookup: Equatable {
        case found(String.Index)
        case missing
        case unreadable
    }

    /// The `{` opening the value of a key in the top-level object that starts at
    /// `root`, skipping comments and strings. `.unreadable` when the key holds
    /// something other than an object, or the text ends before the object does.
    static func topLevelObject(named name: String, in text: String, from root: String.Index) -> Lookup {
        var index = text.index(after: root)
        var depth = 1
        var expectingKey = true
        var key: String?
        var expectingValue = false
        while index < text.endIndex {
            let rest = text[index...]
            if rest.hasPrefix("//") {
                index = rest.firstIndex(of: "\n") ?? text.endIndex
                continue
            }
            if rest.hasPrefix("/*") {
                guard let end = rest.range(of: "*/") else { return .unreadable }
                index = end.upperBound
                continue
            }
            let char = text[index]
            let wanted = depth == 1 && expectingValue && key == name
            if char == "\"" {
                if wanted { return .unreadable }
                var cursor = text.index(after: index)
                var value = ""
                while cursor < text.endIndex, text[cursor] != "\"" {
                    if text[cursor] == "\\" {
                        cursor = text.index(after: cursor)
                        guard cursor < text.endIndex else { return .unreadable }
                    }
                    value.append(text[cursor])
                    cursor = text.index(after: cursor)
                }
                guard cursor < text.endIndex else { return .unreadable }
                if depth == 1, expectingKey { key = value; expectingKey = false }
                index = text.index(after: cursor)
                continue
            }
            switch char {
            case "{" where wanted:
                return .found(index)
            case "{", "[":
                if wanted { return .unreadable }
                depth += 1
            case "}", "]":
                depth -= 1
                if depth == 0 { return .missing }
            case ":" where depth == 1:
                expectingValue = true
            case "," where depth == 1:
                expectingKey = true
                expectingValue = false
                key = nil
            default:
                if wanted, !char.isWhitespace { return .unreadable }
            }
            index = text.index(after: index)
        }
        return .unreadable
    }

    /// The first `{` outside a comment or string, which opens the settings object.
    static func openingBrace(in text: String) -> String.Index? {
        var index = text.startIndex
        while index < text.endIndex {
            let rest = text[index...]
            if rest.hasPrefix("//") {
                guard let newline = rest.firstIndex(of: "\n") else { return nil }
                index = newline
            } else if rest.hasPrefix("/*") {
                guard let end = rest.range(of: "*/") else { return nil }
                index = end.upperBound
                continue
            } else if text[index] == "{" {
                return index
            } else if !text[index].isWhitespace {
                // Anything else before the object means it isn't one.
                return nil
            }
            index = text.index(after: index)
        }
        return nil
    }

    static func isOff(projectRoot: String) -> Bool {
        isOff(file: settingsFile(in: projectRoot))
    }

    static func isOff(file: String) -> Bool {
        (try? String(contentsOfFile: file, encoding: .utf8))?.contains(offText) ?? false
    }

    /// Adds the line to a .code-workspace file's settings. The file must exist.
    static func turnPylanceOff(workspaceFile file: String) throws -> Change {
        guard let text = try? String(contentsOfFile: file, encoding: .utf8) else { throw Failure.unreadable }
        switch insertingIntoWorkspace(text) {
        case .failure(let failure):
            throw failure
        case .success(let edit):
            try edit.text.write(toFile: file, atomically: true, encoding: .utf8)
            return Change(file: file, inserted: edit.inserted, createdFile: false, createdFolder: false)
        }
    }

    /// Adds the line, creating the file and folder when there is none.
    static func turnPylanceOff(projectRoot: String) throws -> Change {
        let manager = FileManager.default
        let folder = projectRoot + "/.vscode"
        let file = settingsFile(in: projectRoot)
        var isFolder: ObjCBool = false
        guard manager.fileExists(atPath: projectRoot, isDirectory: &isFolder), isFolder.boolValue else {
            throw Failure.unreadable
        }
        let existing = manager.fileExists(atPath: file) ? try String(contentsOfFile: file, encoding: .utf8) : nil
        let createdFolder = !manager.fileExists(atPath: folder)
        switch inserting(into: existing) {
        case .failure(let failure):
            throw failure
        case .success(let text):
            if createdFolder { try manager.createDirectory(atPath: folder, withIntermediateDirectories: false) }
            try text.write(toFile: file, atomically: true, encoding: .utf8)
            return Change(file: file, inserted: "\n" + line, createdFile: existing == nil, createdFolder: createdFolder)
        }
    }

    /// Takes the change back. A file the user edited since keeps their edits.
    static func undo(_ change: Change) throws {
        let manager = FileManager.default
        guard let text = try? String(contentsOfFile: change.file, encoding: .utf8) else { return }
        if change.createdFile, text == created {
            try manager.removeItem(atPath: change.file)
            let folder = (change.file as NSString).deletingLastPathComponent
            if change.createdFolder, (try? manager.contentsOfDirectory(atPath: folder))?.isEmpty == true {
                try manager.removeItem(atPath: folder)
            }
            return
        }
        if let restored = removing(change.inserted, from: text) {
            try restored.write(toFile: change.file, atomically: true, encoding: .utf8)
        }
    }
}
