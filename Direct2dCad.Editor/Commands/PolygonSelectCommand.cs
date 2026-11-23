using Direct2dCad.Db;
using Direct2dCad.Db.Cad;
using Direct2dCad.Db.Data.Entities;
using Direct2dCad.Db.Geometry;
using Direct2dCad.HitTesting;

namespace Direct2dCad.Editor.Commands;

public sealed class PolygonSelectCommand : SelectionCommandBase
{
    private readonly CadPointD[] _polygon;
    private readonly CadRectD _queryBounds;
    private readonly CadSelectionMode _mode;
    private readonly bool _requireContained;
    private readonly Func<CadEntity, bool> _selectionFilter;
    private readonly double? _viewportZoom;
    private readonly BlockId _ownerBlockId;
    private readonly CadHitTestOptions? _hitTestOptions;

    public override string Name => "Polygon Select";

    public PolygonSelectCommand(
        IEnumerable<CadPointD> polygon,
        CadSelectionMode mode = CadSelectionMode.Replace,
        bool requireContained = false,
        Func<CadEntity, bool>? selectionFilter = null,
        double? viewportZoom = null,
        BlockId? ownerBlockId = null,
        CadHitTestOptions? hitTestOptions = null)
    {
        ArgumentNullException.ThrowIfNull(polygon);
        _polygon = polygon.ToArray();
        if (_polygon.Length < 3 || _polygon.Any(point => !IsFinite(point)))
            throw new ArgumentException("Selection polygon must contain at least three finite points.", nameof(polygon));

        _queryBounds = _polygon.Aggregate(CadRectD.Empty, static (bounds, point) => bounds.ExpandToInclude(point));
        if (_queryBounds.IsEmpty)
            throw new ArgumentException("Selection polygon cannot be empty.", nameof(polygon));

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
        var queryArea = _queryBounds.Inflate(context.HitTesting.GetMaxStrokeHitPadding(options));
        var region = new CadSelectionRegion(context.Document, _polygon, options);
        // Hidden, erased and frozen entities are never selectable, as with a click, whatever the caller's filter.
        var entityIds = context.SpatialIndex.Query(_ownerBlockId, queryArea)
            .Where(entityId =>
                context.Document.TryGetEntity(entityId, out var entity) &&
                entity is not null &&
                CadEntityAccessPolicy.IsSelectable(context.Document, entity) &&
                _selectionFilter(entity) &&
                IsSelectionMatch(region, entity))
            .ToArray();

        ApplySelection(context.Selection, entityIds, _mode);
    }

    // The same geometry tests as box selection with the polygon as the region, so a rotated layout
    // viewport's window and crossing select exactly what an axis-aligned box would.
    private bool IsSelectionMatch(CadSelectionRegion region, CadEntity entity) =>
        _requireContained ? region.IsContained(entity) : region.Touches(entity);

    private static bool IsFinite(CadPointD point) =>
        double.IsFinite(point.X) && double.IsFinite(point.Y);
}
