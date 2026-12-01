using System.Globalization;
using CommunityToolkit.Mvvm.Input;
using Direct2dCad.Db;
using Direct2dCad.Db.Cad;
using Direct2dCad.Db.Geometry;
using Direct2dCad.IO;
using Direct2dCad.IO.Dxf;
using Direct2dCad.IO.Imaging;
using Direct2dCad.IO.Pdf;
using Direct2dCad.IO.Svg;
using Direct2dCad.Lang;
using Direct2dCad.Rendering;
using Direct2dCad.ViewModels.Localization;
using Direct2dCad.ViewModels.Services.Platform;
namespace Direct2dCad.ViewModels;

public partial class EditorTabViewModel
{
    private async Task<(string Path, CadFileRevision Expected)?> ResolveExportDestinationAsync(
        Func<string, string?> pickPath,
        string suggestedName)
    {
        var path = pickPath(suggestedName);
        if (path is null)
            return null;

        while (true)
        {
            if (!string.IsNullOrEmpty(CurrentFilePath) &&
                string.Equals(Path.GetFullPath(path), Path.GetFullPath(CurrentFilePath), StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidOperationException(CadUiText.Get("ExportSeparatePath"));
            }

            var expected = await Task.Run(() => CadFileRevision.Capture(path));
            if (!expected.Exists)
                return (path, expected);

            var choice = await _dialogService.ShowFileConflictDialogAsync(path);
            if (choice == CadFileConflictChoice.Cancel)
                return null;
            if (choice == CadFileConflictChoice.Overwrite)
                return (path, expected);

            path = pickPath(suggestedName);
            if (path is null)
                return null;
        }
    }

    private async Task<CadDocument> CreateExportSnapshotAsync(string operationTitle)
    {
        var editor = CadDocumentViewModel.CadEditor;
        var version = editor.DocumentChangeVersion;
        return await Operation.RunAsync(operationTitle, ct => new CadDocumentStorage().CreateIndependentSnapshotAsync(
            editor.Document,
            new(
                () => !_disposed && ReferenceEquals(editor, CadDocumentViewModel.CadEditor) && version == editor.DocumentChangeVersion,
                async c => await Task.Delay(1, c)),
            ct));
    }

    [RelayCommand]
    private async Task SaveCompressedCopyAsync()
    {
        if (IsCompatibilityReadOnly)
            return;
        try
        {
            var resolved = await ResolveExportDestinationAsync(
                _fileDialogService.ChooseCompatibleCopyPath,
                DocumentName + "-compressed");
            if (resolved is null)
                return;
            var (path, expected) = resolved.Value;
            var editor = CadDocumentViewModel.CadEditor;
            var version = editor.DocumentChangeVersion;
            await Operation.RunAsync(CadUiText.Get("SaveCompressedCopy"), ct => new CadDocumentStorage().SaveAsync(editor.Document, path,
                new(
                    () => !_disposed && ReferenceEquals(editor, CadDocumentViewModel.CadEditor) && version == editor.DocumentChangeVersion,
                    async c => await Task.Delay(1, c))
                { ExpectedDestination = expected, UpdateOrigin = false }, ct));
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            await _dialogService.ShowOrReplaceMessageDialogAsync(
                CadErrorMessages.Describe(CadFailedOperation.SaveCopy, ex), CadUiText.Get("SaveCompressedCopy"));
        }
    }

    [RelayCommand]
    private async Task ExportDxfAsync()
    {
        var path = _fileDialogService.ExportDxfFile(DocumentName);
        if (path is null)
            return;
        try
        {
            if (string.Equals(
                Path.GetFullPath(path), string.IsNullOrEmpty(CurrentFilePath) ? "" : Path.GetFullPath(CurrentFilePath), StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException(CadUiText.Get("ExportSeparatePath"));
            var snapshot = await CreateExportSnapshotAsync(CadUiText.Get("ExportDxf"));
            var storage = new CadDxfStorage();
            var losses = await Operation.RunAsync(CadUiText.Get("ExportDxf"), ct => Task.Run(() => storage.AnalyzeExport(snapshot, ct), ct));
            if (losses.Count > 0
                && !await _dialogService.ShowOrReplaceMessageDialogWithCancelAsync(
                    CadUiText.Get("DxfLossDescription") + Environment.NewLine + string.Join(Environment.NewLine, CadDxfReportText.Lines(losses)),
                    CadUiText.Get("ExportDxf")))
                return;
            var expected = await Task.Run(() => CadFileRevision.Capture(path));
            while (expected.Exists)
            {
                var choice = await _dialogService.ShowFileConflictDialogAsync(path);
                if (choice == CadFileConflictChoice.Cancel)
                    return;
                if (choice == CadFileConflictChoice.Overwrite)
                    break;
                path = _fileDialogService.ExportDxfFile(DocumentName);
                if (path is null)
                    return;
                if (!string.IsNullOrEmpty(CurrentFilePath)
                    && string.Equals(Path.GetFullPath(path), Path.GetFullPath(CurrentFilePath), StringComparison.OrdinalIgnoreCase))
                    throw new InvalidOperationException(CadUiText.Get("ExportSeparatePath"));
                expected = await Task.Run(() => CadFileRevision.Capture(path));
            }
            if (_disposed)
                return;
            await Operation.RunAsync(CadUiText.Get("ExportDxf"), ct => storage.ExportAsync(snapshot, path, true, expected, ct));
            _snackbarService.Enqueue(string.Format(CultureInfo.CurrentCulture, CadUiText.Get("ExportedFormat"), Path.GetFileName(path)));
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) { await CadErrorMessages.ShowAsync(_dialogService, CadFailedOperation.ExportDxf, ex); }
    }

    [RelayCommand]
    private async Task ExportSvgAsync()
    {
        try
        {
            var resolved = await ResolveExportDestinationAsync(_fileDialogService.ExportSvgFile, DocumentName);
            if (resolved is null)
                return;
            var (path, expected) = resolved.Value;
            var title = CadUiText.Get("ExportSvg");
            var snapshot = await CreateExportSnapshotAsync(title);
            if (_disposed)
                return;
            var options = new CadSvgExportOptions(LayoutId: CadDocumentViewModel.ActiveLayoutId);
            await Operation.RunAsync(title, ct => new CadSvgExporter().ExportToFileAsync(snapshot, path, options, expected, ct));
            _snackbarService.Enqueue(string.Format(CultureInfo.CurrentCulture, CadUiText.Get("ExportedFormat"), Path.GetFileName(path)));
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) { await CadErrorMessages.ShowAsync(_dialogService, CadFailedOperation.ExportSvg, ex); }
    }

    [RelayCommand]
    private async Task ExportPdfAsync()
    {
        try
        {
            var resolved = await ResolveExportDestinationAsync(_fileDialogService.ExportPdfFile, DocumentName);
            if (resolved is null)
                return;
            var (path, expected) = resolved.Value;
            var title = CadUiText.Get("ExportPdf");
            var snapshot = await CreateExportSnapshotAsync(title);
            if (_disposed)
                return;
            var options = new CadPdfExportOptions(LayoutId: CadDocumentViewModel.ActiveLayoutId);
            await Operation.RunAsync(title, ct => new CadPdfExporter().ExportToFileAsync(snapshot, path, options, expected, ct));
            _snackbarService.Enqueue(string.Format(CultureInfo.CurrentCulture, CadUiText.Get("ExportedFormat"), Path.GetFileName(path)));
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) { await CadErrorMessages.ShowAsync(_dialogService, CadFailedOperation.ExportPdf, ex); }
    }

    [RelayCommand]
    private async Task ExportPngAsync()
    {
        try
        {
            if (_viewCaptureService is null)
                throw new InvalidOperationException(CadUiText.Get("L10nErrorExportImageUnavailable"));
            var resolved = await ResolveExportDestinationAsync(_fileDialogService.ExportPngFile, DocumentName);
            if (resolved is null)
                return;
            var (path, expected) = resolved.Value;
            var title = CadUiText.Get("ExportPng");
            var layoutId = CadDocumentViewModel.ActiveLayoutId;
            var owner = CadDocumentViewModel.CadEditor.ActiveOwnerBlockId;
            var oleCallback = CadDocumentViewModel.CreatePrintRequest(DocumentName).OleDrawCallback;
            var snapshot = await CreateExportSnapshotAsync(title);
            if (_disposed)
                return;

            var bounds = ComputePngExportBounds(snapshot, layoutId, owner);
            const int targetLongestEdge = 2400;
            var aspect = bounds.Width / Math.Max(1e-6, bounds.Height);
            int pixelWidth;
            int pixelHeight;
            if (aspect >= 1.0)
            {
                pixelWidth = targetLongestEdge;
                pixelHeight = Math.Clamp((int)Math.Round(targetLongestEdge / aspect), 512, 4096);
            }
            else
            {
                pixelHeight = targetLongestEdge;
                pixelWidth = Math.Clamp((int)Math.Round(targetLongestEdge * aspect), 512, 4096);
            }

            var viewport = new CadViewport();
            viewport.SetSize(pixelWidth, pixelHeight);
            var scale = Math.Min(pixelWidth / Math.Max(1e-6, bounds.Width), pixelHeight / Math.Max(1e-6, bounds.Height));
            var center = bounds.Center;
            viewport.SetView(scale, new CadPointD(pixelWidth * 0.5 - center.X * scale, pixelHeight * 0.5 + center.Y * scale));

            var renderOptions = new CadRenderOptions
            {
                ActiveOwnerBlockId = owner,
                ActiveLayoutId = layoutId,
                ActiveLayoutViewportId = null,
                DrawGripHandles = false,
                DrawGrid = false,
                DrawOrigin = false,
                KeepStrokeWidthScreenConstant = false
            };

            var request = new CadViewCaptureRequest(snapshot, viewport, renderOptions, pixelWidth, pixelHeight, oleCallback);
            await Operation.RunAsync(title, async ct =>
            {
                var pngBytes = await _viewCaptureService.RenderHighResPngAsync(request, ct).ConfigureAwait(false);
                await CadPngWriter.WriteFileAtomicallyAsync(path, pngBytes, expected, ct).ConfigureAwait(false);
            });
            _snackbarService.Enqueue(string.Format(CultureInfo.CurrentCulture, CadUiText.Get("ExportedFormat"), Path.GetFileName(path)));
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) { await CadErrorMessages.ShowAsync(_dialogService, CadFailedOperation.ExportPng, ex); }
    }

    private static CadRectD ComputePngExportBounds(CadDocument snapshot, LayoutId? layoutId, BlockId owner)
    {
        if (layoutId is { } id && snapshot.TryGetLayout(id, out var layout) && layout is not null)
            return CadRectD.FromXYWH(0, 0, Math.Max(1.0, layout.PaperWidth), Math.Max(1.0, layout.PaperHeight));

        var bounds = CadRectD.Empty;
        foreach (var entity in snapshot.GetEntitiesInBlock(owner))
        {
            if (entity.IsErased || !entity.IsVisible)
                continue;
            if (snapshot.TryGetLayer(entity.LayerId, out var layer) && layer is { IsVisible: false })
                continue;
            var eb = entity.Bounds;
            if (!eb.IsEmpty && double.IsFinite(eb.MinX) && double.IsFinite(eb.MinY) && double.IsFinite(eb.MaxX) && double.IsFinite(eb.MaxY))
                bounds = bounds.Union(eb);
        }
        if (bounds.IsEmpty)
            return CadRectD.FromXYWH(0, 0, 100, 100);

        var pad = Math.Max(2.0, Math.Max(bounds.Width, bounds.Height) * 0.05);
        return CadRectD.FromLTRB(bounds.MinX - pad, bounds.MinY - pad, bounds.MaxX + pad, bounds.MaxY + pad);
    }
}
