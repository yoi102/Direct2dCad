using System.Globalization;
using CommunityToolkit.Mvvm.Input;
using Direct2dCad.Db;
using Direct2dCad.Db.Cad;
using Direct2dCad.Db.Geometry;
using Direct2dCad.IO;
using Direct2dCad.IO.Dxf;
using Direct2dCad.IO.Export;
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
        Func<string, Task<string?>> pickPath,
        string suggestedName)
    {
        var path = await pickPath(suggestedName);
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

            path = await pickPath(suggestedName);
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
                async c => await Task.Delay(1, c))
            {
                // Each yield waits for the next timer tick (about 15 ms on Windows), so 4 ms slices spent two thirds
                // of the capture waiting (0.95 s of 1.45 s at 1M entities). One frame of work per yield keeps the
                // progress surface responsive and cuts the waiting to 0.38 s.
                MaximumSliceDuration = TimeSpan.FromMilliseconds(16)
            },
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
                _fileDialogService.ChooseCompatibleCopyPathAsync,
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
            await _fileDialogService.NotifyFileWrittenAsync(path, Path.GetFileName(path), "application/octet-stream");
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
        var path = await _fileDialogService.ExportDxfFileAsync(DocumentName);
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
                path = await _fileDialogService.ExportDxfFileAsync(DocumentName);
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
            await _fileDialogService.NotifyFileWrittenAsync(path, Path.GetFileName(path), "application/dxf");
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
            var resolved = await ResolveExportDestinationAsync(_fileDialogService.ExportSvgFileAsync, DocumentName);
            if (resolved is null)
                return;
            var (path, expected) = resolved.Value;
            var title = CadUiText.Get("ExportSvg");
            var snapshot = await CreateExportSnapshotAsync(title);
            if (_disposed)
                return;
            var options = CreateSvgExportOptions();
            var report = await Operation.RunAsync(title, ct => new CadSvgExporter().ExportToFileAsync(snapshot, path, options, expected, ct));
            await _fileDialogService.NotifyFileWrittenAsync(path, Path.GetFileName(path), "image/svg+xml");
            await ShowExportLossesAsync(report, title);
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
            var resolved = await ResolveExportDestinationAsync(_fileDialogService.ExportPdfFileAsync, DocumentName);
            if (resolved is null)
                return;
            var (path, expected) = resolved.Value;
            var title = CadUiText.Get("ExportPdf");
            var snapshot = await CreateExportSnapshotAsync(title);
            if (_disposed)
                return;
            var options = CreatePdfExportOptions();
            var report = await Operation.RunAsync(title, ct => new CadPdfExporter().ExportToFileAsync(snapshot, path, options, expected, ct));
            await _fileDialogService.NotifyFileWrittenAsync(path, Path.GetFileName(path), "application/pdf");
            await ShowExportLossesAsync(report, title);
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
            var resolved = await ResolveExportDestinationAsync(_fileDialogService.ExportPngFileAsync, DocumentName);
            if (resolved is null)
                return;
            var (path, expected) = resolved.Value;
            var title = CadUiText.Get("ExportPng");
            var (layoutId, owner) = ResolveExportSpace();
            var oleCallback = CadDocumentViewModel.CreatePrintRequest(DocumentName).OleDrawCallback;
            var snapshot = await CreateExportSnapshotAsync(title);
            if (_disposed)
                return;

            var request = CreatePngExportRequest(snapshot, layoutId, owner, oleCallback);
            await Operation.RunAsync(title, async ct =>
            {
                var pngBytes = await _viewCaptureService.RenderHighResPngAsync(request, ct).ConfigureAwait(false);
                await CadPngWriter.WriteFileAtomicallyAsync(path, pngBytes, expected, ct).ConfigureAwait(false);
            });
            await _fileDialogService.NotifyFileWrittenAsync(path, Path.GetFileName(path), "image/png");
            _snackbarService.Enqueue(string.Format(CultureInfo.CurrentCulture, CadUiText.Get("ExportedFormat"), Path.GetFileName(path)));
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) { await CadErrorMessages.ShowAsync(_dialogService, CadFailedOperation.ExportPng, ex); }
    }

    /// <summary>
    /// What the user is looking at, which all three image exports (SVG, PDF and PNG) export: the active layout, or
    /// else the active owner block, which is model space or the block definition being edited.
    /// </summary>
    internal (LayoutId? LayoutId, BlockId OwnerBlockId) ResolveExportSpace() =>
        (CadDocumentViewModel.ActiveLayoutId, CadDocumentViewModel.CadEditor.ActiveOwnerBlockId);

    /// <summary>The options of Export SVG; the export_svg tool exports with the same ones.</summary>
    internal CadSvgExportOptions CreateSvgExportOptions() => CreateSvgExportOptions(ResolveExportSpace(), CreateOleRasterizer());

    /// <summary>The options of Export PDF; the export_pdf tool exports with the same ones.</summary>
    internal CadPdfExportOptions CreatePdfExportOptions() => CreatePdfExportOptions(ResolveExportSpace(), CreateOleRasterizer());

    internal static CadSvgExportOptions CreateSvgExportOptions(
        (LayoutId? LayoutId, BlockId OwnerBlockId) space,
        CadExportOleRasterizer? oleRasterizer) =>
        new(LayoutId: space.LayoutId)
        {
            OwnerBlockId = space.LayoutId is null ? space.OwnerBlockId : BlockId.ModelSpace,
            OleRasterizer = oleRasterizer
        };

    internal static CadPdfExportOptions CreatePdfExportOptions(
        (LayoutId? LayoutId, BlockId OwnerBlockId) space,
        CadExportOleRasterizer? oleRasterizer) =>
        new(LayoutId: space.LayoutId)
        {
            OwnerBlockId = space.LayoutId is null ? space.OwnerBlockId : BlockId.ModelSpace,
            OleRasterizer = oleRasterizer
        };

    private CadExportOleRasterizer? CreateOleRasterizer() =>
        CreateOleRasterizer(CadDocumentViewModel.CreatePrintRequest(DocumentName).OleDrawCallback);

    /// <summary>
    /// Draws OLE content for the vector exports through the same OLE host the screen and print use, in tiles of at
    /// most 1024 pixels as print requests them. Null when any tile fails, so the exporter draws the frame instead.
    /// </summary>
    internal static CadExportOleRasterizer? CreateOleRasterizer(CadOleRenderCallback? draw)
    {
        if (draw is null)
            return null;
        return (ole, width, height) =>
        {
            const int tileSide = 1024;
            var stride = checked(width * 4);
            var pixels = new byte[checked(stride * height)];
            for (var y = 0; y < height; y += tileSide)
            {
                var tileHeight = Math.Min(tileSide, height - y);
                for (var x = 0; x < width; x += tileSide)
                {
                    var tileWidth = Math.Min(tileSide, width - x);
                    var tile = draw(new CadOleRenderRequest(
                        CadOleRenderKey.ForEntity(ole.Id), ole.OleMemory, width, height, x, y, tileWidth, tileHeight));
                    if (tile is null ||
                        tile.PixelWidth != tileWidth ||
                        tile.PixelHeight != tileHeight ||
                        tile.Stride < tileWidth * 4 ||
                        tile.Pixels.Length < (long)tile.Stride * (tileHeight - 1) + tileWidth * 4)
                    {
                        return null;
                    }
                    for (var row = 0; row < tileHeight; row++)
                        Buffer.BlockCopy(tile.Pixels, row * tile.Stride, pixels, (y + row) * stride + x * 4, tileWidth * 4);
                }
            }
            return new CadExportRaster(width, height, stride, pixels);
        };
    }

    private async Task ShowExportLossesAsync(CadExportReport report, string title)
    {
        if (report.Losses.Count == 0)
            return;
        await _dialogService.ShowOrReplaceMessageDialogAsync(
            CadUiText.Get("VectorExportLossDescription") + Environment.NewLine +
            string.Join(Environment.NewLine, CadDxfReportText.Lines(report.Losses)),
            title);
    }

    /// <summary>The render request of Export PNG; the export_png tool renders through the same one.</summary>
    internal static CadViewCaptureRequest CreatePngExportRequest(
        CadDocument snapshot,
        LayoutId? layoutId,
        BlockId owner,
        CadOleRenderCallback? oleCallback)
    {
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

        return new CadViewCaptureRequest(snapshot, viewport, renderOptions, pixelWidth, pixelHeight, oleCallback);
    }

    /// <summary>The PNG covers the same content as the SVG and PDF exports: what is drawn, frozen layers left out.</summary>
    internal static CadRectD ComputePngExportBounds(CadDocument snapshot, LayoutId? layoutId, BlockId owner)
    {
        if (layoutId is { } id && snapshot.TryGetLayout(id, out var layout) && layout is not null)
            return CadRectD.FromXYWH(0, 0, Math.Max(1.0, layout.PaperWidth), Math.Max(1.0, layout.PaperHeight));

        var bounds = CadExportContent.ComputeBounds(snapshot, owner);
        if (bounds.IsEmpty)
            return CadRectD.FromXYWH(0, 0, 100, 100);

        var pad = Math.Max(2.0, Math.Max(bounds.Width, bounds.Height) * 0.05);
        return CadRectD.FromLTRB(bounds.MinX - pad, bounds.MinY - pad, bounds.MaxX + pad, bounds.MaxY + pad);
    }
}
