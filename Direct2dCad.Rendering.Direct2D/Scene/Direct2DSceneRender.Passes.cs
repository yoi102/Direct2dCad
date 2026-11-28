using System.Diagnostics;
using Direct2dCad.Db.Cad;
using Direct2dCad.Db.Data.Entities;
using Direct2dCad.Rendering.Direct2D.Resources;
using Direct2dCad.Rendering.Handles;
using Direct2dCad.Rendering.Transient;
using Vortice.Direct2D1;

namespace Direct2dCad.Rendering.Direct2D.Scene;

public sealed partial class Direct2DSceneRender
{
    public override void Render(CadDocument document, CadViewport viewport, CadRenderOptions? options = null)
    {
        Render(document, viewport, null, null, options, Direct2DScenePasses.All);
    }

    public void Render(
        CadDocument document,
        CadViewport viewport,
        CadTransientScene? transientScene,
        CadHandleScene? handleScene = null,
        CadRenderOptions? options = null)
    {
        Render(
            document,
            viewport,
            transientScene,
            handleScene,
            options,
            Direct2DScenePasses.All);
    }

    internal void RenderBase(
        CadDocument document,
        CadViewport viewport,
        CadTransientScene? transientScene,
        CadHandleScene? handleScene,
        CadRenderOptions options)
    {
        Render(
            document,
            viewport,
            transientScene,
            handleScene,
            options,
            Direct2DScenePasses.Base);
    }

    internal bool HasCompleteBaseCache(CadDocument document, CadViewport viewport, CadRenderOptions options) =>
        _tileCache.CanDrawCompletely(viewport, options) ||
        _commandListCache.CanReplayCompletely(document, viewport, options);

    internal IReadOnlyList<CadEntity> GetVisibleEntitiesForParallelRendering(
        CadDocument document,
        CadViewport viewport,
        CadRenderOptions options)
    {
        ArgumentNullException.ThrowIfNull(document);
        ArgumentNullException.ThrowIfNull(viewport);
        ThrowIfDisposed();

        var packet = _entityOrderCache.GetRenderPacket(
            document,
            options.ActiveOwnerBlockId);
        _parallelVisibleEntities.Clear();
        foreach (var visible in Direct2DEntityVisibility.Enumerate(
                     document,
                     viewport,
                     options,
                     _resourceCache,
                     packet,
                     _visibleEntityIds,
                     _visibleEntityIdSet,
                     _visiblePacketIndices,
                     _statistics))
        {
            _parallelVisibleEntities.Add(visible.Entity);
        }
        return _parallelVisibleEntities;
    }

    internal void RenderBackground(
        CadDocument document,
        CadViewport viewport,
        CadRenderOptions options)
    {
        ArgumentNullException.ThrowIfNull(document);
        ArgumentNullException.ThrowIfNull(viewport);
        ThrowIfDisposed();
        if (_resourceCache.DeviceContext is not { } context)
            return;

        var previousTransform = context.Transform;
        var previousAntialiasMode = context.AntialiasMode;
        using var coordinateFrame = Direct2DCoordinateSystem.PushAbsolute(context, Direct2DCoordinateSystem.ViewportTransform(viewport));
        context.AntialiasMode = options.IsAntialiasingEnabled
            ? AntialiasMode.PerPrimitive
            : AntialiasMode.Aliased;
        var started = Stopwatch.GetTimestamp();
        try
        {
            if (options.DrawGrid)
            {
                _backgroundRenderer.DrawGrid(
                    context,
                    document,
                    viewport,
                    dirtyWorldBounds: null);
            }

            if (options.DrawOrigin)
            {
                _backgroundRenderer.DrawOrigin(
                    context,
                    _resourceCache.Factory,
                    document,
                    viewport,
                    dirtyWorldBounds: null);
            }
        }
        finally
        {
            _statistics.RecordBackgroundRender(ElapsedMilliseconds(started));
            context.AntialiasMode = previousAntialiasMode;
            context.Transform = previousTransform;
        }
    }

