using Direct2dCad.Db;
using Direct2dCad.Db.Cad;
using Direct2dCad.Db.Data.Entities;
using Direct2dCad.Db.Geometry;

namespace Direct2dCad.HitTesting;

/// <summary>
/// Resolves CAD hit tests and bounds.
/// </summary>
public sealed class CadHitTestService
{
    private readonly CadDocument _cadDocument;
    private readonly Dictionary<BlockId, (double MaxWidth, bool HasLayerZeroStroke)> _definitionMaxModelStrokeWidths = [];
    private double? _maxModelStrokeWidth;

    public CadHitTestService(CadDocument cadDocument)
    {
        _cadDocument = cadDocument
            ?? throw new ArgumentNullException(nameof(cadDocument));
    }

    #region HitTest

    public bool HitTestEntityEdge(
        EntityId entityId,
        CadPointD point,
        double tolerance,
        out CadHitTestResult result)
    {
        return HitTestEntityEdge(
            entityId,
            point,
            tolerance,
            CadHitTestOptions.Default,
            out result);
    }

    public bool HitTestEntityEdge(
        EntityId entityId,
        CadPointD point,
        double tolerance,
        CadHitTestOptions options,
        out CadHitTestResult result)
    {
        ArgumentNullException.ThrowIfNull(options);

        if (!_cadDocument.TryGetEntity(entityId, out var entity) ||
            entity is null ||
            !CadEntityAccessPolicy.IsSelectable(_cadDocument, entity))
        {
            result = default;
            return false;
        }

        return CadEntityHitTester.HitTestEdge(
            _cadDocument,
            entity,
            point,
            tolerance,
            options,
            out result);
    }

    public bool HitTestEntityFill(
        EntityId entityId,
        CadPointD point,
        out CadHitTestResult result)
    {
        if (!_cadDocument.TryGetEntity(entityId, out var entity) ||
            entity is null ||
            !CadEntityAccessPolicy.IsSelectable(_cadDocument, entity))
        {
            result = default;
            return false;
        }

        return CadEntityHitTester.HitTestFill(
            _cadDocument,
            entity,
            point,
            out result);
    }

    #endregion HitTest

    #region Resolved Bounds

    /// <summary>
    /// Gets the actual bounds of an entity.
    ///
    /// A plain entity returns entity.Bounds directly.
    /// A BlockReference recursively resolves the entities in its DefinitionBlockId,
    /// then applies the Position / Rotation / Scale / BasePoint transform.
    /// </summary>
    public CadRectD GetResolvedEntityBounds(EntityId entityId)
    {
        var entity = _cadDocument.GetEntity(entityId);
        return GetResolvedEntityBounds(entity);
    }

    public CadRectD GetResolvedEntityBounds(CadEntity entity)
    {
        ArgumentNullException.ThrowIfNull(entity);

        return GetResolvedEntityBounds(
            entity,
            new HashSet<BlockId>());
    }

    public CadRectD GetHitTestEntityBounds(
        EntityId entityId,
        CadHitTestOptions? options = null)
    {
        var entity = _cadDocument.GetEntity(entityId);
        return GetHitTestEntityBounds(entity, options);
    }

    public CadRectD GetHitTestEntityBounds(
        CadEntity entity,
        CadHitTestOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(entity);

        return GetHitTestEntityBounds(
            entity,
            options ?? CadHitTestOptions.Default,
            new HashSet<BlockId>());
    }

    /// <summary>
    /// The largest stroke padding of any entity a pick can reach, used to widen spatial queries. Stroke
    /// padding is a world length that block insertion scale does not change, so the answer is the padding
    /// of the widest line weight in the document: one pass over the entity table, no block expansion, and
    /// cached as a line weight so that zooming does not repeat it.
    /// </summary>
    public double GetMaxStrokeHitPadding(CadHitTestOptions? options = null)
    {
        var resolvedOptions = options ?? CadHitTestOptions.Default;
        _maxModelStrokeWidth ??= ComputeMaxModelStrokeWidth();
        return _maxModelStrokeWidth.Value < 0
            ? 0.0
            : resolvedOptions.ResolveWorldStrokeWidth(_maxModelStrokeWidth.Value) * 0.5;
    }

    public void InvalidateCaches()
    {
        _maxModelStrokeWidth = null;
        _definitionMaxModelStrokeWidths.Clear();
    }

