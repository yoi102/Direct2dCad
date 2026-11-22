using Direct2dCad.Db;
using Direct2dCad.Db.Cad;
using Direct2dCad.Db.Data.Entities;

namespace Direct2dCad.Rendering.Direct2D.Scene;

/// <summary>
/// Draws one sub-pixel entity per 2-pixel screen cell: the topmost, so a region redrawn on its own picks the
/// same ones as the frame around it.
/// </summary>
internal sealed class Direct2DMicroEntityAggregator
{
    private const int MinimumCandidateCount = 1024;
    private const double MaximumProjectedExtent = 1.0;
    private const double CellSizePixels = 2.0;
    private readonly Dictionary<long, RankedVisibleEntity> _topmostByCell = [];
    private readonly List<RankedVisibleEntity> _ordered = [];
    private readonly List<Direct2DVisibleEntity> _result = [];

    public IReadOnlyList<Direct2DVisibleEntity> Aggregate(
        IEnumerable<Direct2DVisibleEntity> visibleEntities,
        Direct2DOwnerRenderPacket renderPacket,
        CadViewport viewport,
        CadRenderOptions options,
        out int candidateCount,
        out int submittedCount)
    {
        Classify(visibleEntities, renderPacket, viewport, options, out candidateCount);
        _result.Clear();
        if (_result.Capacity < _ordered.Count)
            _result.Capacity = _ordered.Count;
        foreach (var item in _ordered)
        {
            if (IsRepresentedByAnother(item))
                continue;

            _result.Add(item.Visible);
        }

        submittedCount = _topmostByCell.Count;
        _ordered.Clear();
        return _result;
    }

    /// <summary>
    /// Adds to <paramref name="suppressed"/> the sub-pixel entities among <paramref name="visibleEntities"/> that
    /// another one in their cell represents, for drawing paths that walk the entities themselves.
    /// </summary>
    public void CollectSuppressed(
        IEnumerable<Direct2DVisibleEntity> visibleEntities,
        Direct2DOwnerRenderPacket renderPacket,
        CadViewport viewport,
        CadRenderOptions options,
        HashSet<EntityId> suppressed,
        out int candidateCount,
        out int submittedCount)
    {
        Classify(visibleEntities, renderPacket, viewport, options, out candidateCount);
        foreach (var item in _ordered)
        {
            if (IsRepresentedByAnother(item))
                suppressed.Add(item.Visible.Entity.Id);
        }

        submittedCount = _topmostByCell.Count;
        _ordered.Clear();
    }

    /// <summary>
    /// Whether the document is large enough for aggregation to pay. Callers decide whether the frame aggregates:
    /// a region redrawn on its own must follow the frame it is part of.
    /// </summary>
    public static bool ShouldAggregate(
        Direct2DOwnerRenderPacket renderPacket,
        CadRenderOptions options)
    {
        return options.IsLevelOfDetailEnabled &&
               renderPacket.Entries.Count >= MinimumCandidateCount;
    }

    private void Classify(
        IEnumerable<Direct2DVisibleEntity> visibleEntities,
        Direct2DOwnerRenderPacket renderPacket,
        CadViewport viewport,
        CadRenderOptions options,
        out int candidateCount)
    {
        ArgumentNullException.ThrowIfNull(visibleEntities);
        ArgumentNullException.ThrowIfNull(renderPacket);
        ArgumentNullException.ThrowIfNull(viewport);
        ArgumentNullException.ThrowIfNull(options);

        _topmostByCell.Clear();
        _ordered.Clear();
        candidateCount = 0;

        var screenScale =
            Math.Max(viewport.Zoom, double.Epsilon) *
            Math.Max(options.TransformScaleMultiplier, double.Epsilon);

        foreach (var visible in visibleEntities)
        {
            if (!IsMicroEntity(visible, screenScale, viewport, options))
            {
                // The rank only identifies a cell's representative; ordinary entities keep packet order.
                _ordered.Add(new RankedVisibleEntity(0, visible, null));
                continue;
            }

            var rank = renderPacket.GetRank(visible.Entity.Id);
            candidateCount++;
            var screen = viewport.WorldToScreen(visible.Entity.Bounds.Center);
            var cellX = (int)Math.Floor(screen.X / CellSizePixels);
            var cellY = (int)Math.Floor(screen.Y / CellSizePixels);
            var cellKey = ((long)cellX << 32) | (uint)cellY;
            var ranked = new RankedVisibleEntity(rank, visible, cellKey);
            _ordered.Add(ranked);
            // The topmost by draw order, whatever order the entities came in.
            if (!_topmostByCell.TryGetValue(cellKey, out var current) || current.Rank <= rank)
                _topmostByCell[cellKey] = ranked;
        }
    }

    private bool IsRepresentedByAnother(RankedVisibleEntity item) =>
        item.CellKey is { } cellKey &&
        (!_topmostByCell.TryGetValue(cellKey, out var representative) ||
         representative.Rank != item.Rank ||
         representative.Visible.Entity.Id != item.Visible.Entity.Id);

    private static bool IsMicroEntity(
        Direct2DVisibleEntity visible,
        double screenScale,
        CadViewport viewport,
        CadRenderOptions options)
    {
        var entity = visible.Entity;
        if (entity is CadText or
            CadShapeText or
            CadImage or
            CadOleObject or
            CadBlockReference ||
            entity.Bounds.IsEmpty)
        {
            return false;
        }

        var width = Math.Abs(entity.Bounds.Width) * screenScale;
        var height = Math.Abs(entity.Bounds.Height) * screenScale;
        return width <= MaximumProjectedExtent &&
               height <= MaximumProjectedExtent &&
               Direct2DEntityLevelOfDetail.Resolve(
                   entity,
                   visible.Resources,
                   viewport,
                   options) == Direct2DEntityRenderDetail.Simplified;
    }

    private readonly record struct RankedVisibleEntity(
        int Rank,
        Direct2DVisibleEntity Visible,
        long? CellKey);
}
