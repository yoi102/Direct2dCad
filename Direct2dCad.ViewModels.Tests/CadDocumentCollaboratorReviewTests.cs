using Direct2dCad.Db;
using Direct2dCad.Db.Cad;
using Direct2dCad.Db.Cad.Settings;
using Direct2dCad.Db.Geometry;
using Direct2dCad.Rendering;
using Direct2dCad.Rendering.Transient;

namespace Direct2dCad.ViewModels.Tests;

// The collaborators split out of CadDocumentViewModel, exercised without a view model.
public sealed class CadDocumentCollaboratorReviewTests
{
    [Fact]
    public void RenderRequestsWithoutASchedulerRenderAtOnce()
    {
        var frames = new List<CadRenderRequest>();
        var queue = new CadRenderRequestQueue(frames.Add);

        queue.Request(CadRenderInvalidation.Full, drawGripHandles: false, updateHandleScene: true, baseSceneChanged: false);

        var frame = Assert.Single(frames);
        Assert.True(frame.Invalidation.IsFull);
        Assert.False(frame.DrawGripHandles);
        Assert.True(frame.UpdateHandleScene);
        Assert.False(frame.BaseSceneChanged);
        Assert.False(queue.HasPendingRender);
    }

    [Fact]
    public void ScheduledRequestsCoalesceIntoOneFrameThatAccumulatesTheFlags()
    {
        var frames = new List<CadRenderRequest>();
        var callbacks = new List<Action>();
        var queue = new CadRenderRequestQueue(frames.Add);
        queue.SetScheduler(callbacks.Add);

        queue.Request(CadRenderInvalidation.FromScreenRect(new CadScreenRect(0, 0, 10, 10)), true, true, false);
        queue.Request(CadRenderInvalidation.FromScreenRect(new CadScreenRect(20, 0, 10, 10)), false, false, true);

        Assert.Single(callbacks);
        Assert.Empty(frames);
        callbacks[0]();
        var frame = Assert.Single(frames);
        Assert.False(frame.Invalidation.IsFull);
        Assert.False(frame.DrawGripHandles); // The latest request decides.
        Assert.True(frame.UpdateHandleScene);
        Assert.True(frame.BaseSceneChanged);

        // The next frame starts from scratch.
        queue.Request(CadRenderInvalidation.Full, true, false, false);
        callbacks[^1]();
        Assert.False(frames[^1].UpdateHandleScene);
        Assert.False(frames[^1].BaseSceneChanged);
    }

    [Fact]
    public void ReplacingTheSchedulerOrClosingDropsCallbacksAlreadyHandedOut()
    {
        var frames = new List<CadRenderRequest>();
        var first = new List<Action>();
        var second = new List<Action>();
        var queue = new CadRenderRequestQueue(frames.Add);
        queue.SetScheduler(first.Add);
        queue.Request(CadRenderInvalidation.Full, true, true, true);

        queue.SetScheduler(second.Add);
        first[0]();
        Assert.Empty(frames);
        Assert.Single(second); // The pending frame moved to the new scheduler.

        queue.Close();
        second[0]();
        queue.Request(CadRenderInvalidation.Full, true, true, true);
        Assert.False(queue.HasPendingRender);
        queue.SetScheduler(null);
        Assert.Empty(frames);
    }

    [Fact]
    public void RenderFpsOverlayDefaultsToHidden()
    {
        using var context = new CadToolboxTestContext();
        Assert.False(context.Document.ShowFramesPerSecond);
    }

    [Fact]
    public void TheDrawingLayerFallsBackToTheFirstLayerByPriorityAndRemembersIt()
    {
        var document = CadDocument.Create("Layers");
        var low = document.CreateLayer("Low", CadColor.Black, CadLineWeight.Default);
        var high = document.CreateLayer("High", CadColor.Black, CadLineWeight.Default);
        document.DocumentSettings.LayerDrawingPriority.SetDefaultPriority(10);
        document.DocumentSettings.LayerDrawingPriority.SetPriority(high, -1);
        var choice = new CadDrawingLayerChoice { DrawingLayerId = low, PasteTargetLayerId = new LayerId(999) };

        Assert.Equal(low, choice.ResolveDrawingLayerId(document));
        Assert.True(document.RemoveLayer(low));
        Assert.Equal(high, choice.ResolveDrawingLayerId(document));
        Assert.Equal(high, choice.DrawingLayerId);
        Assert.Equal(high, choice.ResolvePasteTargetLayerId(document));
        Assert.Equal(high, choice.PasteTargetLayerId);
        Assert.Equal(LayerId.Default, CadDrawingLayerChoice.ResolveExisting(document, LayerId.Default));
    }

    [Fact]
    public void ALockedLayerIsRejectedWithItsName()
    {
        var document = CadDocument.Create("Layers");
        var layerId = document.CreateLayer("Walls", CadColor.Black, CadLineWeight.Default);

        Assert.Null(CadDrawingLayerChoice.DescribeRejection(document, layerId));
        document.GetLayer(layerId).SetLocked(true);
        Assert.Contains("Walls", CadDrawingLayerChoice.DescribeRejection(document, layerId));
    }

