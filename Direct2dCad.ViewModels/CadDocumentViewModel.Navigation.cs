using System.Globalization;
using Direct2dCad.Commands;
using Direct2dCad.Db;
using Direct2dCad.Db.Cad;
using Direct2dCad.Db.Data.Entities;
using Direct2dCad.Db.Geometry;
using Direct2dCad.Editor;
using Direct2dCad.Editor.Commands;
using Direct2dCad.Lang;
using Direct2dCad.Rendering;
using Direct2dCad.ViewModels.Enums;

namespace Direct2dCad.ViewModels;

public partial class CadDocumentViewModel
{
    /// <summary>Screen distance a pressed grip must travel before releasing the button commits the drag.</summary>
    internal const double GripDragCommitThreshold = 4.0;

    /// <summary>Zoom step used by the keyboard zoom gestures.</summary>
    internal const double KeyboardZoomFactor = 1.25;

    // Previous views ZOOM Previous keeps per space, as many as AutoCAD keeps per viewport.
    private const int MaximumViewHistoryEntries = 10;

    private CadPointD? _gripPressScreen;
    private CadCanvasToolMode? _lastRepeatableToolMode;
    // The views before each recorded view change, oldest first; entries of every space share the list.
    private readonly List<ViewHistoryState> _viewHistory = [];
    // The view each space was left at by its last recorded change, to recognise that view when the space is shown again.
    private readonly Dictionary<ViewHistorySpace, ViewHistoryView> _viewHistoryLastViews = [];
    // The space whose view the canvas shows, as far as the history knows; a new view model shows model space.
    private ViewHistorySpace? _viewHistoryEditorSpace = new(null, null, BlockId.ModelSpace);
    // The space of a wheel or keyboard zoom run that still extends its entry.
    private ViewHistorySpace? _viewHistoryZoomRun;
    private ViewHistoryState? _viewHistoryPanStart;

    /// <summary>The tool Enter re-activates on an idle canvas, if any.</summary>
    public CadCanvasToolMode? LastRepeatableToolMode => _lastRepeatableToolMode;

    /// <summary>Compact selection readout for the status bar; empty with nothing selected.</summary>
    public string SelectionCountDisplay
    {
        get
        {
            var count = CadEditor.Selection.EntityIds.Count;
            return count == 0
                ? string.Empty
                : string.Format(CultureInfo.CurrentCulture, CadUiText.Get("SelectionCountFormat"), count);
        }
    }

    private static bool IsRepeatableToolMode(CadCanvasToolMode mode) =>
        mode is not (CadCanvasToolMode.Select or CadCanvasToolMode.InsertBlock or CadCanvasToolMode.LayoutViewport);

    private void RememberRepeatableToolMode(CadCanvasToolMode mode)
    {
        if (IsRepeatableToolMode(mode))
            _lastRepeatableToolMode = mode;
    }

    /// <summary>Enter on an idle canvas repeats the last drawing or editing tool.</summary>
    private bool TryRepeatLastTool(out CadCanvasInteractionResult result)
    {
        result = CadCanvasInteractionResult.HandledOnly;
        if (!CanEditDocument || CadCanvasToolMode != CadCanvasToolMode.Select || IsGripEditing ||
            IsPastePreviewActive || IsPanning || _lastRepeatableToolMode is not { } last)
            return false;
        result = SetToolMode(last) with { Handled = true };
        return true;
    }

    /// <summary>Zooms the view about its center (or the active layout viewport about its center).</summary>
    public CadCanvasInteractionResult ZoomByFactor(double factor)
    {
        if (!double.IsFinite(factor) || factor <= 0)
            return CadCanvasInteractionResult.NotHandled;
        var viewport = CadEditor.Viewport;
        if (viewport.ViewWidth <= 1 || viewport.ViewHeight <= 1)
            return CadCanvasInteractionResult.HandledOnly;
        var center = new CadPointD(viewport.ViewWidth * 0.5, viewport.ViewHeight * 0.5);
        var before = CaptureViewHistoryState();
        if (TryGetActiveLayoutViewport(out var layout, out var layoutViewport))
        {
            if (layoutViewport.IsLocked || CadEditor.Document.IsReadOnly)
                return CadCanvasInteractionResult.HandledOnly;
            var paperCenter = layoutViewport.Bounds.Center;
            SetActiveLayoutViewportView(layout, layoutViewport,
                CadLayoutViewportFraming.ZoomAbout(layoutViewport, paperCenter, factor));
            RecordViewChange(before, zoomStep: true);
            RequestRender();
            return CadCanvasInteractionResult.HandledOnly;
        }

        CadEditor.Execute(new ZoomViewportCommand(center, factor));
        RecordViewChange(before, zoomStep: true);
        if (_currentMousePoint is { } pointer)
            UpdatePointerWorldStatus(pointer);
        RequestRender(
            CadRenderInvalidation.Full,
            drawGripHandles: true,
            updateHandleScene: CadEditor.Selection.EntityIds.Count <=
                               Direct2dCad.Rendering.Handles.CadHandleSceneBuildOptions.DefaultMaximumIndividualGripEntityCount);
        return CadCanvasInteractionResult.HandledOnly;
    }

