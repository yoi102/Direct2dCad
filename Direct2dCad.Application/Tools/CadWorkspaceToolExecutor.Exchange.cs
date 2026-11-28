using System.Text.Json;
using Direct2dCad.Db.Cad.Settings;
using Direct2dCad.IO;
using Direct2dCad.IO.Dxf;
namespace Direct2dCad.Application.Tools;

public sealed partial class CadWorkspaceToolExecutor
{
    private async Task<string> OpenDxfAsync(JsonElement args, CancellationToken token)
    {
        CadUnit? unit = args.TryGetProperty("source_unit", out var value) ? Enum.Parse<CadUnit>(value.GetString()!, true) : null;
        var result = await new CadDxfStorage().ImportAsync(RequiredAbsolutePath(args, "file_path"), unit, token);
        token.ThrowIfCancellationRequested();
        var document = _workspace.CreateDocument(result.Document.Name); document.Host.Load(result.Document, string.Empty);
        _defaultDocumentId = document.DocumentId;
        return Success(
            new { document = DocumentDto(_workspace.GetRequiredDocument(document.DocumentId)), imported = result.Imported, unsupported = result.Unsupported });
    }
    private async Task<string> ExportDxfAsync(JsonElement args, CancellationToken token)
    {
        var document = ResolveDocument(args); var path = RequiredAbsolutePath(args, "file_path");
        if (!string.IsNullOrEmpty(document.FilePath) &&
            string.Equals(path, Path.GetFullPath(document.FilePath), StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException("Export requires a separate destination.");
        var editor = document.Session.CadEditor; var version = editor.DocumentChangeVersion;
        bool Current() => !document.Session.IsDisposed && ReferenceEquals(editor, document.Session.CadEditor) && version == editor.DocumentChangeVersion;
        return await document.Host.RunAsync("DXF", async ct =>
        {
            var snapshot = await new CadDocumentStorage().CreateIndependentSnapshotAsync(editor.Document, new(Current, async c => await Task.Delay(1, c)), ct);
            var storage = new CadDxfStorage(); var losses = await Task.Run(() => storage.AnalyzeExport(snapshot, ct), ct);
            // Nothing was written, so this is a failed call; reporting success would hide that the file does not exist.
            if (losses.Count > 0 && !OptionalBool(args, "allow_loss", false))
                return Direct2dCad.AI.Contracts.CadJson.Serialize(new
                {
                    success = false,
                    code = "export_loss_not_allowed",
                    error = $"DXF cannot hold {losses.Count} kind(s) of content in this drawing (see result.losses), so nothing was written. " +
                        "Call export_dxf again with allow_loss=true to export without them.",
                    result = new { exported = false, losses, document_id = document.DocumentId, document_version = version }
                });
            var overwrite = OptionalBool(args, "overwrite", false);
            var expectedSha256 = OptionalString(args, "expected_sha256");
            if (expectedSha256 is not null && !overwrite)
                throw new ArgumentException("expected_sha256 requires overwrite=true.");
            var expected = await CadToolFileRevision.CaptureAsync(path, ct);
            if (expected.Exists && !overwrite) throw new CadFileConflictException(expected);
            if (expectedSha256 is not null && !string.Equals(expectedSha256, expected.Hash, StringComparison.OrdinalIgnoreCase))
                throw new CadFileConflictException(expected);
            if (!Current()) throw new CadSnapshotChangedException();
            await storage.ExportAsync(snapshot, path, true, expected, ct);
            return Success(new { exported = true, file_path = path, losses, document_id = document.DocumentId, document_version = version });
        }, token);
    }
}
