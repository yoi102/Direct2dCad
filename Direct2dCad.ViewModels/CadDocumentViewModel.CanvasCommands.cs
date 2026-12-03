using CommunityToolkit.Mvvm.Input;
using Direct2dCad.CommandLine;
using Direct2dCad.Commands;
using Direct2dCad.Db;
using Direct2dCad.Db.Cad;
using Direct2dCad.Db.Data.Entities;
using Direct2dCad.Db.Geometry;
using Direct2dCad.Editor;
using Direct2dCad.Editor.Commands;
using Direct2dCad.Lang;
using Direct2dCad.ViewModels.Enums;
using Direct2dCad.ViewModels.Services.Drawing;
using Direct2dCad.ViewModels.Services.Platform.Notifications;
using Direct2dCad.ViewModels.Services.Platform.Printing;

namespace Direct2dCad.ViewModels;

public partial class CadDocumentViewModel
{
    public CadCanvasInteractionResult Escape()
    {
        if (CadCanvasToolMode == CadCanvasToolMode.LayoutViewport)
        {
            var cancelledBatchId = _layoutViewportCreation.IsAdjustingView
                ? _layoutViewportCreation.BatchId
                : Guid.Empty;
            _layoutViewportCreation.Clear();
            if (cancelledBatchId != Guid.Empty)
                CadEditor.UndoBatch(cancelledBatchId);
            else if (IsLayoutViewportActive)
                ExitLayoutViewport();
        }
        CadCanvasToolMode = CadCanvasToolMode.Select;
        _insertBlockDefinitionId = null;
        ClearEditInteraction();
        ClearTransformInteraction();
        ClearMeasureInteraction();
        ClearMatchPropertiesInteraction();
        ClearBooleanInteraction();
        _dimensionAnchors.Clear();
        _reassociateDimension = null;
        _objectSnap.Clear();
        CadEditor.Selection.Clear();
        _lastCommandLineInputPoint = null;
        ClearInteractionState(clearClipboard: false);
        EndPan();
        RaiseInteractionStateChanged(clearBlockDefinitionSelection: true);
        PublishInteractionActivity(CadUiText.Get(LangKeys.InteractionCancelCurrent));
        return new CadCanvasInteractionResult(
            true,
            ReleaseMouseCapture: true,
            Cursor: CanvasCursor);
    }

    /// <summary>Cancels only the pointer gesture when capture is interrupted; confirmed drawing input survives.</summary>
    public CadCanvasInteractionResult CancelCapturedPointerGesture()
    {
        if (_disposed)
            return new CadCanvasInteractionResult(true, ReleaseMouseCapture: true, Cursor: CadCanvasCursorKind.Arrow);

        // Layout panning previews a document property. Capture loss must not commit it.
        var cancelledLayoutPan = _layoutPan.IsPanning;
        if (cancelledLayoutPan)
            _layoutPan.Cancel();
        EndPan();
        _selectionDrag.Clear();
        _gripPressScreen = null;
        if (_gripDrag.IsActive)
        {
            _gripDrag.Clear();
            _dynamicInputStep = null;
            OnPropertyChanged(nameof(IsGripEditing));
        }
        RaiseInteractionStateChanged();
        if (cancelledLayoutPan)
            RequestRender();
        else
            RequestOverlayRender(updateHandleScene: true);
        return new CadCanvasInteractionResult(true, ReleaseMouseCapture: true, Cursor: CanvasCursor);
    }

    public bool CanUndoCurrentDrawingStep => !IsGripEditing && !IsPastePreviewActive &&
        (_drawingState.GetPendingPointCount(CadCanvasToolMode) > 0 ||
         IsMeasureTool && _measurePoints.Count > 0 ||
         IsTransformTool && _transformBasePoint is not null);

    public bool CanCompletePointSequence => _drawingState.CanComplete(CadCanvasToolMode);

