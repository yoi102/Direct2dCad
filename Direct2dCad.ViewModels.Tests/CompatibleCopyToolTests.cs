using Direct2dCad.Db.Cad;
using Direct2dCad.IO;
using Direct2dCad.ViewModels.Tools;

namespace Direct2dCad.ViewModels.Tests;

/// <summary>save_compatible_copy through the editor tab, which owns the destination checks.</summary>
public sealed class CompatibleCopyToolTests
{
    [Fact]
    public async Task CompatibleCopyRefusesTheDocumentsOwnFileAndAnUnauthorizedExistingFile()
    {
        using var workspace = new ToolExecutionWorkspace();
        var tab = (EditorTabViewModel)workspace.CreateDocument("copy").Host;
        var folder = Directory.CreateTempSubdirectory("d2cad-compatible-");
        try
        {
            var own = Path.Combine(folder.FullName, "own.d2cad");
            File.WriteAllText(own, "own");
            tab.Load(CadDocument.Create("copy"), own);
            var executor = new CadWorkspaceToolExecutor(workspace);

            var refused = await ToolExecutionWorkspace.Execute(executor, "save_compatible_copy",
                new { file_path = own, allow_loss = true, overwrite = true }, success: false);
            Assert.Contains("different destination", refused.GetProperty("error").GetString());
            Assert.Equal("own", File.ReadAllText(own));

            var existing = Path.Combine(folder.FullName, "existing.d2cad");
            File.WriteAllText(existing, "kept");
            var conflict = await ToolExecutionWorkspace.Execute(executor, "save_compatible_copy",
                new { file_path = existing, allow_loss = true }, success: false);
            Assert.Equal("file_conflict", conflict.GetProperty("code").GetString());
            Assert.Equal(CadFileRevision.Capture(existing).Hash,
                conflict.GetProperty("current_revision").GetProperty("sha256").GetString());
            Assert.Equal("kept", File.ReadAllText(existing));

            // An inspected revision that no longer matches is refused as well.
            var stale = await ToolExecutionWorkspace.Execute(executor, "save_compatible_copy",
                new { file_path = existing, allow_loss = true, overwrite = true, expected_sha256 = "00" }, success: false);
            Assert.Equal("file_conflict", stale.GetProperty("code").GetString());
            Assert.Equal("kept", File.ReadAllText(existing));
            Assert.Equal(own, tab.CurrentFilePath);
        }
        finally
        {
            folder.Delete(recursive: true);
        }
    }
}
