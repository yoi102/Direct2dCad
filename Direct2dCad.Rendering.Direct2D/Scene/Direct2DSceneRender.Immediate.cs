using System.Diagnostics;
using Direct2dCad.Db;
using Direct2dCad.Db.Cad;
using Direct2dCad.Db.Data.Entities;
using Direct2dCad.Db.Geometry;
using Direct2dCad.Rendering.Direct2D.Overlays;
using Direct2dCad.Rendering.Direct2D.Resources;
using Direct2dCad.Rendering.Handles;
using Direct2dCad.Rendering.Transient;
using Vortice.Direct2D1;

namespace Direct2dCad.Rendering.Direct2D.Scene;

public sealed partial class Direct2DSceneRender
{
    private void DrawImmediateWithInlineSelection(
        ID2D1DeviceContext context,
        CadDocument document,
        CadViewport viewport,
        CadRenderOptions options,
        Direct2DOwnerRenderPacket renderPacket,
        CadHandleScene handleScene)
    {
        var renderBounds = Direct2DEntityVisibility.ResolveRenderWorldBounds(viewport, options);
        var candidates = CollectInlineCandidateIndices(viewport, options, renderPacket, handleScene);
        // The unselected sub-pixel entities aggregate as the frame does without a selection, or selecting one
        // entity redrew its surroundings at a different density.
        _suppressedMicroEntities.Clear();
        if (_microAggregationAllowed && Direct2DMicroEntityAggregator.ShouldAggregate(renderPacket, options))
        {
            _lastDrawAggregated = true;
            _inlineVisibleEntities.Clear();
            foreach (var index in candidates)
            {
                var entry = renderPacket.Entries[index];
                if (entry.IsRenderable &&
                    !handleScene.TryGetSelectionReference(entry.Entity.Id, out _) &&
                    Direct2DEntityVisibility.TryResolveVisibleEntity(
                        document,
                        viewport,
                        options,
                        _resourceCache,
                        entry.Entity,
                        renderBounds,
                        out var candidate))
                {
                    _inlineVisibleEntities.Add(candidate);
                }
            }
            _microEntityAggregator.CollectSuppressed(
                _inlineVisibleEntities,
                renderPacket,
                viewport,
                options,
                _suppressedMicroEntities,
                out var microCandidateCount,
                out var microRepresentativeCount);
            _inlineVisibleEntities.Clear();
            _statistics.RecordMicroEntityAggregation(microCandidateCount, microRepresentativeCount);
        }

        foreach (var index in candidates)
        {
            var entry = renderPacket.Entries[index];
            if (!entry.IsRenderable)
                continue;

            if (handleScene.TryGetSelectionReference(entry.Entity.Id, out var reference) &&
                reference is not null)
            {
                DrawInlineSelectionEntity(context, document, viewport, reference, options);
                continue;
            }

            if (_suppressedMicroEntities.Contains(entry.Entity.Id) ||
                !Direct2DEntityVisibility.TryResolveVisibleEntity(
                    document,
                    viewport,
                    options,
                    _resourceCache,
                    entry.Entity,
                    renderBounds,
                    out var visible))
            {
                continue;
            }

            _statistics.RecordVisibleEntity();
            _statistics.RecordEntitySubmission();
            DrawEntityCore(
                context,
                document,
                visible.Entity,
                viewport,
                options,
                visible.Resources);
        }
    }

    private void DrawImmediateWithInlineMovePreviews(
        ID2D1DeviceContext context,
        CadDocument document,
        CadViewport viewport,
        CadRenderOptions options,
        Direct2DOwnerRenderPacket renderPacket,
        CadHandleScene? handleScene)
    {
        var renderBounds = Direct2DEntityVisibility.ResolveRenderWorldBounds(viewport, options);
        foreach (var index in CollectInlineCandidateIndices(viewport, options, renderPacket, handleScene))
        {
            var entry = renderPacket.Entries[index];
            if (!entry.IsRenderable)
                continue;

            if (_inlineMovePreviews.TryGetValue(entry.Entity.Id, out var preview))
            {
                DrawInlineMovePreview(
                    context,
                    document,
                    viewport,
                    preview,
                    options);
                continue;
            }

            if (handleScene?.TryGetSelectionReference(entry.Entity.Id, out var selection) == true &&
                selection is not null)
            {
                DrawInlineSelectionEntity(context, document, viewport, selection, options);
                continue;
            }

            if (!Direct2DEntityVisibility.TryResolveVisibleEntity(
                    document,
                    viewport,
                    options,
                    _resourceCache,
                    entry.Entity,
                    renderBounds,
                    out var visible))
            {
                continue;
            }

            _statistics.RecordVisibleEntity();
            _statistics.RecordEntitySubmission();
            DrawEntityCore(
                context,
                document,
                visible.Entity,
                viewport,
                options,
                visible.Resources);
        }
    }