    public CadCanvasInteractionResult UndoCurrentDrawingStep()
    {
        if (TryUndoMeasureStep() || TryUndoTransformStep())
            return CadCanvasInteractionResult.HandledOnly;

        if (!CanUndoCurrentDrawingStep || !_drawingState.UndoLastPoint(CadCanvasToolMode))
        {
            StepInputError = CadUiText.Get("DrawingNoStepToUndo");
            return CadCanvasInteractionResult.NotHandled;
        }

        _lastCommandLineInputPoint = DrawingAnchor is { } anchor
            ? new CadCommandLinePoint(anchor.X, anchor.Y) : null;
        _dynamicInputStep = null;
        _objectSnap.Clear();
        StepInputError = "";
        RaiseInteractionStateChanged();
        RequestOverlayRender();
        PublishInteractionActivity(CadUiText.Get(LangKeys.InteractionUndoDrawingPoint));
        return CadCanvasInteractionResult.HandledOnly;
    }

    public void Undo()
    {
        if (IsBooleanTool) SetToolMode(CadCanvasToolMode.Select);
        EndDimensionPropertyEdit();
        CadEditor.Undo();
        // The change handler only runs while the canvas is attached, so check here as well.
        EnsureBlockInteractionStillValid();
        if (PruneEditTargets() || PruneTransformTargets() || PruneMatchPropertiesSource()) NotifyDrawingUx();
        RefreshDimensionContext(force: true);
    }

    public void Redo()
    {
        if (IsBooleanTool) SetToolMode(CadCanvasToolMode.Select);
        EndDimensionPropertyEdit();
        CadEditor.Redo();
        EnsureBlockInteractionStillValid();
        if (PruneEditTargets() || PruneTransformTargets() || PruneMatchPropertiesSource()) NotifyDrawingUx();
        RefreshDimensionContext(force: true);
    }

    [RelayCommand]
    public void FitToWindow()
    {
        var before = CaptureViewHistoryState();
        FitViewToContent();
        RecordViewChange(before);
    }

    private void FitViewToContent()
    {
        if (CadEditor.Viewport.ViewWidth <= 1 || CadEditor.Viewport.ViewHeight <= 1)
        {
            _fitToWindowPending = true;
            return;
        }

        _fitToWindowPending = false;
        if (TryGetActiveLayoutViewport(out var activeLayout, out var activeViewport))
        {
            if (activeViewport.IsLocked || CadEditor.Document.IsReadOnly)
                return;

            var (modelCenter, scale) = CadLayoutViewportFraming.FitModel(CadEditor.Document, activeViewport.Bounds);
            var target = CadLayoutViewportSnapshot.From(activeViewport) with { ModelCenter = modelCenter, Scale = scale };
            SetActiveLayoutViewportView(activeLayout, activeViewport, target);
            RequestRender();
            return;
        }

        if (ActiveLayoutId is { } layoutId &&
            CadEditor.Document.TryGetLayout(layoutId, out var layout) &&
            layout is not null)
        {
            FitBounds(layout.PaperBounds, 36);
            RequestRender();
            return;
        }

        CadEditor.Execute(new FitViewportCommand(ownerBlockId: CadEditor.ActiveOwnerBlockId));
        RequestRender();
    }

    public CadCanvasInteractionResult HandleDoubleClick(CadPointD screen)
    {
        if (!CanActivateDoubleClickObjectOrSpace)
            return CadCanvasInteractionResult.NotHandled;
        if (ActiveLayoutId is not { } layoutId)
            return TryEditBlockReferenceAt(screen)
                ? CadCanvasInteractionResult.HandledOnly
                : CadCanvasInteractionResult.NotHandled;

        var layout = CadEditor.Document.GetLayout(layoutId);
        var paperPoint = CadEditor.Viewport.ScreenToWorld(screen);
        if (ActiveLayoutViewportId is { } activeViewportId)
        {
            if (!layout.GetViewport(activeViewportId).Bounds.Contains(paperPoint))
            {
                ExitLayoutViewport();
                return CadCanvasInteractionResult.HandledOnly;
            }
            return CadCanvasInteractionResult.NotHandled;
        }

        var viewport = layout.Viewports
            .Where(item => item.IsVisible && item.Bounds.Contains(paperPoint))
            .LastOrDefault();
        if (viewport is null)
            return CadCanvasInteractionResult.NotHandled;

        ActivateLayoutViewport(viewport.Id);
        return CadCanvasInteractionResult.HandledOnly;
    }

