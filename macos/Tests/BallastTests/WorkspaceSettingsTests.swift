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
}
