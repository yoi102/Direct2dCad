using Direct2dCad.Db;
using Direct2dCad.Db.Cad;
using Direct2dCad.Db.Geometry;
using Direct2dCad.Editor;
using Direct2dCad.Rendering;
using Direct2dCad.ViewModels.Enums;
using Direct2dCad.ViewModels.Services.Snapping;

namespace Direct2dCad.ViewModels;

public partial class CadDocumentViewModel
{
    // The active layout viewport the user edits model space through, or null in model or paper space.
    private CadLayoutViewport? InteractionLayoutViewport =>
        TryGetActiveLayoutViewport(out _, out var viewport) ? viewport : null;

    private double InteractionZoom =>
        CadInteractionViewportMapper.Zoom(CadEditor.Viewport, InteractionLayoutViewport);

    private CadViewport InteractionViewport =>
        _interactionViewports.Viewport(CadEditor.Viewport, InteractionLayoutViewport);

    private CadPointD ScreenToWorld(CadPointD screen) =>
        CadInteractionViewportMapper.ScreenToWorld(CadEditor.Viewport, InteractionLayoutViewport, screen);

    private CadPointD WorldToScreen(CadPointD world) =>
        CadInteractionViewportMapper.WorldToScreen(CadEditor.Viewport, InteractionLayoutViewport, world);

    private CadPointD ScreenToWorld(CadPointD screen, bool snapToGrid)
    {
        var world = ScreenToWorld(screen);
        return snapToGrid ? SnapWorld(world) : world;
    }

    private CadPointD ScreenToSnappedWorld(CadPointD screen)
    {
        return ScreenToWorld(screen, snapToGrid: true);
    }

    private IReadOnlyList<EntityId> QueryEntityBounds(
        BlockId ownerBlockId,
        CadRectD bounds)
    {
        return CadEditor.SpatialIndex.Query(ownerBlockId, bounds);
    }

    private void QueryEntityBounds(
        BlockId ownerBlockId,
        CadRectD bounds,
        List<EntityId> destination)
    {
        CadEditor.SpatialIndex.Query(ownerBlockId, bounds, destination);
    }

    private void RefreshPointerWorldStatus()
    {
        if (_currentMousePoint is { } screen)
            UpdatePointerWorldStatus(screen);
    }

    private void UpdatePointerWorldStatus(CadPointD screen)
    {
        var world = ScreenToWorld(screen, snapToGrid: true);
        UpdateDynamicInputPointer(IsCurveEditTool ? ScreenToWorld(screen, snapToGrid: false) : world);
        CurrentPointerWorldX = world.X;
        CurrentPointerWorldY = world.Y;
    }

    private CadPointD SnapWorld(CadPointD world)
    {
        var grip = _gripDrag.ActiveDrag;
        if (CadCanvasToolMode == CadCanvasToolMode.Select && !_paste.IsPreviewActive && grip is null)
            return CreateSnapInteractionService().SnapWorld(world);
        // Memoized: the pointer-move status update and the overlay frame resolve the same point.
        // A grip drag snaps to objects too, but never to the dragged grip itself.
        var point = _objectSnap.Resolve(CadEditor.Document, CadEditor.DocumentChangeVersion, CadEditor.ActiveOwnerBlockId,
            InteractionViewport, _entityBoundsQuery, world, grip is null ? DrawingAnchor : GripDynamicInputAnchor, out var reused,
            grip is null ? null : new CadSnapExclusion(grip.Handle.EntityId, grip.Handle.Position));
        if (!reused)
        {
            OnPropertyChanged(nameof(SnapCandidateDisplay));
            OnPropertyChanged(nameof(HasSnapCandidates));
            OnPropertyChanged(nameof(SnapCandidateStatusText));
        }
        return point;
    }

    private CadSnapInteractionService CreateSnapInteractionService()
    {
        return new CadSnapInteractionService(CadEditor.Document, InteractionViewport);
    }
}
