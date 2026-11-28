namespace Direct2dCad.Rendering.Direct2D.Scene;

public sealed partial class Direct2DSceneRender
{
    public void BeginFrame(
        bool isFullFrame = true,
        int dirtyRegionCount = 1,
        double dirtyPlanningMilliseconds = 0,
        double? viewportZoom = null)
    {
        ThrowIfDisposed();
        _frameSerial++;
        _statistics.BeginFrame(
            isFullFrame,
            dirtyRegionCount,
            dirtyPlanningMilliseconds);
        // During zoom, use the direct geometry path. Stable frames and idle cache building can
        // amortize tessellation instead of doing it at every zoom step.
        var allowRealizations = viewportZoom is null || _lastFrameZoom is null ||
                                     viewportZoom.Value == _lastFrameZoom.Value;
        if (viewportZoom is not null)
            _lastFrameZoom = viewportZoom;
        _resourceCache.BeginFrame(allowRealizations && _cachePressureBudget == 0);
        _styleResources.BeginFrame();
        _textFormatResources.BeginFrame();
        // Budget trimming keeps whatever this frame draws or preparation builds after this point.
        _tileCache.MarkFrameStart();
        _layoutTileCaches.MarkFrameStart();
        _commandListCache.MarkFrameStart();
        _blockReferenceRenderer.MarkFrameStart();
        _resourceCache.HatchTiles.MarkFrameStart();
        _resourceCache.MarkImageFrameStart();
        _oleRenderer.MarkFrameStart();
    }

    internal void RecordCachePreparation(double milliseconds) =>
        _statistics.RecordCachePreparation(milliseconds);

    internal void RecordOlePreparation(double milliseconds) =>
        _statistics.RecordOlePreparation(milliseconds);

    internal void RecordSurfaceDraw(double milliseconds) =>
        _statistics.RecordSurfaceDraw(milliseconds);

    internal void RecordParallelFrame(
        int workerCount,
        int entityCount,
        double milliseconds,
        IReadOnlyList<CadRenderStatistics> workerStatistics) =>
        _statistics.RecordParallelFrame(
            workerCount,
            entityCount,
            milliseconds,
            workerStatistics);

    public void CompleteFrame()
    {
        ThrowIfDisposed();
        try
        {
            try
            {
                _oleRenderer.CompleteFrame();
            }
            finally
            {
                try
                {
                    _styleResources.CompleteFrame();
                }
                finally
                {
                    _textFormatResources.CompleteFrame();
                }
            }
        }
        finally
        {
            EnforceResourceBudget();
            _realizationEvictedEntityIds.Clear();
            if (!_resourceCache.IsGeometryRealizationBudgetSettled())
            {
                _statistics.RecordGpuCacheEviction(
                    _resourceCache.EnforceGeometryRealizationBudget(
                        evictedEntityIds: _realizationEvictedEntityIds,
                        heldEntityIds: CollectRealizationHolders()));
            }
            ReleaseRecordingsOfEvictedRealizations();
            _statistics.RecordGeometryRealizations(
                _resourceCache.CaptureGeometryRealizationStatistics());
            _statistics.SetGpuCacheMemory(
                _tileCache.EstimatedBytes + _layoutTileCaches.EstimatedBytes,
                _commandListCache.EstimatedBytes,
                selectionCommandListBytes: 0,
                _blockReferenceRenderer.EstimatedCacheBytes,
                _resourceCache.GeometryRealizationEstimatedBytes,
                _resourceCache.HatchTileEstimatedBytes,
                _resourceCache.ImageBitmapEstimatedBytes + _transientSceneRenderer.EstimatedImageBytes,
                _oleRenderer.EstimatedCacheBytes,
                _resourceAllowance.LimitBytes,
                _backgroundRenderer.EstimatedCacheBytes,
                _transientSceneRenderer.EstimatedCommandListBytes);
            RenderStatistics = _statistics.Snapshot();
            _statistics.EndFrame();
        }
    }
}
