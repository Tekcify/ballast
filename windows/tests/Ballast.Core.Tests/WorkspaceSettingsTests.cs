using System.Text;

namespace Ballast.Core.Tests;

public class WorkspaceSettingsTests
{
    private const string Line = WorkspaceSettings.Line;

    [Fact]
    public void AMissingFileIsCreatedWithJustTheSwitch()
    {
        Assert.Equal(WorkspaceSettings.Created, WorkspaceSettings.Inserting(null).Text);
    }

    [Fact]
    public void TheLineGoesInRightAfterTheBraceAndNothingElseMoves()
    {
        const string text = "// Team settings\n/* keep { this } */\n{\n  \"editor.tabSize\": 2, // two spaces\n  \"files.exclude\": { \"dist\": true },\n}\n";
        var changed = WorkspaceSettings.Inserting(text).Text;
        Assert.Equal(text.Replace("*/\n{", "*/\n{\n" + Line), changed);
        Assert.Equal(text, WorkspaceSettings.Removing(changed!));
        Assert.Equal("{\n" + Line + "}", WorkspaceSettings.Inserting("{}").Text);
    }

    [Fact]
    public void AFileWithWindowsLineEndingsKeepsThem()
    {
        const string text = "// Team settings\r\n{\r\n  \"editor.tabSize\": 4\r\n}\r\n";
        var changed = WorkspaceSettings.Inserting(text).Text;
        Assert.Equal("// Team settings\r\n{\r\n" + Line + "\r\n  \"editor.tabSize\": 4\r\n}\r\n", changed);
        Assert.DoesNotContain("\n", changed!.Replace("\r\n", ""));
        Assert.Equal(text, WorkspaceSettings.Removing(changed));
    }

    [Fact]
    public void AProjectThatAlreadyPicksAServerOrIsntAnObjectIsLeftAlone()
    {
        Assert.Equal(WorkspaceSettings.Failure.AlreadySet, WorkspaceSettings.Inserting("""{ "python.languageServer": "Jedi" }""").Failure);
        Assert.Equal(WorkspaceSettings.Failure.Unreadable, WorkspaceSettings.Inserting("[1, 2]").Failure);
        Assert.Equal(WorkspaceSettings.Failure.Unreadable, WorkspaceSettings.Inserting("// only a comment").Failure);
        Assert.Equal(WorkspaceSettings.Failure.Unreadable, WorkspaceSettings.Inserting("/* never closed {").Failure);
        Assert.Null(WorkspaceSettings.Removing("{}"));
    }