    private IEnumerable<int> CollectInlineCandidateIndices(
        CadViewport viewport,
        CadRenderOptions options,
        Direct2DOwnerRenderPacket renderPacket,
        CadHandleScene? handleScene)
    {
        _visiblePacketIndices.Clear();
        var renderBounds = Direct2DEntityVisibility.ResolveRenderWorldBounds(viewport, options);
        if (renderBounds is not { } bounds ||
            options.EntityBoundsQueryInto is null && options.EntityBoundsQuery is null)
        {
            return Enumerable.Range(0, renderPacket.Entries.Count);
        }

        var broadPhasePadding = Direct2DEntityVisibility.ResolveBroadPhasePadding(_resourceCache, viewport, options);
        if (handleScene is { SelectionReferenceCount: > 0 })
        {
            broadPhasePadding = Math.Max(
                broadPhasePadding,
                Direct2DSelectionRenderer.ResolveSelectionRenderPadding(handleScene, viewport.Zoom));
        }
        var queryBounds = bounds.Inflate(broadPhasePadding);
        IReadOnlyList<EntityId> candidateIds;
        var queryStarted = Stopwatch.GetTimestamp();
        try
        {
            if (options.EntityBoundsQueryInto is { } bufferedQuery)
            {
                _visibleEntityIds.Clear();
                bufferedQuery(options.ActiveOwnerBlockId, queryBounds, _visibleEntityIds);
                candidateIds = _visibleEntityIds;
            }
            else
            {
                candidateIds = options.EntityBoundsQuery!(options.ActiveOwnerBlockId, queryBounds);
            }
        }
        finally
        {
            _statistics.RecordVisibilityQuery(ElapsedMilliseconds(queryStarted));
        }

        _visibleEntityIdSet.Clear();
        foreach (var entityId in candidateIds)
            AddCandidate(entityId);
        // A preview or translated selection can enter the view while its source is
        // outside the spatial query. Merge these replacements by the source rank, but only those
        // that can reach this region: small tile redraw regions would otherwise each visit every one.
        var reach = queryBounds.Inflate(64.0 / Math.Max(viewport.Zoom, double.Epsilon));
        foreach (var (entityId, preview) in _inlineMovePreviews)
        {
            // Destinations are worked out once per frame; each region then only tests a rectangle.
            if (!_inlineMovePreviewDestinations.TryGetValue(entityId, out var destination))
            {
                destination = preview.Item is CadTransientEntityReference reference &&
                              renderPacket.TryGetIndex(entityId, out var sourceIndex)
                    ? TransformBounds(renderPacket.Entries[sourceIndex].Entity.Bounds.Translate(reference.Offset),
                        preview.Transform)
                    : null;
                _inlineMovePreviewDestinations[entityId] = destination;
            }
            if (destination is not { } destinationBounds || destinationBounds.Intersects(reach))
                AddCandidate(entityId);
        }
        if (handleScene is { HasTranslatedSelectionReferences: true } or { HasEmptyBoundsSelectionReferences: true })
        {
            foreach (var reference in handleScene.SelectionReferences)
            {
                if (reference.EntityBounds.IsEmpty ||
                    reference.EntityBounds.Intersects(reach) ||
                    reference.EntityBounds.Translate(reference.Offset).Intersects(reach))
                    AddCandidate(reference.EntityId);
            }
        }

        var sortingStarted = Stopwatch.GetTimestamp();
        try
        {
            _visiblePacketIndices.Sort();
        }
        finally
        {
            _statistics.RecordCandidateSorting(ElapsedMilliseconds(sortingStarted));
        }
        return _visiblePacketIndices;

        void AddCandidate(EntityId entityId)
        {
            if (_visibleEntityIdSet.Add(entityId) && renderPacket.TryGetIndex(entityId, out var index))
                _visiblePacketIndices.Add(index);
        }
    }