    public double GetStrokeHitPadding(
        CadEntity entity,
        CadHitTestOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(entity);

        var resolvedOptions = options ?? CadHitTestOptions.Default;
        if (entity.IsErased || !entity.IsVisible)
            return 0.0;
        if (entity is not CadBlockReference blockReference)
            return CadHitTestStyleResolver.ResolveStrokeHitPadding(_cadDocument, entity, resolvedOptions);

        var (maxWidth, hasLayerZeroStroke) = GetDefinitionMaxModelStrokeWidth(blockReference.DefinitionBlockId, new HashSet<BlockId>());
        if (hasLayerZeroStroke)
            maxWidth = Math.Max(maxWidth, CadHitTestStyleResolver.ResolveLayerModelStrokeWidth(_cadDocument, blockReference.LayerId));
        return maxWidth < 0 ? 0.0 : resolvedOptions.ResolveWorldStrokeWidth(maxWidth) * 0.5;
    }

    private double ComputeMaxModelStrokeWidth()
    {
        // Every entity, including block definition content, is in the table, so references need no
        // expansion. Content on layer 0 may draw on its reference's layer, so its own layer state is not used.
        var max = -1.0;
        var hasLayerZeroBlockChild = false;
        foreach (var entity in _cadDocument.Entities.Values)
        {
            if (entity.IsErased || !entity.IsVisible ||
                !entity.LayerId.Equals(LayerId.Default) && !CadEntityAccessPolicy.IsSelectable(_cadDocument, entity))
            {
                continue;
            }

            if (!entity.OwnerBlockId.Equals(BlockId.ModelSpace) && CadHitTestStyleResolver.HasInheritedLayerStroke(entity))
                hasLayerZeroBlockChild = true;
            if (CadHitTestStyleResolver.TryResolveModelStrokeWidth(_cadDocument, entity, out var width))
                max = Math.Max(max, width);
        }
        if (hasLayerZeroBlockChild)
        {
            foreach (var layer in _cadDocument.Layers.Values)
            {
                if (layer.IsVisible && !layer.IsFrozen)
                    max = Math.Max(max, CadHitTestStyleResolver.ResolveLayerModelStrokeWidth(_cadDocument, layer.Id));
            }
        }
        return max;
    }

    /// <summary>Widest line weight of a definition's visible content, nested references included; -1 when none is stroked.</summary>
    private (double MaxWidth, bool HasLayerZeroStroke) GetDefinitionMaxModelStrokeWidth(BlockId definitionId, HashSet<BlockId> visitedBlocks)
    {
        if (_definitionMaxModelStrokeWidths.TryGetValue(definitionId, out var cached))
            return cached;
        if (!visitedBlocks.Add(definitionId))
            return (-1.0, false);

        try
        {
            var max = -1.0;
            var hasLayerZeroStroke = false;
            foreach (var child in _cadDocument.GetEntitiesInBlock(definitionId))
            {
                if (!CadEdgeGeometry.IsBlockChildVisible(_cadDocument, child))
                    continue;
                if (child is CadBlockReference nested)
                {
                    var (nestedMax, nestedHasLayerZero) = GetDefinitionMaxModelStrokeWidth(nested.DefinitionBlockId, visitedBlocks);
                    max = Math.Max(max, nestedMax);
                    if (nestedHasLayerZero)
                    {
                        if (nested.LayerId.Equals(LayerId.Default))
                            hasLayerZeroStroke = true;
                        else
                            max = Math.Max(max, CadHitTestStyleResolver.ResolveLayerModelStrokeWidth(_cadDocument, nested.LayerId));
                    }
                }
                else
                {
                    if (CadHitTestStyleResolver.HasInheritedLayerStroke(child))
                        hasLayerZeroStroke = true;
                    if (CadHitTestStyleResolver.TryResolveModelStrokeWidth(_cadDocument, child, out var width))
                        max = Math.Max(max, width);
                }
            }

            var result = (max, hasLayerZeroStroke);
            _definitionMaxModelStrokeWidths[definitionId] = result;
            return result;
        }
        finally
        {
            visitedBlocks.Remove(definitionId);
        }
    }

    private CadRectD GetResolvedEntityBounds(
        CadEntity entity,
        HashSet<BlockId> visitedBlocks,
        Dictionary<BlockId, CadRectD>? localBoundsCache = null)
    {
        if (entity.IsErased)
            return CadRectD.Empty;

        if (entity is not CadBlockReference blockReference)
            return entity.Bounds;

        if (!visitedBlocks.Add(blockReference.DefinitionBlockId))
            return CadRectD.Empty;

        try
        {
            var definition = _cadDocument.GetBlock(blockReference.DefinitionBlockId);
            localBoundsCache ??= [];
            if (!localBoundsCache.TryGetValue(blockReference.DefinitionBlockId, out var bounds))
            {
                bounds = CadRectD.Empty;
                foreach (var child in _cadDocument.GetEntitiesInBlock(blockReference.DefinitionBlockId))
                {
                    bounds = bounds.Union(
                        GetResolvedEntityBounds(child, visitedBlocks, localBoundsCache));
                }
                localBoundsCache[blockReference.DefinitionBlockId] = bounds;
            }

            if (bounds.IsEmpty)
            {
                return CadRectD.FromLTRB(
                    blockReference.Position.X,
                    blockReference.Position.Y,
                    blockReference.Position.X,
                    blockReference.Position.Y);
            }

            return TransformBlockLocalBoundsToWorld(
                bounds,
                blockReference,
                definition.BasePoint);
        }
        finally
        {
            visitedBlocks.Remove(blockReference.DefinitionBlockId);
        }
    }