    [Fact]
    public void TurningOffAndUndoingLeavesTheProjectAsItWas()
    {
        var root = Directory.CreateTempSubdirectory("ballast-pylance-").FullName;
        try
        {
            // No settings yet: the file and folder are created, then removed again.
            var created = WorkspaceSettings.TurnPylanceOff(root);
            Assert.True(created.CreatedFile && created.CreatedFolder);
            Assert.True(WorkspaceSettings.IsOff(root));
            Assert.Equal(WorkspaceSettings.Created, File.ReadAllText(created.File));
            WorkspaceSettings.Undo(created);
            Assert.False(Directory.Exists(Path.Combine(root, ".vscode")));
            Assert.False(WorkspaceSettings.IsOff(root));

            // Existing settings: one line in, then exactly that line out.
            Directory.CreateDirectory(Path.Combine(root, ".vscode"));
            var file = Path.Combine(root, ".vscode", "settings.json");
            const string original = "{\n  // mine\n  \"editor.tabSize\": 4\n}\n";
            File.WriteAllText(file, original);
            var edited = WorkspaceSettings.TurnPylanceOff(root);
            Assert.False(edited.CreatedFile || edited.CreatedFolder);
            Assert.True(WorkspaceSettings.IsOff(root));
            var refused = Assert.Throws<WorkspaceSettings.RefusedException>(() => WorkspaceSettings.TurnPylanceOff(root));
            Assert.Equal(WorkspaceSettings.Failure.AlreadySet, refused.Failure);
            WorkspaceSettings.Undo(edited);
            Assert.Equal(original, File.ReadAllText(file));
            Assert.Single(Directory.GetFiles(Path.Combine(root, ".vscode")));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public void AFileBallastCreatedButTheUserEditedKeepsTheirEdits()
    {
        var root = Directory.CreateTempSubdirectory("ballast-pylance-").FullName;
        try
        {
            var created = WorkspaceSettings.TurnPylanceOff(root);
            File.WriteAllText(created.File, "{\n" + Line + "\n  \"editor.tabSize\": 4\n}\n");
            WorkspaceSettings.Undo(created);
            Assert.Equal("{\n  \"editor.tabSize\": 4\n}\n", File.ReadAllText(created.File));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public void AByteOrderMarkAndCrlfSurviveTheRoundTrip()
    {
        var root = Directory.CreateTempSubdirectory("ballast-pylance-").FullName;
        try
        {
            Directory.CreateDirectory(Path.Combine(root, ".vscode"));
            var file = Path.Combine(root, ".vscode", "settings.json");
            var original = new byte[] { 0xEF, 0xBB, 0xBF }.Concat(Encoding.UTF8.GetBytes("{\r\n  \"editor.tabSize\": 4\r\n}\r\n")).ToArray();
            File.WriteAllBytes(file, original);

            var edited = WorkspaceSettings.TurnPylanceOff(root);
            var during = File.ReadAllBytes(file);
            Assert.Equal([0xEF, 0xBB, 0xBF], during.Take(3));
            Assert.Contains("{\r\n" + Line + "\r\n", Encoding.UTF8.GetString(during));

            WorkspaceSettings.Undo(edited);
            Assert.Equal(original, File.ReadAllBytes(file));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public void AFileThatIsntUtf8IsRefused()
    {
        var root = Directory.CreateTempSubdirectory("ballast-pylance-").FullName;
        try
        {
            Directory.CreateDirectory(Path.Combine(root, ".vscode"));
            var file = Path.Combine(root, ".vscode", "settings.json");
            var original = new byte[] { (byte)'{', 0xFF, 0xFE, (byte)'}' };
            File.WriteAllBytes(file, original);
            var refused = Assert.Throws<WorkspaceSettings.RefusedException>(() => WorkspaceSettings.TurnPylanceOff(root));
            Assert.Equal(WorkspaceSettings.Failure.Unreadable, refused.Failure);
            Assert.Equal(original, File.ReadAllBytes(file));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public void AWorkspaceFileGetsTheLineFirstInItsSettings()
    {
        const string text = """
            {
              // "settings": { "not": "this" }
              "folders": [{ "path": "frontend" }, { "name": "settings", "path": "api" }],
              "settings": {
                "editor.tabSize": 2,
              },
            }

            """;
        // A Windows checkout gives this text \r\n, and the line follows the file's own endings.
        var nl = text.Contains("\r\n", StringComparison.Ordinal) ? "\r\n" : "\n";
        var edit = WorkspaceSettings.InsertingIntoWorkspace(text);
        Assert.Null(edit.Failure);
        Assert.Equal(nl + WorkspaceSettings.WorkspaceLine, edit.Inserted);
        Assert.Equal(text.Replace("\"settings\": {" + nl, "\"settings\": {" + nl + WorkspaceSettings.WorkspaceLine + nl), edit.Text);
        Assert.Equal(text, WorkspaceSettings.Removing(edit.Inserted!, edit.Text!));
    }

    [Fact]
    public void AWorkspaceFileWithoutSettingsGetsAnEntryHoldingJustTheLine()
    {
        const string text = "{\n  \"folders\": [{ \"path\": \"a\" }]\n}\n";
        var edit = WorkspaceSettings.InsertingIntoWorkspace(text);
        Assert.Equal("{\n" + WorkspaceSettings.WorkspaceEntry + "\n  \"folders\": [{ \"path\": \"a\" }]\n}\n", edit.Text);
        Assert.Equal(text, WorkspaceSettings.Removing(edit.Inserted!, edit.Text!));
    }

    [Fact]
    public void AWorkspaceFileWithWindowsLineEndingsKeepsThem()
    {
        const string text = "{\r\n  \"folders\": [],\r\n  \"settings\": {\r\n    \"editor.tabSize\": 4\r\n  }\r\n}\r\n";
        var edit = WorkspaceSettings.InsertingIntoWorkspace(text);
        Assert.Equal("\r\n" + WorkspaceSettings.WorkspaceLine, edit.Inserted);
        Assert.DoesNotContain("\n", edit.Text!.Replace("\r\n", ""));
        Assert.Equal(text, WorkspaceSettings.Removing(edit.Inserted!, edit.Text));
    }

    [Fact]
    public void AWorkspaceFileBallastCantReadSafelyIsLeftAlone()
    {
        Assert.Equal(WorkspaceSettings.Failure.AlreadySet, WorkspaceSettings.InsertingIntoWorkspace("""{ "settings": { "python.languageServer": "Jedi" } }""").Failure);
        Assert.Equal(WorkspaceSettings.Failure.Unreadable, WorkspaceSettings.InsertingIntoWorkspace("""{ "settings": null }""").Failure);
        Assert.Equal(WorkspaceSettings.Failure.Unreadable, WorkspaceSettings.InsertingIntoWorkspace("""{ "settings": "x" }""").Failure);
        Assert.Equal(WorkspaceSettings.Failure.Unreadable, WorkspaceSettings.InsertingIntoWorkspace("""{ "folders": [ """).Failure);
        Assert.Equal(WorkspaceSettings.Failure.Unreadable, WorkspaceSettings.InsertingIntoWorkspace("[]").Failure);
    }

    [Fact]
    public void TurningOffInAWorkspaceFileAndUndoingLeavesItAsItWas()
    {
        var folder = Directory.CreateTempSubdirectory("ballast-workspace-").FullName;
        try
        {
            var file = Path.Combine(folder, "shop.code-workspace");
            const string original = "{\n  \"folders\": [],\n  \"settings\": {}\n}\n";
            File.WriteAllText(file, original);

            var change = WorkspaceSettings.TurnPylanceOffInWorkspaceFile(file);
            Assert.False(change.CreatedFile || change.CreatedFolder);
            Assert.True(WorkspaceSettings.IsOffInFile(file));
            var refused = Assert.Throws<WorkspaceSettings.RefusedException>(() => WorkspaceSettings.TurnPylanceOffInWorkspaceFile(file));
            Assert.Equal(WorkspaceSettings.Failure.AlreadySet, refused.Failure);
            WorkspaceSettings.Undo(change);
            Assert.Equal(original, File.ReadAllText(file));
            Assert.False(WorkspaceSettings.IsOffInFile(file));

            var gone = Assert.Throws<WorkspaceSettings.RefusedException>(() => WorkspaceSettings.TurnPylanceOffInWorkspaceFile(file + ".gone"));
            Assert.Equal(WorkspaceSettings.Failure.Unreadable, gone.Failure);
            Assert.Single(Directory.GetFiles(folder));
        }
        finally
        {
            Directory.Delete(folder, recursive: true);
        }
    }
}
