using Direct2dCad.Db;
using Direct2dCad.Db.Cad;
using Direct2dCad.Db.Data.Entities;
using Direct2dCad.Db.Geometry;
using Direct2dCad.HitTesting;

namespace Direct2dCad.Editor.Commands;

public sealed class BoxSelectCommand : SelectionCommandBase
{
    private readonly CadRectD _worldArea;
    private readonly CadSelectionMode _mode;
    private readonly bool _requireContained;
    private readonly Func<CadEntity, bool> _selectionFilter;
    private readonly double? _viewportZoom;
    private readonly BlockId _ownerBlockId;
    private readonly CadHitTestOptions? _hitTestOptions;

    public override string Name => "Box Select";

    public BoxSelectCommand(
        CadRectD worldArea,
        CadSelectionMode mode = CadSelectionMode.Replace,
        bool requireContained = false,
        Func<CadEntity, bool>? selectionFilter = null,
        double? viewportZoom = null,
        BlockId? ownerBlockId = null,
        CadHitTestOptions? hitTestOptions = null)
    {
        if (worldArea.IsEmpty)
            throw new ArgumentException("Selection area cannot be empty.", nameof(worldArea));

        _worldArea = worldArea;
        _mode = mode;
        _requireContained = requireContained;
        _selectionFilter = selectionFilter ?? (_ => true);
        _viewportZoom = viewportZoom is > 0 && double.IsFinite(viewportZoom.Value)
            ? viewportZoom
            : null;
        _ownerBlockId = ownerBlockId ?? BlockId.ModelSpace;
        _hitTestOptions = hitTestOptions;
    }
    protected override void ExecuteSelection(CadEditorCommandContext context)
    {
        var options = _hitTestOptions ??
                      new CadHitTestOptions(_viewportZoom ?? context.Viewport.Zoom);
        var queryArea = _worldArea.Inflate(context.HitTesting.GetMaxStrokeHitPadding(options));
        var region = new CadSelectionRegion(context.Document,
        [
            new(_worldArea.MinX, _worldArea.MinY),
            new(_worldArea.MaxX, _worldArea.MinY),
            new(_worldArea.MaxX, _worldArea.MaxY),
            new(_worldArea.MinX, _worldArea.MaxY)
        ], options);
        // Hidden, erased and frozen entities are never selectable, as with a click, whatever the caller's filter.
        var entityIds = context.SpatialIndex.Query(_ownerBlockId, queryArea)
            .Where(entityId => context.Document.TryGetEntity(entityId, out var entity) &&
                               entity is not null &&
                               CadEntityAccessPolicy.IsSelectable(context.Document, entity) &&
                               _selectionFilter(entity) &&
                               IsSelectionMatch(context, entity, options, region))
            .ToArray();

        ApplySelection(context.Selection, entityIds, _mode);
    }

    private bool IsSelectionMatch(
        CadEditorCommandContext context,
        CadEntity entity,
        CadHitTestOptions options,
        CadSelectionRegion region)
    {
        // A box holding the entity's (tight) bounds holds its geometry. Block bounds come from the
        // definition's axis-aligned box and can be loose, so blocks are always tested by their content.
        var isBlock = entity is CadBlockReference;
        return _requireContained
            ? !isBlock && _worldArea.Contains(context.HitTesting.GetHitTestEntityBounds(entity, options)) ||
              region.IsContained(entity)
            : !isBlock && _worldArea.Contains(entity.Bounds) ||
              region.Touches(entity);
    }
}