    /// <summary>
    /// Applies a view to the active layout viewport. During MVIEW's view-adjust step the change joins the creation
    /// batch, so Esc can still undo the half-made viewport as a whole (undoing a batch stops at the first entry outside it).
    /// </summary>
    private void SetActiveLayoutViewportView(CadLayout layout, CadLayoutViewport viewport, CadLayoutViewportSnapshot target)
    {
        if (_layoutViewportCreation.IsAdjustingView)
            CadEditor.SetLayoutViewport(layout.Id, viewport.Id, target, _layoutViewportCreation.BatchId);
        else
            CadEditor.SetLayoutViewport(layout.Id, viewport.Id, target);
    }

    /// <summary>Frames the selected entities; unhandled with nothing selected.</summary>
    public CadCanvasInteractionResult ZoomToSelection()
    {
        if (IsLayoutViewportActive)
            return CadCanvasInteractionResult.NotHandled;
        var bounds = CadRectD.Empty;
        foreach (var entityId in CadEditor.Selection.EntityIds)
        {
            if (CadEditor.Document.TryGetEntity(entityId, out var entity) &&
                entity is { IsErased: false } &&
                !entity.Bounds.IsEmpty)
            {
                bounds = bounds.IsEmpty ? entity.Bounds : bounds.Union(entity.Bounds);
            }
        }
        if (bounds.IsEmpty)
            return CadCanvasInteractionResult.NotHandled;
        var viewport = CadEditor.Viewport;
        if (viewport.ViewWidth <= 1 || viewport.ViewHeight <= 1)
            return CadCanvasInteractionResult.HandledOnly;
        var before = CaptureViewHistoryState();
        FitBounds(bounds, 48);
        RecordViewChange(before);
        if (_currentMousePoint is { } pointer)
            UpdatePointerWorldStatus(pointer);
        RequestRender();
        PublishInteractionActivity(CadUiText.Get(LangKeys.ZoomSelection));
        return CadCanvasInteractionResult.HandledOnly;
    }

    /// <summary>
    /// Restores the view before the last view change in the current space (ZOOM Previous): fit, zoom object, a run of
    /// wheel or keyboard zoom steps, or a pan. Unlike the editor history it never touches the selection.
    /// </summary>
    /// <returns>False when the space has no previous view, or its layout viewport cannot change.</returns>
    internal bool RestorePreviousView()
    {
        if (CaptureViewHistoryState() is not { } current)
            return false;
        CadLayout? layout = null;
        CadLayoutViewport? layoutViewport = null;
        if (current.Space.ViewportId is not null &&
            (!TryGetActiveLayoutViewport(out layout, out layoutViewport) || layoutViewport.IsLocked || CadEditor.Document.IsReadOnly))
            return false;

        for (var index = _viewHistory.Count - 1; index >= 0; index--)
        {
            var entry = _viewHistory[index];
            if (entry.Space != current.Space)
                continue;
            _viewHistory.RemoveAt(index);
            // A document undo may already have brought a layout viewport back to this view.
            if (entry.View == current.View)
                continue;

            if (layout is not null && layoutViewport is not null)
            {
                SetActiveLayoutViewportView(layout, layoutViewport,
                    CadLayoutViewportSnapshot.From(layoutViewport) with { ModelCenter = entry.View.Center, Scale = entry.View.Scale });
                RequestRender();
            }
            else
            {
                CadEditor.Viewport.SetView(entry.View.Scale, entry.View.Center);
                _viewHistoryEditorSpace = current.Space;
                if (_currentMousePoint is { } pointer)
                    UpdatePointerWorldStatus(pointer);
                RequestRender(
                    CadRenderInvalidation.Full,
                    drawGripHandles: true,
                    updateHandleScene: CadEditor.Selection.EntityIds.Count <=
                                       Direct2dCad.Rendering.Handles.CadHandleSceneBuildOptions.DefaultMaximumIndividualGripEntityCount);
            }
            _viewHistoryLastViews[current.Space] = entry.View;
            _viewHistoryZoomRun = null;
            return true;
        }
        return false;
    }