    [Fact]
    public void WithoutALayoutViewportTheMapperUsesTheScreenViewport()
    {
        var screen = new CadViewport();
        screen.SetSize(800, 600);
        screen.SetView(2, new CadPointD(100, 500));
        var mapper = new CadInteractionViewportMapper();

        Assert.Same(screen, mapper.Viewport(screen, null));
        Assert.Equal(2, CadInteractionViewportMapper.Zoom(screen, null));
        Assert.Equal(1, CadInteractionViewportMapper.EntityLineWeightWorldScale(null));
        var world = CadInteractionViewportMapper.ScreenToWorld(screen, null, new CadPointD(300, 100));
        Assert.Equal(screen.ScreenToWorld(new CadPointD(300, 100)), world);
        Assert.Equal(new CadPointD(300, 100), CadInteractionViewportMapper.WorldToScreen(screen, null, world));
    }

    [Fact]
    public void ThroughALayoutViewportTheMapperRoundTripsModelPointsAndScalesTheZoom()
    {
        var (screen, viewport) = LayoutViewport(rotationRadians: 0);
        var mapper = new CadInteractionViewportMapper();

        Assert.Equal(screen.Zoom * 0.5, CadInteractionViewportMapper.Zoom(screen, viewport), 12);
        Assert.Equal(2, CadInteractionViewportMapper.EntityLineWeightWorldScale(viewport), 12);
        var model = new CadPointD(130, 75);
        var onScreen = CadInteractionViewportMapper.WorldToScreen(screen, viewport, model);
        AssertNear(model, CadInteractionViewportMapper.ScreenToWorld(screen, viewport, onScreen));
        // Unrotated, the interaction viewport maps model space exactly as the layout viewport does.
        var interaction = mapper.Viewport(screen, viewport);
        Assert.NotSame(screen, interaction);
        AssertNear(onScreen, interaction.WorldToScreen(model));
        Assert.Same(interaction, mapper.Viewport(screen, viewport));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(0.7)]
    public void ZoomingAboutAPaperPointKeepsTheModelPointUnderIt(double rotationRadians)
    {
        var (_, viewport) = LayoutViewport(rotationRadians);
        var paperPoint = new CadPointD(80, 60);
        var before = CadLayoutViewportMapper.PaperToModel(viewport, paperPoint);

        var target = CadLayoutViewportFraming.ZoomAbout(viewport, paperPoint, 1.1);

        Assert.Equal(viewport.Scale * 1.1, target.Scale, 12);
        viewport.SetView(viewport.Bounds, target.ModelCenter, target.Scale, viewport.RotationRadians);
        AssertNear(before, CadLayoutViewportMapper.PaperToModel(viewport, paperPoint));
        Assert.Equal(CadLayoutViewportFraming.MaximumScale, CadLayoutViewportFraming.ZoomAbout(viewport, paperPoint, 1e12).Scale);
    }

    [Fact]
    public void FittingModelSpaceUsesNinetyPercentOfTheViewportAndIgnoresHiddenAndPaperEntities()
    {
        var document = CadDocument.Create("Fit");
        Assert.Equal((CadPointD.Origin, 1.0), CadLayoutViewportFraming.FitModel(document, CadRectD.FromXYWH(0, 0, 100, 50)));

        document.AddLine(new CadPointD(0, 0), new CadPointD(200, 0));
        document.AddLine(new CadPointD(0, 0), new CadPointD(0, 50));
        var hidden = document.AddLine(new CadPointD(0, 0), new CadPointD(5000, 0));
        hidden.SetVisible(false);
        var (center, scale) = CadLayoutViewportFraming.FitModel(document, CadRectD.FromXYWH(0, 0, 100, 50));

        AssertNear(new CadPointD(100, 25), center);
        Assert.Equal(Math.Min(100 * 0.9 / 200, 50 * 0.9 / 50), scale, 12);
    }

    [Theory]
    [InlineData(CadObjectSnapModes.Center, typeof(CadTransientCircle), 1)]
    [InlineData(CadObjectSnapModes.Midpoint, typeof(CadTransientPolyline), 1)]
    [InlineData(CadObjectSnapModes.Endpoint, typeof(CadTransientRectangle), 1)]
    [InlineData(CadObjectSnapModes.Intersection, typeof(CadTransientLine), 2)]
    public void EachSnapKindHasItsOwnMarker(CadObjectSnapModes kind, Type itemType, int count)
    {
        var items = new List<CadTransientItem>();

        CadObjectSnapMarker.Add(items, new CadPointD(10, 10), kind, zoom: 2, CadColor.Black);

        Assert.Equal(count, items.Count);
        Assert.All(items, item => Assert.IsType(itemType, item));
        if (items[0] is CadTransientCircle circle)
            Assert.Equal(CadObjectSnapMarker.HalfSizePixels / 2, circle.Radius);
    }

    private static (CadViewport Screen, CadLayoutViewport Viewport) LayoutViewport(double rotationRadians)
    {
        var screen = new CadViewport();
        screen.SetSize(800, 600);
        screen.SetView(3, new CadPointD(50, 550));
        var document = CadDocument.Create("Layout");
        var layoutId = document.CreateLayout("Sheet", createDefaultViewport: false);
        var viewportId = document.AddLayoutViewport(layoutId, CadRectD.FromXYWH(20, 20, 160, 120),
            new CadPointD(100, 80), 0.5, rotationRadians);
        return (screen, document.GetLayout(layoutId).GetViewport(viewportId));
    }

    private static void AssertNear(CadPointD expected, CadPointD actual)
    {
        Assert.Equal(expected.X, actual.X, 9);
        Assert.Equal(expected.Y, actual.Y, 9);
    }
}