    private void DrawInlineMovePreview(
        ID2D1DeviceContext context,
        CadDocument document,
        CadViewport viewport,
        InlineMovePreview preview,
        CadRenderOptions options)
    {
        using var coordinates = Direct2DCoordinateSystem.Push(context, preview.Transform);
        switch (preview.Item)
        {
            case CadTransientEntityReference reference:
                _entityReferenceRenderer.Draw(
                    context,
                    document,
                    viewport,
                    reference,
                    options);
                break;
            case CadTransientBlockReference reference:
                _blockReferenceRenderer.Draw(
                    context,
                    document,
                    viewport,
                    reference.DefinitionBlockId,
                    reference.Position,
                    reference.RotationRadians,
                    reference.ScaleX,
                    reference.ScaleY,
                    reference.LayerId,
                    reference.ColorSource,
                    reference.GraphicStyleId,
                    options);
                break;
        }
        _statistics.RecordVisibleEntity();
        _statistics.RecordEntitySubmission();
    }

    private void BuildInlineMovePreviews(
        CadTransientScene? transientScene,
        IReadOnlySet<EntityId> hiddenEntityIds)
    {
        // Every redraw region of a frame asks again; the answer only changes with the scene or hidden set.
        var sceneVersion = transientScene?.Version ?? -1;
        if (ReferenceEquals(transientScene, _inlineMovePreviewScene) &&
            sceneVersion == _inlineMovePreviewSceneVersion &&
            ReferenceEquals(hiddenEntityIds, _inlineMovePreviewHidden) &&
            hiddenEntityIds.Count == _inlineMovePreviewHiddenCount &&
            _inlineMovePreviewFrame == _frameSerial)
            return;
        _inlineMovePreviewScene = transientScene;
        _inlineMovePreviewSceneVersion = sceneVersion;
        _inlineMovePreviewHidden = hiddenEntityIds;
        _inlineMovePreviewHiddenCount = hiddenEntityIds.Count;
        _inlineMovePreviewFrame = _frameSerial;
        _inlineMovePreviewDestinations.Clear();

        _inlineMovePreviews.Clear();
        if (transientScene is null ||
            transientScene.IsEmpty ||
            hiddenEntityIds.Count == 0)
        {
            return;
        }

        foreach (var item in transientScene.Items)
        {
            if (item is not CadTransientGroup group)
                continue;

            foreach (var child in group.Items)
            {
                var sourceEntityId = child switch
                {
                    CadTransientEntityReference reference => reference.EntityId,
                    CadTransientBlockReference reference => reference.SourceEntityId,
                    _ => null
                };
                if (sourceEntityId is not { } entityId ||
                    !hiddenEntityIds.Contains(entityId))
                {
                    continue;
                }

                _inlineMovePreviews[entityId] = new(child, group.Transform);
            }
        }
    }

    private void DrawInlineSelectionEntity(
        ID2D1DeviceContext context,
        CadDocument document,
        CadViewport viewport,
        CadSelectionEntityReference reference,
        CadRenderOptions options)
    {
        _statistics.RecordVisibleEntity();
        _statistics.RecordEntitySubmission();
        _selectionRenderer.DrawInlineSelectionReference(
            context,
            document,
            viewport,
            reference,
            options);
    }

    private void DrawEntityCore(
        ID2D1DeviceContext context,
        CadDocument document,
        CadEntity entity,
        CadViewport viewport,
        CadRenderOptions options)
    {
        _resourceCache.TryGetEntityResources(entity.Id, out var resources);
        DrawEntityCore(context, document, entity, viewport, options, resources);
    }

    private void DrawEntityCore(
        ID2D1DeviceContext context,
        CadDocument document,
        CadEntity entity,
        CadViewport viewport,
        CadRenderOptions options,
        Direct2DResourceCache.EntityResourceBucket? resources)
    {
        if (entity is CadBlockReference blockReference)
        {
            _statistics.RecordBlockReference();
            _blockReferenceRenderer.Draw(context, document, viewport, blockReference, options);
            return;
        }
        if (entity is CadOleObject oleObject)
        {
            _oleRenderer.DrawEntity(context, document, oleObject, viewport, options);
            return;
        }

        if (resources is not null)
            _entityRenderer.Draw(context, document, entity, resources, viewport, options);
    }

    private static System.Numerics.Matrix3x2 ToMatrix3x2(CadMatrixD matrix) => new(
        (float)matrix.M11,
        (float)matrix.M12,
        (float)matrix.M21,
        (float)matrix.M22,
        (float)matrix.OffsetX,
        (float)matrix.OffsetY);


    private static double ElapsedMilliseconds(long started) =>
        Stopwatch.GetElapsedTime(started).TotalMilliseconds;

    private readonly record struct InlineMovePreview(
        CadTransientItem Item,
        CadMatrixD Transform);
}
