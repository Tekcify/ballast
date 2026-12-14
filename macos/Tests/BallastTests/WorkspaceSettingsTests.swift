import Foundation
import Testing
@testable import Ballast

struct WorkspaceSettingsTests {
    private let line = WorkspaceSettings.line

    @Test func aMissingFileIsCreatedWithJustTheSwitch() throws {
        #expect(try WorkspaceSettings.inserting(into: nil).get() == WorkspaceSettings.created)
    }

    @Test func theLineGoesInRightAfterTheBraceAndNothingElseMoves() throws {
        let text = """
        // Team settings
        /* keep { this } */
        {
          "editor.tabSize": 2, // two spaces
          "files.exclude": { "dist": true },
        }

        """
        let changed = try WorkspaceSettings.inserting(into: text).get()
        #expect(changed == text.replacingOccurrences(of: "*/\n{", with: "*/\n{\n" + line))
        #expect(WorkspaceSettings.removing(from: changed) == text)
        #expect(try WorkspaceSettings.inserting(into: "{}").get() == "{\n" + line + "}")
    }

    @Test func aProjectThatAlreadyPicksAServerOrIsntAnObjectIsLeftAlone() {
        #expect(WorkspaceSettings.inserting(into: #"{ "python.languageServer": "Jedi" }"#) == .failure(.alreadySet))
        #expect(WorkspaceSettings.inserting(into: "[1, 2]") == .failure(.unreadable))
        #expect(WorkspaceSettings.inserting(into: "// only a comment") == .failure(.unreadable))
        #expect(WorkspaceSettings.inserting(into: "/* never closed {") == .failure(.unreadable))
        #expect(WorkspaceSettings.removing(from: "{}") == nil)
    }

    @Test func turningOffAndUndoingLeavesTheProjectAsItWas() throws {
        let manager = FileManager.default
        let root = manager.temporaryDirectory.appendingPathComponent("ballast-pylance-\(UUID().uuidString)").path
        try manager.createDirectory(atPath: root, withIntermediateDirectories: true)
        defer { try? manager.removeItem(atPath: root) }

        // No settings yet: the file and folder are created, then removed again.
        let created = try WorkspaceSettings.turnPylanceOff(projectRoot: root)
        #expect(created.createdFile && created.createdFolder)
        #expect(WorkspaceSettings.isOff(projectRoot: root))
        #expect(try String(contentsOfFile: created.file, encoding: .utf8) == WorkspaceSettings.created)
        try WorkspaceSettings.undo(created)
        #expect(!manager.fileExists(atPath: root + "/.vscode"))

        // Existing settings: one line in, then exactly that line out.
        try manager.createDirectory(atPath: root + "/.vscode", withIntermediateDirectories: true)
        let original = "{\n  // mine\n  \"editor.tabSize\": 4\n}\n"
        try original.write(toFile: root + "/.vscode/settings.json", atomically: true, encoding: .utf8)
        let edited = try WorkspaceSettings.turnPylanceOff(projectRoot: root)
        #expect(!edited.createdFile && !edited.createdFolder)
        #expect(WorkspaceSettings.isOff(projectRoot: root))
        #expect(throws: WorkspaceSettings.Failure.alreadySet) { try WorkspaceSettings.turnPylanceOff(projectRoot: root) }
        try WorkspaceSettings.undo(edited)
        #expect(try String(contentsOfFile: root + "/.vscode/settings.json", encoding: .utf8) == original)
    }

    @Test func aWorkspaceFileGetsTheLineFirstInItsSettings() throws {
        let text = """
        {
          // "settings": { "not": "this" }
          "folders": [{ "path": "frontend" }, { "name": "settings", "path": "api" }],
          "settings": {
            "editor.tabSize": 2,
          },
        }

        """
        let edit = try WorkspaceSettings.insertingIntoWorkspace(text).get()
        #expect(edit.inserted == "\n" + WorkspaceSettings.workspaceLine)
        #expect(edit.text == text.replacingOccurrences(of: "\"settings\": {\n", with: "\"settings\": {\n" + WorkspaceSettings.workspaceLine + "\n"))
        #expect(WorkspaceSettings.removing(edit.inserted, from: edit.text) == text)
    }

    @Test func aWorkspaceFileWithoutSettingsGetsAnEntryHoldingJustTheLine() throws {
        let text = "{\n  \"folders\": [{ \"path\": \"a\" }]\n}\n"
        let edit = try WorkspaceSettings.insertingIntoWorkspace(text).get()
        #expect(edit.text == "{\n" + WorkspaceSettings.workspaceEntry + "\n  \"folders\": [{ \"path\": \"a\" }]\n}\n")
        #expect(WorkspaceSettings.removing(edit.inserted, from: edit.text) == text)
    }

    @Test func aWorkspaceFileBallastCantReadSafelyIsLeftAlone() {
        #expect(WorkspaceSettings.insertingIntoWorkspace(#"{ "settings": { "python.languageServer": "Jedi" } }"#) == .failure(.alreadySet))
        #expect(WorkspaceSettings.insertingIntoWorkspace(#"{ "settings": null }"#) == .failure(.unreadable))
        #expect(WorkspaceSettings.insertingIntoWorkspace(#"{ "settings": "x" }"#) == .failure(.unreadable))
        #expect(WorkspaceSettings.insertingIntoWorkspace(#"{ "folders": [ "#) == .failure(.unreadable))
        #expect(WorkspaceSettings.insertingIntoWorkspace("[]") == .failure(.unreadable))
    }

    @Test func turningOffInAWorkspaceFileAndUndoingLeavesItAsItWas() throws {
        let manager = FileManager.default
        let file = manager.temporaryDirectory.appendingPathComponent("ballast-\(UUID().uuidString).code-workspace").path
        defer { try? manager.removeItem(atPath: file) }
        let original = "{\n  \"folders\": [],\n  \"settings\": {}\n}\n"
        try original.write(toFile: file, atomically: true, encoding: .utf8)

        let change = try WorkspaceSettings.turnPylanceOff(workspaceFile: file)
        #expect(WorkspaceSettings.isOff(file: file))
        #expect(throws: WorkspaceSettings.Failure.alreadySet) { try WorkspaceSettings.turnPylanceOff(workspaceFile: file) }
        try WorkspaceSettings.undo(change)
        #expect(try String(contentsOfFile: file, encoding: .utf8) == original)
        #expect(throws: WorkspaceSettings.Failure.unreadable) { try WorkspaceSettings.turnPylanceOff(workspaceFile: file + ".gone") }
    }
}