    /// <summary>The space and view a view change starts from; null when no view applies.</summary>
    private ViewHistoryState? CaptureViewHistoryState()
    {
        if (TryGetActiveLayoutViewport(out var layout, out var layoutViewport))
            return new(new(layout.Id, layoutViewport.Id, BlockId.ModelSpace),
                new(layoutViewport.Scale, layoutViewport.ModelCenter));
        if (ActiveLayoutViewportId is not null)
            return null;
        var viewport = CadEditor.Viewport;
        return new(new(ActiveLayoutId, null, CadEditor.ActiveOwnerBlockId), new(viewport.Zoom, viewport.Offset));
    }

    /// <summary>
    /// Records the view <paramref name="before"/> a change that has just been applied. The paper, model and block
    /// spaces share one canvas view, so a view is recorded only when it is known to belong to its space: a space
    /// switch fits or restores the canvas starting from the previous space's view, which is never a previous view here.
    /// </summary>
    /// <param name="zoomStep">A wheel notch or zoom key: steps extend one entry until a click or another view change.</param>
    private void RecordViewChange(ViewHistoryState? before, bool zoomStep = false)
    {
        if (before is not { } previous)
            return;
        var space = previous.Space;
        if (CaptureViewHistoryState() is not { } current || current.Space != space)
        {
            _viewHistoryZoomRun = null;
            return;
        }

        var isCanvasView = space.ViewportId is null;
        var belongsToSpace = !isCanvasView || _viewHistoryEditorSpace == space ||
            _viewHistoryLastViews.TryGetValue(space, out var left) && left == previous.View;
        if (isCanvasView)
            _viewHistoryEditorSpace = space;
        if (current.View == previous.View)
            return;

        var extendsZoomRun = zoomStep && _viewHistoryZoomRun == space &&
            _viewHistoryLastViews.TryGetValue(space, out var runEnd) && runEnd == previous.View;
        if (belongsToSpace && !extendsZoomRun)
        {
            _viewHistory.Add(previous);
            var kept = 0;
            for (var index = _viewHistory.Count - 1; index >= 0; index--)
            {
                if (_viewHistory[index].Space == space && ++kept > MaximumViewHistoryEntries)
                {
                    _viewHistory.RemoveAt(index);
                    break;
                }
            }
            if (_viewHistory.Count > MaximumViewHistoryEntries * 8)
                _viewHistory.RemoveAt(0);
        }
        _viewHistoryLastViews[space] = current.View;
        _viewHistoryZoomRun = zoomStep ? space : null;
    }

    /// <summary>A click ends a run of wheel or keyboard zoom steps, so the next step starts a new previous view.</summary>
    private void EndViewHistoryZoomRun() => _viewHistoryZoomRun = null;

    /// <summary>
    /// A loaded drawing starts without previous views. Its canvas shows a placeholder view until the drawing is
    /// fitted, so that first fit is not a view change the user can go back to.
    /// </summary>
    private void ResetViewHistory()
    {
        _viewHistory.Clear();
        _viewHistoryLastViews.Clear();
        _viewHistoryZoomRun = null;
        _viewHistoryPanStart = null;
        _viewHistoryEditorSpace = null;
    }

    /// <summary>A space with its own view: the canvas of model space, a block or a paper layout, or a layout viewport.</summary>
    private readonly record struct ViewHistorySpace(LayoutId? LayoutId, LayoutViewportId? ViewportId, BlockId OwnerBlockId);

    /// <summary>Canvas zoom and offset, or a layout viewport's scale and model centre.</summary>
    private readonly record struct ViewHistoryView(double Scale, CadPointD Center);

    private readonly record struct ViewHistoryState(ViewHistorySpace Space, ViewHistoryView View);

    /// <summary>
    /// Model-space double-click: the first click selected the reference under the pointer, so a single
    /// selected editable block reference at the point opens its definition in the block editor.
    /// </summary>
    private bool TryEditBlockReferenceAt(CadPointD screen)
    {
        if (ActiveLayoutId is not null || CadEditor.Selection.EntityIds.Count != 1)
            return false;
        var entityId = CadEditor.Selection.EntityIds.First();
        if (!CadEditor.Document.TryGetEntity(entityId, out var entity) ||
            entity is not CadBlockReference reference ||
            !CadEntityAccessPolicy.IsEditable(CadEditor.Document, reference) ||
            !CadEditor.Document.TryGetBlock(reference.DefinitionBlockId, out var block) ||
            block is null || block.IsSystem || block.IsReadOnly)
            return false;

        var world = ScreenToWorld(screen, snapToGrid: false);
        var tolerance = Math.Max(ObjectSnapTolerance, 4) / Math.Max(InteractionZoom, 1e-9);
        if (!reference.Bounds.Inflate(tolerance, tolerance).Contains(world))
            return false;

        EditBlockDefinition(reference.DefinitionBlockId);
        return true;
    }
}
