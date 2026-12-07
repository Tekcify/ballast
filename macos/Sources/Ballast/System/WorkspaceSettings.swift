import Foundation

/// Turns Pylance off for one project by adding a single line to the project's
/// `.vscode/settings.json`: `"python.languageServer": "None"`, the documented
/// switch that stops VS Code starting Pylance there once the window reloads.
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

    /// What to undo later.
    struct Change: Sendable, Equatable {
        var file: String
        var createdFile: Bool
        var createdFolder: Bool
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
    static func removing(from text: String) -> String? {
        guard let range = text.range(of: "\n" + line) else { return nil }
        return text.replacingCharacters(in: range, with: "")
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
        (try? String(contentsOfFile: settingsFile(in: projectRoot), encoding: .utf8))?
            .contains("\"python.languageServer\": \"None\"") ?? false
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
            return Change(file: file, createdFile: existing == nil, createdFolder: createdFolder)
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
        if let restored = removing(from: text) {
            try restored.write(toFile: change.file, atomically: true, encoding: .utf8)
        }
    }
}
