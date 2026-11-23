using System.Security.Cryptography;
using Direct2dCad.Application.Tools;
using Direct2dCad.IO;

namespace Direct2dCad.Application.Tests;

/// <summary>The file tools: DXF export and import, file revisions, compatible copies and recovery clearing.</summary>
public sealed partial class HeadlessToolExecutionTests
{
    [Fact]
    public async Task DxfExportWritesOnlyNewOrAuthorizedSeparateFilesAndImportsBack()
    {
        using var workspace = new HeadlessWorkspace();
        var source = workspace.CreateDocument("Exchange");
        var drawing = source.Session.CadEditor.Document;
        drawing.AddLine(default, new(100, 0));
        drawing.AddCircle(new(50, 50), 10);
        var executor = new CadWorkspaceToolExecutor(workspace);
        var folder = Directory.CreateTempSubdirectory("d2cad-dxf-");
        try
        {
            var path = Path.Combine(folder.FullName, "drawing.dxf");
            var exported = (await Execute(executor, "export_dxf", new { file_path = path })).GetProperty("result");
            Assert.True(exported.GetProperty("exported").GetBoolean());
            Assert.Equal(path, exported.GetProperty("file_path").GetString());
            Assert.Equal(source.DocumentId, exported.GetProperty("document_id").GetString());
            var written = File.ReadAllBytes(path);

            // An existing file is a conflict unless overwrite is explicit, and it is left untouched.
            drawing.AddLine(new(0, 10), new(100, 10));
            var conflict = await Execute(executor, "export_dxf", new { file_path = path }, success: false);
            Assert.Equal("file_conflict", conflict.GetProperty("code").GetString());
            Assert.True(conflict.GetProperty("current_revision").GetProperty("exists").GetBoolean());
            Assert.Equal(written.Length, conflict.GetProperty("current_revision").GetProperty("length").GetInt64());
            Assert.Equal(written, File.ReadAllBytes(path));
            await Execute(executor, "export_dxf", new { file_path = path, overwrite = true });
            Assert.NotEqual(written, File.ReadAllBytes(path));

            // The document's own file is never an export destination, even with overwrite.
            var own = Path.Combine(folder.FullName, "own.dxf");
            File.WriteAllText(own, "original");
            workspace.SetFilePath(source.DocumentId, own);
            var refused = await Execute(executor, "export_dxf", new { file_path = own, overwrite = true }, success: false);
            Assert.Contains("separate destination", refused.GetProperty("error").GetString());
            Assert.Equal("original", File.ReadAllText(own));

            var revision = (await Execute(executor, "get_file_revision", new { file_path = path })).GetProperty("result");
            Assert.True(revision.GetProperty("exists").GetBoolean());
            Assert.Equal(path, revision.GetProperty("file_path").GetString());
            Assert.Equal(new FileInfo(path).Length, revision.GetProperty("length").GetInt64());
            Assert.Equal(Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(path))),
                revision.GetProperty("sha256").GetString(), ignoreCase: true);
            var absent = Path.Combine(folder.FullName, "absent.dxf");
            var missing = (await Execute(executor, "get_file_revision", new { file_path = absent })).GetProperty("result");
            Assert.False(missing.GetProperty("exists").GetBoolean());
            Assert.Equal(0, missing.GetProperty("length").GetInt64());

            var opened = (await Execute(executor, "open_dxf", new { file_path = path })).GetProperty("result");
            Assert.Equal(3, opened.GetProperty("imported").GetInt32());
            var imported = workspace.GetRequiredDocument(opened.GetProperty("document").GetProperty("document_id").GetString()!);
            Assert.NotEqual(source.DocumentId, imported.DocumentId);
            Assert.Equal(3, imported.Session.CadEditor.Document.Entities.Count);
            Assert.True(imported.IsActive);

