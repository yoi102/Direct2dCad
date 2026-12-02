using System.Text.Json;
using Direct2dCad.Db;
using Direct2dCad.Db.Cad;
using Direct2dCad.Db.Cad.Settings;
using Direct2dCad.IO;
using Direct2dCad.IO.Dxf;
using Direct2dCad.IO.Imaging;
using Direct2dCad.IO.Pdf;
using Direct2dCad.IO.Svg;
namespace Direct2dCad.Application.Tools;

public sealed partial class CadWorkspaceToolExecutor
{
    /// <summary>An export snapshot of one document, and whether the drawing still matches it.</summary>
    private sealed record ExportSnapshot(CadToolWorkspaceDocument Document, string Path, CadDocument Snapshot, long Version, Func<bool> IsCurrent);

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

    private Task<string> ExportDxfAsync(JsonElement args, CancellationToken token) =>
        ExportSnapshotAsync(args, "DXF", async (export, ct) =>
        {
            var storage = new CadDxfStorage(); var losses = await Task.Run(() => storage.AnalyzeExport(export.Snapshot, ct), ct);
            // Nothing was written, so this is a failed call; reporting success would hide that the file does not exist.
            if (losses.Count > 0 && !OptionalBool(args, "allow_loss", false))
                return Direct2dCad.AI.Contracts.CadJson.Serialize(new
                {
                    success = false,
                    code = "export_loss_not_allowed",
                    error = $"DXF cannot hold {losses.Count} kind(s) of content in this drawing (see result.losses), so nothing was written. " +
                        "Call export_dxf again with allow_loss=true to export without them.",
                    result = new { exported = false, losses, document_id = export.Document.DocumentId, document_version = export.Version }
                });
            var expected = await CaptureExportDestinationAsync(args, export.Path, ct);
            if (!export.IsCurrent()) throw new CadSnapshotChangedException();
            await storage.ExportAsync(export.Snapshot, export.Path, true, expected, ct);
            return Success(new { exported = true, file_path = export.Path, losses, document_id = export.Document.DocumentId, document_version = export.Version });
        }, token);

    // Vector exports of the active space, as the Export SVG and Export PDF commands write them.
    private Task<string> ExportSvgAsync(JsonElement args, CancellationToken token)
    {
        var layoutId = ResolveDocument(args).Session.ActiveLayoutId;
        return ExportSnapshotAsync(args, "SVG", async (export, ct) =>
        {
            var expected = await CaptureExportDestinationAsync(args, export.Path, ct);
            if (!export.IsCurrent()) throw new CadSnapshotChangedException();
            await new CadSvgExporter().ExportToFileAsync(export.Snapshot, export.Path, new CadSvgExportOptions(LayoutId: layoutId), expected, ct);
            return ExportedResult(export, layoutId);
        }, token);
    }

    private Task<string> ExportPdfAsync(JsonElement args, CancellationToken token)
    {
        var layoutId = ResolveDocument(args).Session.ActiveLayoutId;
        return ExportSnapshotAsync(args, "PDF", async (export, ct) =>
        {
            var expected = await CaptureExportDestinationAsync(args, export.Path, ct);
            if (!export.IsCurrent()) throw new CadSnapshotChangedException();
            await new CadPdfExporter().ExportToFileAsync(export.Snapshot, export.Path, new CadPdfExportOptions(LayoutId: layoutId), expected, ct);
            return ExportedResult(export, layoutId);
        }, token);
    }

    // A raster needs the host's renderer; a host without one says so instead of failing inside the export. The path
    // is still checked first, as every path-taking tool refuses a network or device path before anything else.
    private Task<string> ExportPngAsync(JsonElement args, CancellationToken token)
    {
        _ = RequiredAbsolutePath(args, "file_path");
        if (!_workspace.SupportsPngExport)
            return Task.FromResult(Direct2dCad.AI.Contracts.CadJson.Serialize(new
            {
                success = false,
                code = "not_available",
                error = "export_png is not available in this host: PNG export needs the desktop application's renderer. " +
                    "Use export_svg or export_pdf for a vector export."
            }));
        var layoutId = ResolveDocument(args).Session.ActiveLayoutId;
        return ExportSnapshotAsync(args, "PNG", async (export, ct) =>
        {
            var expected = await CaptureExportDestinationAsync(args, export.Path, ct);
            var png = await _workspace.RenderPngExportAsync(export.Document.DocumentId, export.Snapshot, ct);
            if (!export.IsCurrent()) throw new CadSnapshotChangedException();
            await CadPngWriter.WriteFileAtomicallyAsync(export.Path, png, expected, ct);
            return ExportedResult(export, layoutId);
        }, token);
    }

    private static string ExportedResult(ExportSnapshot export, LayoutId? layoutId) => Success(new
    {
        exported = true,
        file_path = export.Path,
        space = layoutId is null ? "model_space" : "layout",
        layout_id = layoutId?.Value,
        document_id = export.Document.DocumentId,
        document_version = export.Version
    });

    /// <summary>
    /// The rules every export_* tool shares: an absolute destination other than the drawing's own file, and an
    /// independent snapshot taken under the host's long-operation boundary while the drawing stays unchanged.
    /// </summary>
    private async Task<string> ExportSnapshotAsync(JsonElement args, string title,
        Func<ExportSnapshot, CancellationToken, Task<string>> export, CancellationToken token)
    {
        var document = ResolveDocument(args); var path = RequiredAbsolutePath(args, "file_path");
        if (!string.IsNullOrEmpty(document.FilePath) &&
            string.Equals(path, Path.GetFullPath(document.FilePath), StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException("Export requires a separate destination.");
        var editor = document.Session.CadEditor; var version = editor.DocumentChangeVersion;
        bool Current() => !document.Session.IsDisposed && ReferenceEquals(editor, document.Session.CadEditor) && version == editor.DocumentChangeVersion;
        return await document.Host.RunAsync(title, async ct =>
        {
            var snapshot = await new CadDocumentStorage().CreateIndependentSnapshotAsync(editor.Document, new(Current, async c => await Task.Delay(1, c)), ct);
            return await export(new(document, path, snapshot, version, Current), ct);
        }, token);
    }

    /// <summary>
    /// An existing destination is a file conflict unless overwrite=true authorizes replacing it, and then only the
    /// revision captured here (or the one expected_sha256 names) may be replaced.
    /// </summary>
    private static async Task<CadFileRevision> CaptureExportDestinationAsync(JsonElement args, string path, CancellationToken token)
    {
        var overwrite = OptionalBool(args, "overwrite", false);
        var expectedSha256 = OptionalString(args, "expected_sha256");
        if (expectedSha256 is not null && !overwrite)
            throw new ArgumentException("expected_sha256 requires overwrite=true.");
        var expected = await CadToolFileRevision.CaptureAsync(path, token);
        if (expected.Exists && !overwrite) throw new CadFileConflictException(expected);
        if (expectedSha256 is not null && !string.Equals(expectedSha256, expected.Hash, StringComparison.OrdinalIgnoreCase))
            throw new CadFileConflictException(expected);
        return expected;
    }
}
