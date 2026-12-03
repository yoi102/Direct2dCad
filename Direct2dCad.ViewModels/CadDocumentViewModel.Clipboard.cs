using System.Globalization;
using Direct2dCad.Commands.Clipboard;
using Direct2dCad.Db;
using Direct2dCad.Db.Cad;
using Direct2dCad.Db.Data.Entities;
using Direct2dCad.Db.Geometry;
using Direct2dCad.Editor;
using Direct2dCad.Lang;
using Direct2dCad.Rendering.Transient;
using Direct2dCad.ViewModels.Enums;
using Direct2dCad.ViewModels.Services.Interactions;
using Direct2dCad.ViewModels.Services.Platform;
using Direct2dCad.ViewModels.Services.Platform.Notifications;

namespace Direct2dCad.ViewModels;

public partial class CadDocumentViewModel
{
    public CadClipboardSnapshot? CopySelection()
    {
        var snapshot = _paste.Copy(CreateClipboardInteractionService());
        if (snapshot is null)
            return null;

        var blockReferenceCount = snapshot.Items.Count(item => item.Entity is CadBlockReferenceClipboardSnapshot);
        var blockDetails = blockReferenceCount > 0
            ? CadUiText.Format(LangKeys.InteractionCopyBlockDetailsFormat, blockReferenceCount, snapshot.BlockDefinitions.Count)
            : string.Empty;
        PublishInteractionActivity(
            CadUiText.Format(LangKeys.InteractionCopySelectionFormat, snapshot.Items.Count, blockDetails));
        return snapshot;
    }

    public CadCanvasInteractionResult BeginPastePreview()
    {
        if (!_paste.BeginPreview(CreateClipboardInteractionService()))
            return CadCanvasInteractionResult.NotHandled;

        return BeginPastePreviewCore();
    }

    public CadCanvasInteractionResult BeginClipboardPastePreview()
    {
        if (_paste.HasUserCopySnapshot)
            return BeginPastePreview();

        var readFailureReported = false;
        var oleObject = ReadClipboard(_oleSessions.LoadFromClipboard, ref readFailureReported);
        if (oleObject is not null)
        {
            _paste.SetSnapshot(CreateOleObjectClipboardSnapshot(oleObject));
            return BeginPastePreviewCore();
        }

        var image = ReadClipboard(_imageImportService.LoadFromClipboard, ref readFailureReported);
        if (image is not null)
        {
            _paste.SetSnapshot(CreateImageClipboardSnapshot(image));
            return BeginPastePreviewCore();
        }

        var text = ReadClipboard(_clipboardTextService.LoadFromClipboard, ref readFailureReported);
        if (text is not null)
        {
            DrawingDefaults.Text = text;
            return SetToolMode(CadCanvasToolMode.Text);
        }

        return BeginPastePreview();
    }

    /// <summary>
    /// Reads one clipboard format. A busy clipboard or damaged content is reported once per paste and the
    /// next format is tried; any other exception is a defect and is not hidden.
    /// </summary>
    private T? ReadClipboard<T>(Func<T?> read, ref bool failureReported) where T : class
    {
        try
        {
            return read();
        }
        catch (Exception exception) when (IsClipboardReadFailure(exception))
        {
            if (!failureReported)
            {
                failureReported = true;
                _snackbarService.Enqueue(
                    string.Format(CultureInfo.CurrentUICulture, CadUiText.Get("LowerClipboardReadFailed"), exception.Message),
                    level: CadMessageLevel.Warning);
            }
            return null;
        }
    }

    // The platform clipboard reports a busy or unavailable clipboard as COM/external or invalid-operation
    // errors (a disposed OLE host is an ObjectDisposedException), and damaged or unsupported content as
    // I/O, format, data or argument errors from the decoders and the OLE payload reader.
    private static bool IsClipboardReadFailure(Exception exception) => exception is
        System.Runtime.InteropServices.ExternalException or InvalidOperationException or IOException or
        InvalidDataException or FormatException or NotSupportedException or ArgumentException or
        UnauthorizedAccessException or System.Runtime.Serialization.SerializationException;

    private void CommitPaste(CadPointD screen)
        => CommitPasteWorldPoint(ScreenToWorld(screen, snapToGrid: true));

    private bool CommitPasteWorldPoint(CadPointD target)
    {
        if (!EnsureLayerAcceptsEntities(PasteTargetLayerId))
            return false;

        IReadOnlyList<EntityId> createdIds;
        try
        {
            createdIds = _paste.Commit(
                CreateClipboardInteractionService(),
                target,
                PasteTargetLayerId);
        }
        catch (InvalidOperationException ex)
        {
            // For example a block pasted into its own definition. The paste is atomic, so the
            // document is unchanged; report it and keep the preview for another try or Escape.
            _snackbarService.Enqueue(ex.Message, level: CadMessageLevel.Error);
            return false;
        }
        if (createdIds.Count > 0)
        {
            CadEditor.Selection.Replace(createdIds.Where(entityId =>
                CadEditor.Document.TryGetEntity(entityId, out var entity) &&
                entity is not null &&
                CanSelectEntity(entity)));
            RaiseInteractionStateChanged();
        }

        OnPropertyChanged(nameof(IsPastePreviewActive));
        OnPropertyChanged(nameof(ActivePasteSnapshot));
        RequestOverlayRender(updateHandleScene: true);
        return createdIds.Count > 0;
    }