    /// <summary>
    /// Prepares the resources a parallel worker needs for its batch. Workers used to keep every entity
    /// they ever drew, growing towards a full copy of the document's geometry per worker; entities a
    /// worker has not drawn for <see cref="ParallelEntityIdleFrames"/> of its frames are released.
    /// </summary>
    internal void PrepareParallelEntityResources(CadDocument document, IReadOnlyList<CadEntity> entities)
    {
        ThrowIfDisposed();
        _parallelFrame++;
        foreach (var entity in entities)
        {
            _parallelEntityLastUse[entity.Id] = _parallelFrame;
            if (!_resourceCache.TryGetEntityResources(entity.Id, out _))
                _resourceCache.RebuildEntityResources(document, entity.Id);
        }

        if (_parallelFrame % ParallelEntityTrimInterval != 0)
            return;
        _parallelIdleEntities.Clear();
        foreach (var (entityId, lastUse) in _parallelEntityLastUse)
            if (_parallelFrame - lastUse >= ParallelEntityIdleFrames)
                _parallelIdleEntities.Add(entityId);
        foreach (var entityId in _parallelIdleEntities)
        {
            _parallelEntityLastUse.Remove(entityId);
            _resourceCache.RemoveEntity(entityId);
        }
    }

    internal void ApplyParallelChanges(CadDocument document, CadDocumentChangeSet changes)
    {
        ThrowIfDisposed();
        // Unassigned entities are prepared when first assigned, not copied into every worker.
        _resourceCache.ApplyChanges(document, new CadDocumentChangeSet(changes.EntityChanges
            .Where(change => _resourceCache.EntityResources.ContainsKey(change.EntityId))));
    }

    internal int PreparedEntityResourceCount => _resourceCache.EntityResources.Count;

    internal void RenderEntityBatch(
        CadDocument document,
        CadViewport viewport,
        CadRenderOptions options,
        IReadOnlyList<CadEntity> entities)
    {
        ArgumentNullException.ThrowIfNull(document);
        ArgumentNullException.ThrowIfNull(viewport);
        ArgumentNullException.ThrowIfNull(entities);
        ThrowIfDisposed();
        if (_resourceCache.DeviceContext is not { } context)
            return;

        var previousTransform = context.Transform;
        var previousAntialiasMode = context.AntialiasMode;
        var previousTextAntialiasMode = context.TextAntialiasMode;
        var previousPrimitiveBlend = context.PrimitiveBlend;
        using var coordinateFrame = Direct2DCoordinateSystem.PushAbsolute(context, Direct2DCoordinateSystem.ViewportTransform(viewport));
        context.AntialiasMode = options.IsAntialiasingEnabled
            ? AntialiasMode.PerPrimitive
            : AntialiasMode.Aliased;
        context.TextAntialiasMode = options.IsTextAntialiasingEnabled
            ? Vortice.Direct2D1.TextAntialiasMode.Default
            : Vortice.Direct2D1.TextAntialiasMode.Aliased;
        context.PrimitiveBlend = PrimitiveBlend.SourceOver;
        using var realizationScaleScope =
            _resourceCache.PushGeometryRealizationScale(viewport.Zoom);
        var started = Stopwatch.GetTimestamp();
        _statistics.RecordScenePass();
        try
        {
            foreach (var entity in entities)
            {
                if (_resourceCache.TryGetEntityResources(entity.Id, out var resources) &&
                    resources is not null)
                {
                    _statistics.RecordVisibleEntity();
                    _statistics.RecordEntitySubmission();
                    DrawEntityCore(
                        context,
                        document,
                        entity,
                        viewport,
                        options,
                        resources);
                }
            }
        }
        finally
        {
            _statistics.RecordEntityRender(ElapsedMilliseconds(started));
            context.PrimitiveBlend = previousPrimitiveBlend;
            context.TextAntialiasMode = previousTextAntialiasMode;
            context.AntialiasMode = previousAntialiasMode;
            context.Transform = previousTransform;
        }
    }
}
