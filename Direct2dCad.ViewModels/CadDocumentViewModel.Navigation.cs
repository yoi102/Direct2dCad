using System.Globalization;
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

    private CadPointD? _gripPressScreen;
    private CadCanvasToolMode? _lastRepeatableToolMode;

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
        if (TryGetActiveLayoutViewport(out var layout, out var layoutViewport))
        {
            if (layoutViewport.IsLocked || CadEditor.Document.IsReadOnly)
                return CadCanvasInteractionResult.HandledOnly;
            var paperCenter = layoutViewport.Bounds.Center;
            CadEditor.SetLayoutViewport(layout.Id, layoutViewport.Id,
                CadLayoutViewportFraming.ZoomAbout(layoutViewport, paperCenter, factor));
            RequestRender();
            return CadCanvasInteractionResult.HandledOnly;
        }

        CadEditor.Execute(new ZoomViewportCommand(center, factor));
        if (_currentMousePoint is { } pointer)
            UpdatePointerWorldStatus(pointer);
        RequestRender(
            CadRenderInvalidation.Full,
            drawGripHandles: true,
            updateHandleScene: CadEditor.Selection.EntityIds.Count <=
                               Direct2dCad.Rendering.Handles.CadHandleSceneBuildOptions.DefaultMaximumIndividualGripEntityCount);
        return CadCanvasInteractionResult.HandledOnly;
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
        FitBounds(bounds, 48);
        if (_currentMousePoint is { } pointer)
            UpdatePointerWorldStatus(pointer);
        RequestRender();
        PublishInteractionActivity("Zoom to selection");
        return CadCanvasInteractionResult.HandledOnly;
    }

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