    private CadCanvasInteractionResult BeginPastePreviewCore()
    {
        _layerChoice.PasteTargetLayerId = ResolveExistingDrawingLayerId(DrawingLayerId);
        _drawingState.Clear();
        _selectionDrag.Clear();
        OnPropertyChanged(nameof(PasteTargetLayerId));
        OnPropertyChanged(nameof(IsPastePreviewActive));
        OnPropertyChanged(nameof(ActivePasteSnapshot));
        RaiseInteractionStateChanged();
        PublishInteractionActivity(CadUiText.Get(LangKeys.InteractionBeginPaste));
        RequestOverlayRender();
        return new CadCanvasInteractionResult(true, Cursor: CanvasCursor);
    }

    private void AddPastePreview(List<CadTransientItem> items, CadPointD mouseWorld)
    {
        if (!_paste.IsPreviewActive)
            return;

        _paste.AddPreview(CreateClipboardInteractionService(), items, mouseWorld, PasteTargetLayerId);
    }

    private CadClipboardInteractionService CreateClipboardInteractionService()
    {
        return new CadClipboardInteractionService(CadEditor);
    }

    private CadClipboardSnapshot CreateImageClipboardSnapshot(CadImageImportData image)
    {
        var layer = ResolveDrawingLayer();
        var bounds = CreateClipboardImageBounds(image);
        var state = new CadEntityStateClipboardSnapshot(
            image.SourceName,
            null,
            ColorSource: CadColorSource.ByLayer,
            UseLayerLineWeight: true,
            IsVisible: true,
            IsLocked: false,
            CadStrokeStyle.Default,
            ZIndex: 0);
        var item = new CadClipboardEntityItem(
            new CadImageClipboardSnapshot(
                state,
                bounds,
                image.PixelWidth,
                image.PixelHeight,
                image.Stride,
                image.Pixels,
                image.ContentType,
                image.SourceName),
            new CadLayerClipboardSnapshot(
                layer.Name,
                layer.Color,
                layer.LineWeight,
                layer.IsVisible,
                layer.IsLocked,
                layer.IsFrozen),
            GraphicStyle: null,
            FillStyle: null,
            TextStyle: null);

        return new CadClipboardSnapshot([item], bounds.Center, bounds);
    }

    private CadClipboardSnapshot CreateOleObjectClipboardSnapshot(CadOleImportData oleObject)
    {
        var layer = ResolveDrawingLayer();
        var bounds = CreateClipboardOleObjectBounds(oleObject);
        var state = new CadEntityStateClipboardSnapshot(
            oleObject.SourceName,
            null,
            ColorSource: CadColorSource.ByLayer,
            UseLayerLineWeight: true,
            IsVisible: true,
            IsLocked: false,
            CadStrokeStyle.Default,
            ZIndex: 0);
        var item = new CadClipboardEntityItem(
            new CadOleObjectClipboardSnapshot(
                state,
                bounds,
                oleObject.OleBytes,
                oleObject.ContentType,
                oleObject.SourceName,
                Guid.NewGuid()),
            new CadLayerClipboardSnapshot(
                layer.Name,
                layer.Color,
                layer.LineWeight,
                layer.IsVisible,
                layer.IsLocked,
                layer.IsFrozen),
            GraphicStyle: null,
            FillStyle: null,
            TextStyle: null);

        return new CadClipboardSnapshot([item], bounds.Center, bounds);
    }

    private CadRectD CreateClipboardImageBounds(CadImageImportData image)
    {
        var maxPixelSide = Math.Max(Math.Max(image.PixelWidth, image.PixelHeight), 1);
        var visible = InteractionViewport.VisibleWorldBounds;
        var maxWorldSide = visible.IsEmpty
            ? Math.Max(maxPixelSide, 1)
            : Math.Max(Math.Min(visible.Width, visible.Height) * 0.35, 1.0);
        // Grow the whole picture until its short side reaches the 1 mm minimum; raising each side on
        // its own would stretch a small or zoomed-in image into a square.
        var minPixelSide = Math.Max(Math.Min(image.PixelWidth, image.PixelHeight), 1);
        var scale = Math.Max(maxWorldSide / maxPixelSide, 1.0 / minPixelSide);
        var width = Math.Max(image.PixelWidth * scale, 1.0);
        var height = Math.Max(image.PixelHeight * scale, 1.0);

        return CadRectD.FromCenter(CadPointD.Origin, width, height);
    }

    private CadRectD CreateClipboardOleObjectBounds(CadOleImportData oleObject)
    {
        var aspectRatio = oleObject.NaturalAspectRatio > 0 &&
                          !double.IsNaN(oleObject.NaturalAspectRatio) &&
                          !double.IsInfinity(oleObject.NaturalAspectRatio)
            ? oleObject.NaturalAspectRatio
            : 4.0 / 3.0;
        var visible = InteractionViewport.VisibleWorldBounds;
        var maxWorldSide = visible.IsEmpty
            ? 100.0
            : Math.Max(Math.Min(visible.Width, visible.Height) * 0.35, 1.0);
        var width = aspectRatio >= 1.0 ? maxWorldSide : maxWorldSide * aspectRatio;
        var height = aspectRatio >= 1.0 ? maxWorldSide / aspectRatio : maxWorldSide;

        return CadRectD.FromCenter(CadPointD.Origin, width, height);
    }
}
