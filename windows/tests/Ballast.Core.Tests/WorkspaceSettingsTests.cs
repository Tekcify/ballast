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
}