    private CadRectD GetHitTestEntityBounds(
        CadEntity entity,
        CadHitTestOptions options,
        HashSet<BlockId> visitedBlocks)
    {
        if (entity.IsErased)
            return CadRectD.Empty;

        if (entity is not CadBlockReference blockReference)
            return CadHitTestStyleResolver.InflateByStroke(_cadDocument, entity, options);

        // Stroke padding is a world length, so it is added after the block transform, not scaled by it.
        var bounds = GetVisibleContentBounds(blockReference, visitedBlocks);
        var padding = GetStrokeHitPadding(blockReference, options);
        return padding <= 0 || bounds.IsEmpty ? bounds : bounds.Inflate(padding);
    }

    private CadRectD GetVisibleContentBounds(
        CadBlockReference blockReference,
        HashSet<BlockId> visitedBlocks,
        Dictionary<BlockId, CadRectD>? localBoundsCache = null)
    {
        if (!visitedBlocks.Add(blockReference.DefinitionBlockId))
            return CadRectD.Empty;

        try
        {
            var definition = _cadDocument.GetBlock(blockReference.DefinitionBlockId);
            localBoundsCache ??= [];
            if (!localBoundsCache.TryGetValue(blockReference.DefinitionBlockId, out var bounds))
            {
                bounds = CadRectD.Empty;
                foreach (var child in _cadDocument.GetEntitiesInBlock(blockReference.DefinitionBlockId))
                {
                    if (!CadEdgeGeometry.IsBlockChildVisible(_cadDocument, child))
                        continue;
                    bounds = bounds.Union(child is CadBlockReference nested
                        ? GetVisibleContentBounds(nested, visitedBlocks, localBoundsCache)
                        : child.Bounds);
                }
                localBoundsCache[blockReference.DefinitionBlockId] = bounds;
            }

            if (bounds.IsEmpty)
            {
                return CadRectD.FromLTRB(
                    blockReference.Position.X,
                    blockReference.Position.Y,
                    blockReference.Position.X,
                    blockReference.Position.Y);
            }

            return TransformBlockLocalBoundsToWorld(
                bounds,
                blockReference,
                definition.BasePoint);
        }
        finally
        {
            visitedBlocks.Remove(blockReference.DefinitionBlockId);
        }
    }

    private static CadRectD TransformBlockLocalBoundsToWorld(
        CadRectD localBounds,
        CadBlockReference blockReference,
        CadPointD blockBasePoint)
    {
        var p1 = TransformBlockLocalPointToWorld(
            new CadPointD(localBounds.MinX, localBounds.MinY),
            blockReference,
            blockBasePoint);

        var p2 = TransformBlockLocalPointToWorld(
            new CadPointD(localBounds.MaxX, localBounds.MinY),
            blockReference,
            blockBasePoint);

        var p3 = TransformBlockLocalPointToWorld(
            new CadPointD(localBounds.MaxX, localBounds.MaxY),
            blockReference,
            blockBasePoint);

        var p4 = TransformBlockLocalPointToWorld(
            new CadPointD(localBounds.MinX, localBounds.MaxY),
            blockReference,
            blockBasePoint);

        return CadRectD.Empty
            .ExpandToInclude(p1)
            .ExpandToInclude(p2)
            .ExpandToInclude(p3)
            .ExpandToInclude(p4);
    }

    private static CadPointD TransformBlockLocalPointToWorld(
        CadPointD localPoint,
        CadBlockReference blockReference,
        CadPointD blockBasePoint)
    {
        var x = (localPoint.X - blockBasePoint.X) * blockReference.ScaleX;
        var y = (localPoint.Y - blockBasePoint.Y) * blockReference.ScaleY;

        var cos = Math.Cos(blockReference.RotationRadians);
        var sin = Math.Sin(blockReference.RotationRadians);

        var rotatedX = x * cos - y * sin;
        var rotatedY = x * sin + y * cos;

        return new CadPointD(
            rotatedX + blockReference.Position.X,
            rotatedY + blockReference.Position.Y);
    }

    #endregion Resolved Bounds
}