    public CadCanvasInteractionResult DeleteSelection()
    {
        var entityIds = CadEditor.Selection.EntityIds
            .Where(entityId =>
                CadEditor.Document.TryGetEntity(entityId, out var entity) &&
                entity is not null &&
                CadEntityAccessPolicy.IsEditable(CadEditor.Document, entity))
            .ToArray();

        if (entityIds.Length == 0)
            return CadCanvasInteractionResult.NotHandled;

        CadEditor.DeleteEntities(entityIds);
        CadEditor.Selection.Clear();
        ClearInteractionState(clearClipboard: false, render: false);
        RaiseInteractionStateChanged();

        return new CadCanvasInteractionResult(
            true,
            ReleaseMouseCapture: true,
            Cursor: CanvasCursor);
    }

    public CadCanvasInteractionResult ClearSelection()
    {
        if (CadEditor.Selection.EntityIds.Count == 0)
            return CadCanvasInteractionResult.NotHandled;

        CadEditor.Selection.Clear();
        ClearInteractionState(clearClipboard: false, render: false);
        RaiseInteractionStateChanged();
        RequestOverlayRender(updateHandleScene: true);
        return CadCanvasInteractionResult.HandledOnly;
    }

    public CadCanvasInteractionResult OpenOleObjectAt(CadPointD screen)
    {
        if (!CanActivateDoubleClickObjectOrSpace)
            return CadCanvasInteractionResult.NotHandled;

        var world = ScreenToWorld(screen, snapToGrid: false);
        var queryBounds = CadRectD.FromCenter(world, 1e-6, 1e-6);
        var oleObject = CadEditor.SpatialIndex.Query(CadEditor.ActiveOwnerBlockId, queryBounds)
            .Select(entityId => CadEditor.Document.TryGetEntity(entityId, out var entity) ? entity : null)
            .OfType<CadOleObject>()
            .Where(entity =>
                CadEntityAccessPolicy.IsEditable(CadEditor.Document, entity) &&
                entity.OwnerBlockId.Equals(CadEditor.ActiveOwnerBlockId) &&
                entity.Bounds.Contains(world))
            .OrderByDescending(entity => CadEditor.Document.DocumentSettings.LayerDrawingPriority.GetPriority(entity.LayerId))
            .ThenByDescending(entity => entity.ZIndex)
            .ThenByDescending(entity => CadEditor.Document.GetEntityInsertionIndex(entity.Id))
            .ThenByDescending(entity => entity.Id.Value)
            .FirstOrDefault();

        if (oleObject is null)
            return CadCanvasInteractionResult.NotHandled;

        try
        {
            _oleSessions.BeginEdit(oleObject);
        }
        catch (Exception ex)
        {
            _snackbarService.Enqueue(ex.Message, level: CadMessageLevel.Error);
            return CadCanvasInteractionResult.HandledOnly;
        }

        return CadCanvasInteractionResult.HandledOnly;
    }

    public CadCanvasInteractionResult CompleteCurrentDrawing()
    {
        if (IsPastePreviewActive)
        {
            StepInputError = CadUiText.Get("PastePlacementPrompt");
            NotifyDrawingUx();
            return CadCanvasInteractionResult.HandledOnly;
        }
        if (_gripDrag.IsActive)
        {
            if (!SubmitDynamicInput()) { StepInputError = DynamicInputError; return CadCanvasInteractionResult.NotHandled; }
            StepInputError = "";
            return new CadCanvasInteractionResult(true, ReleaseMouseCapture: !_gripDrag.IsActive, Cursor: CanvasCursor);
        }
        if (IsDimensionTool)
        {
            if (_dimensionAnchors.Count > 0 || _reassociateDimension is not null)
            {
                StepInputError = DimensionPrompt;
                NotifyDrawingUx();
                return CadCanvasInteractionResult.HandledOnly;
            }
            SetToolMode(CadCanvasToolMode.Select);
            return CadCanvasInteractionResult.HandledOnly;
        }
        if (CompleteBooleanInteraction()) return CadCanvasInteractionResult.HandledOnly;
        if (CompleteEditInteraction()) return CadCanvasInteractionResult.HandledOnly;
        if (CompleteTransformInteraction()) return CadCanvasInteractionResult.HandledOnly;
        if (CompleteMeasureInteraction()) return CadCanvasInteractionResult.HandledOnly;
        if (CompleteMatchPropertiesInteraction()) return CadCanvasInteractionResult.HandledOnly;
        if (CadCanvasToolMode == CadCanvasToolMode.LayoutViewport)
        {
            CompleteLayoutViewportCreation();
            return CadCanvasInteractionResult.HandledOnly;
        }

        StepInputError = "";
        if (CreateDrawingClickHandler().CompleteCurrentDrawing())
        {
            StepInputError = "";
            NotifyDrawingUx();
            RequestOverlayRender();
            return CadCanvasInteractionResult.HandledOnly;
        }

        var minimum = CadDrawingSessionState.GetMinimumCompletionPointCount(CadCanvasToolMode);
        var missing = minimum - _drawingState.GetPendingPointCount(CadCanvasToolMode);
        if (missing > 0)
            StepInputError = string.Format(System.Globalization.CultureInfo.CurrentCulture,
                CadUiText.Get("DrawingMorePointsRequired"), missing);
        else if (string.IsNullOrEmpty(StepInputError))
            StepInputError = CadUiText.Get("DrawingCannotComplete");
        NotifyDrawingUx();
        return CadCanvasInteractionResult.NotHandled;
    }

