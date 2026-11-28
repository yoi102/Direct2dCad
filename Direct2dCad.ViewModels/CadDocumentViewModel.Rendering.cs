using Direct2dCad.Editor;
using Direct2dCad.Rendering;

namespace Direct2dCad.ViewModels;

public partial class CadDocumentViewModel
{
    public void RequestRender()
    {
        RequestRender(CadRenderInvalidation.Full);
    }

    public void RequestRenderCacheRefresh()
    {
        RequestRender();
    }

    public void SetRenderScheduler(Action<Action>? scheduler)
    {
        if (_disposed)
            return;
        _renderRequests.SetScheduler(scheduler);
    }

    private void RequestOverlayRender(bool updateHandleScene = false)
    {
        if (IsLayoutViewportActive)
        {
            RequestRender(
                CadRenderInvalidation.Full,
                updateHandleScene: updateHandleScene,
                baseSceneChanged: false);
            return;
        }

        RequestRender(
            CadRenderInvalidation.FromScreenRect(default),
            updateHandleScene: updateHandleScene,
            baseSceneChanged: false);
    }

    private void RequestRender(
        CadRenderInvalidation? invalidation,
        bool drawGripHandles = true,
        bool updateHandleScene = true,
        bool baseSceneChanged = true)
    {
        _renderRequests.Request(invalidation ?? CadRenderInvalidation.Full, drawGripHandles, updateHandleScene,
            baseSceneChanged);
    }

    private void RenderCore(CadRenderRequest request) =>
        RenderCore(request.Invalidation, request.DrawGripHandles, request.UpdateHandleScene, request.BaseSceneChanged);

    private void RenderCore(
        CadRenderInvalidation? invalidation,
        bool drawGripHandles,
        bool updateHandleScene,
        bool baseSceneChanged)
    {
        var interruptedViewportInteraction =
            RenderSession.IsViewportInteractionActive;
        if (interruptedViewportInteraction)
        {
            RenderSession.EndViewportInteraction();
            _viewportInteractionRequiresHandleSceneUpdate = false;
        }

        UpdateTextMeasurements();
        var requestedInvalidation = interruptedViewportInteraction
            ? CadRenderInvalidation.Full
            : invalidation ?? CadRenderInvalidation.Full;
        if (!_deferredDocumentInvalidation.IsEmpty)
        {
            requestedInvalidation =
                requestedInvalidation.Union(_deferredDocumentInvalidation);
            _deferredDocumentInvalidation = CadRenderInvalidation.Empty;
        }
        var interactionZoom = InteractionZoom;
        var handleOptions = CreateHandleSceneBuildOptions();
        var activeHandleItems = _gripDrag.CreateActiveHandleItems(
            CadEditor,
            handleOptions,
            interactionZoom);
        var transientItems = CreateTransientItems();
        var invalidationCalculator = CreateRenderInvalidationCalculator();
        CadRenderInvalidation effectiveInvalidation;

        if (requestedInvalidation.IsFull)
        {
            _overlayScenes.UpdateOverlayScenes(
                CadEditor,
                transientItems,
                updateHandleScene,
                activeHandleItems,
                handleOptions,
                interactionZoom);
            _overlayScenes.RefreshLastOverlayInvalidation(
                invalidationCalculator,
                drawGripHandles);
            effectiveInvalidation = CadRenderInvalidation.Full;
        }
        else
        {
            var overlayInvalidation = _overlayScenes.UpdateOverlayScenesAndCreateInvalidation(
                invalidationCalculator,
                CadEditor,
                transientItems,
                drawGripHandles,
                updateHandleScene,
                activeHandleItems,
                handleOptions,
                interactionZoom);
            effectiveInvalidation = requestedInvalidation.Union(overlayInvalidation);
        }

        RenderSession.SetRenderOptions(CreateRenderOptions(drawGripHandles));
        RenderSession.Render(effectiveInvalidation, baseSceneChanged);
        RenderFrameTimeMilliseconds = RenderSession.AverageFrameRenderTimeMilliseconds;
        var framesPerSecond = RenderSession.FramesPerSecond;
        if (!RenderFramesPerSecond.Equals(framesPerSecond))
            RenderFramesPerSecond = framesPerSecond;
    }

    private void UpdateTextMeasurements()
    {
        _renderResources.UpdateTextMeasurements(CadEditor, RenderSession);
    }

    private CadRenderOptions CreateRenderOptions(bool drawGripHandles = true)
    {
        return new CadRenderOptions
        {
            ActiveOwnerBlockId = CadEditor.ActiveOwnerBlockId,
            ActiveLayoutId = ActiveLayoutId,
            ActiveLayoutViewportId = ActiveLayoutViewportId,
            DrawGrid = ActiveLayoutId is null,
            DrawOrigin = ActiveLayoutId is null,
            DrawGripHandles = drawGripHandles,
            KeepStrokeWidthScreenConstant = ActiveLayoutId is null,
            EntityLineWeightWorldScale = 1.0,
            IsAntialiasingEnabled = UserSettings.Rendering.IsAntialiasingEnabled,
            IsTextAntialiasingEnabled = UserSettings.Rendering.IsTextAntialiasingEnabled,
            IsLevelOfDetailEnabled = UserSettings.Rendering.IsLevelOfDetailEnabled,
            // Scaling the nearest built tiles while a new zoom step's are built: a wheel notch costs well
            // under a millisecond instead of drawing every entity (64-190 ms measured).
            AllowApproximateTileScaleFallback = true,
            IsParallelRenderingEnabled =
                UserSettings.Rendering.IsParallelRenderingEnabled,
            ParallelRenderingWorkerCount =
                UserSettings.Rendering.ParallelRenderingWorkerCount,
            EntityBoundsQuery = _entityBoundsQuery,
            EntityBoundsQueryInto = _entityBoundsQueryInto,
            EntityBoundsCount = _entityBoundsCount,
            HiddenEntityIds = _gripDrag.HiddenEntityIds
        };
    }
}