            // A missing or unreadable DXF opens nothing.
            await Execute(executor, "open_dxf", new { file_path = absent }, success: false);
            var broken = Path.Combine(folder.FullName, "broken.dxf");
            File.WriteAllText(broken, "not a drawing");
            await Execute(executor, "open_dxf", new { file_path = broken }, success: false);
            Assert.Equal(2, workspace.GetDocuments().Count);
        }
        finally
        {
            folder.Delete(recursive: true);
        }
    }

    [Fact]
    public async Task CompatibleCopyPassesExplicitDecisionsToTheHostAndReportsItsOutcome()
    {
        using var workspace = new HeadlessWorkspace();
        var document = workspace.CreateDocument("Copy");
        var executor = new CadWorkspaceToolExecutor(workspace);
        var folder = Directory.CreateTempSubdirectory("d2cad-copy-");
        try
        {
            var target = Path.Combine(folder.FullName, "copy.d2cad");
            var unavailable = await Execute(executor, "save_compatible_copy", new { file_path = target, allow_loss = true }, success: false);
            Assert.Contains("unavailable", unavailable.GetProperty("error").GetString());
            await Execute(executor, "save_compatible_copy", new { file_path = target }, success: false);
            await Execute(executor, "save_compatible_copy", new { file_path = target, allow_loss = false }, success: false);
            await Execute(executor, "save_compatible_copy", new { file_path = target, allow_loss = true, expected_sha256 = "AB" }, success: false);

            var calls = new List<(string Id, string Path, CadToolSaveOptions Options)>();
            workspace.CompatibleCopyHandler = (id, path, options, _) =>
            {
                calls.Add((id, path, options));
                return Task.FromResult(true);
            };
            var saved = await Execute(executor, "save_compatible_copy", new
            {
                file_path = target, allow_loss = true, overwrite = true, expected_sha256 = "AB"
            });
            Assert.True(saved.GetProperty("result").GetProperty("saved").GetBoolean());
            Assert.Equal((document.DocumentId, target, new CadToolSaveOptions(true, "AB", Interactive: false)), Assert.Single(calls));

            // A host conflict comes back with the revision the caller must inspect; the file is untouched.
            var existing = Path.Combine(folder.FullName, "existing.d2cad");
            File.WriteAllText(existing, "kept");
            workspace.CompatibleCopyHandler = (_, path, options, _) => options.Overwrite
                ? Task.FromResult(true)
                : Task.FromException<bool>(new CadFileConflictException(CadFileRevision.Capture(path)));
            var conflict = await Execute(executor, "save_compatible_copy", new { file_path = existing, allow_loss = true }, success: false);
            Assert.Equal("file_conflict", conflict.GetProperty("code").GetString());
            var current = conflict.GetProperty("current_revision");
            Assert.True(current.GetProperty("exists").GetBoolean());
            Assert.Equal(CadFileRevision.Capture(existing).Hash, current.GetProperty("sha256").GetString());
            Assert.Equal("kept", File.ReadAllText(existing));

            workspace.CompatibleCopyHandler = (_, _, _, _) => Task.FromResult(false);
            var incomplete = await Execute(executor, "save_compatible_copy", new { file_path = target, allow_loss = true }, success: false);
            Assert.Contains("did not complete", incomplete.GetProperty("error").GetString());
        }
        finally
        {
            folder.Delete(recursive: true);
        }
    }

    [Fact]
    public async Task ClearRecoveryCopiesRequiresConfirmationAndNamesTheSource()
    {
        using var workspace = new HeadlessWorkspace();
        workspace.CreateDocument("Recovery");
        var executor = new CadWorkspaceToolExecutor(workspace);
        await Execute(executor, "clear_recovery_copies", new { }, success: false);
        await Execute(executor, "clear_recovery_copies", new { confirm = false }, success: false);
        var unavailable = await Execute(executor, "clear_recovery_copies", new { confirm = true }, success: false);
        Assert.Contains("unavailable", unavailable.GetProperty("error").GetString());

        var cleared = new List<string?>();
        workspace.ClearRecoveryHandler = (source, _) =>
        {
            cleared.Add(source);
            return Task.CompletedTask;
        };
        var all = await Execute(executor, "clear_recovery_copies", new { confirm = true });
        Assert.True(all.GetProperty("result").GetProperty("cleared").GetBoolean());
        await Execute(executor, "clear_recovery_copies", new { confirm = true, source_document_id = "abandoned-tab" });
        Assert.Equal(new string?[] { null, "abandoned-tab" }, cleared);
    }
}