    private void ClearInteractionState(bool clearClipboard, bool render = true)
    {
        if (IsPanning)
            EndPan();
        _drawingState.Clear();
        _selectionDrag.Clear();
        _selectionCycle.Clear();
        _gripDrag.Clear();
        _previewMouseWorld = null;
        // Callers such as DeleteSelection change the document without a canvas that sees the change.
        EnsureTransformTargetsCurrent();
        PruneMatchPropertiesSource();
        OnPropertyChanged(nameof(IsGripEditing));
        _paste.Clear(clearClipboard);
        OnPropertyChanged(nameof(IsPastePreviewActive));
        OnPropertyChanged(nameof(ActivePasteSnapshot));

        _overlayScenes.ClearTransientScene();

        if (render)
        {
            RequestOverlayRender(updateHandleScene: true);
        }
    }

    public CadPrintRequest CreatePrintRequest(string documentName)
    {
        var document = CadEditor.Document;
        if (ActiveLayoutId is not { } layoutId ||
            !document.TryGetLayout(layoutId, out var layout) ||
            layout is null)
        {
            var bounds = document.GetEntitiesInBlock(BlockId.ModelSpace).Where(e => !e.IsErased && e.IsVisible)
                .Aggregate(CadRectD.Empty, (b, e) => b.Union(e.Bounds));
            if (bounds.IsEmpty) bounds = CadRectD.FromXYWH(0, 0, 297, 210);
            if (bounds.Width < 1 || bounds.Height < 1) bounds = bounds.Inflate(1, 1);
            var a = CadEditor.Viewport.ScreenToWorld(new(0, 0));
            var b = CadEditor.Viewport.ScreenToWorld(new(CadEditor.Viewport.ViewWidth, CadEditor.Viewport.ViewHeight));
            return new(documentName, document, bounds, document.Layouts.Keys.First(), _oleSessions.Draw)
            { IsModelSpace = true, CurrentViewBounds = CadRectD.FromLTRB(Math.Min(a.X, b.X), Math.Min(a.Y, b.Y), Math.Max(a.X, b.X), Math.Max(a.Y, b.Y)) };
        }

        return new CadPrintRequest(
            documentName,
            document,
            layout.PaperBounds,
            layout.Id,
            _oleSessions.Draw);
    }

    private void FitBounds(CadRectD bounds, double padding)
    {
        var viewport = CadEditor.Viewport;
        var availableWidth = Math.Max(1, viewport.ViewWidth - padding * 2);
        var availableHeight = Math.Max(1, viewport.ViewHeight - padding * 2);
        var zoom = Math.Min(
            availableWidth / Math.Max(bounds.Width, 1),
            availableHeight / Math.Max(bounds.Height, 1));
        viewport.SetView(
            zoom,
            new CadPointD(
                viewport.ViewWidth * 0.5 - bounds.Center.X * zoom,
                viewport.ViewHeight * 0.5 + bounds.Center.Y * zoom));
    }

    private void ResolveModelFit(CadRectD viewportBounds, out CadPointD modelCenter, out double scale) =>
        (modelCenter, scale) = CadLayoutViewportFraming.FitModel(CadEditor.Document, viewportBounds);
}
