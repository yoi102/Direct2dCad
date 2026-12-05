using System.Diagnostics;
using Direct2dCad.Db;
using Direct2dCad.Db.Cad;
using Direct2dCad.Db.Data.Entities;
using Direct2dCad.Db.Geometry;
using Direct2dCad.Indexing;
using Direct2dCad.Rendering;
using Direct2dCad.Rendering.Direct2D.Hosting;
using Direct2dCad.Rendering.Handles;

namespace Direct2dCad.Windows.IntegrationTests;

/// <summary>
/// A selected border frame has bounds covering the whole view and nothing inside them. Cutting the bounds out of
/// the tiles drew the whole view without tiles for as long as the frame stayed selected; only the strips its
/// edges run through are cut out, and everything else still comes from tiles. Every frame must match the one
/// drawn without tiles.
/// </summary>
[Collection("Native zoom pixel comparisons")]
public sealed class SelectionFrameTileReuseTests
{
    private static readonly CadColor Highlight = CadColor.FromArgb(255, 30, 200, 255);

    [Theory]
    [InlineData(0, 0)]
    [InlineData(40, 40)]
    [InlineData(60, 25)]
    public void ASelectedHollowRectangleAroundTheViewKeepsTheTilesInsideIt(double radiusX, double radiusY)
    {
        var document = CreateScene();
        var frame = document.AddRectangle(CadRectD.FromXYWH(20.5, 20.5, 960, 760), radiusX, radiusY);

        AssertTilesReplayAroundTheSelection(document, frame);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void ASelectedPolylineFrameKeepsTheTilesInsideIt(bool closed)
    {
        var document = CreateScene();
        // Open, the last side is missing: the tiles under it stay whole as well.
        var frame = document.AddPolyline(
            [new(20.5, 20.5), new(980.5, 20.5), new(980.5, 780.5), new(20.5, 780.5)], closed);

        AssertTilesReplayAroundTheSelection(document, frame);
    }

    [Fact]
    public void AFrameDraggedAsASelectionIsCutOutWhereItIsAndWhereItIsDrawn()
    {
        var document = CreateScene();
        var frame = document.AddRectangle(CadRectD.FromXYWH(120.5, 120.5, 700, 500));

        // Further than the strips are padded, or the strips where the frame is would cover where it is drawn.
        AssertTilesReplayAroundTheSelection(document, frame, new CadVectorD(130, -90), maximumSubmissions: 1_500);
    }

    [Fact]
    public void ContentCrossingTheCornerOfASelectedFrameIsDrawnOnce()
    {
        // The strips of two sides overlap at the corner. Content drawn in both would be drawn twice there:
        // a translucent fill comes out darker.
        var document = CreateScene();
        var translucent = document.CreateSolidFillStyle("Glass", CadColor.FromArgb(96, 0, 160, 0));
        document.AddRectangle(CadRectD.FromXYWH(2.5, 2.5, 60, 60), fillStyleId: translucent);
        document.AddRectangle(CadRectD.FromXYWH(940.5, 740.5, 70, 55), fillStyleId: translucent);
        var frame = document.AddRectangle(CadRectD.FromXYWH(20.5, 20.5, 960, 760));

        AssertTilesReplayAroundTheSelection(document, frame);
    }

    [Fact]
    public void AFilledRectangleIsCutOutWhole()
    {
        // The highlight tints the fill, so the inside of a filled frame changes with the selection.
        var document = CreateScene();
        var fill = document.CreateSolidFillStyle("Paper", CadColor.FromArgb(255, 40, 40, 40));
        var frame = document.AddRectangle(CadRectD.FromXYWH(20.5, 20.5, 960, 760), fillStyleId: fill);

        AssertSameFrame(document, Selection(frame), out var cached);
        Assert.Equal(0, cached.TileReplayCount);
    }

    [Fact]
    public void ARotatedRectangleIsCutOutByItsBounds()
    {
        // Its sides do not run along its unrotated frame.
        var document = CreateScene();
        var frame = document.AddRectangle(CadRectD.FromXYWH(250.5, 200.5, 500, 400));
        frame.SetRotation(Math.PI / 5);

        AssertSameFrame(document, Selection(frame), out _);
    }

    [Fact]
    public void SelectedLinesThatCrossAreStillCutOutOfTheTiles()
    {
        // Regions that cross cut each other into pieces: five lines one way and six the other, far enough apart
        // to stay separate, make 41 where 32 are allowed. They merge into the box around them, a third of the
        // view, instead of giving the tiles up.
        var document = CreateScene();
        var lines = new List<CadEntity>();
        for (var i = 0; i < 5; i++)
            lines.Add(document.AddLine(new(300.5, 150.5 + i * 100), new(800.5, 150.5 + i * 100)));
        for (var i = 0; i < 6; i++)
            lines.Add(document.AddLine(new(300.5 + i * 100, 100.5), new(300.5 + i * 100, 600.5)));

        AssertSameFrame(document, Selection([.. lines]), out var cached);
        Assert.True(cached.TileReplayCount > 0, "Crossing selected lines switched the view off its tiles.");
    }

    [Fact]
    public void AStripThroughManyEntitiesReplaysTheirChunksInsteadOfDrawingEachEntity()
    {
        // The strip along a side of the frame crosses the whole drawing. With more entities in it than a chunk
        // holds, the chunks recorded for the tiles are replayed there.
        var document = CadDocument.Create("Dense");
        document.GetLayer(LayerId.Default).SetColor(CadColor.Red);
        for (var i = 0; i < 12_000; i++)
        {
            var x = i % 200 * 5 + .3;
            var y = i / 200 * 5 + 100.3;
            document.AddLine(new(x, y), new(x + 3.6, y + 2.7));
        }
        var frame = document.AddRectangle(CadRectD.FromXYWH(20.5, 110.5, 960, 280));
        var index = new CadSpatialIndex();
        index.Rebuild(document);

        using var cached = CreateHost(document, prepare: true, Options(index));
        using var immediate = CreateHost(document, prepare: false, Options());
        cached.Render(CadRenderInvalidation.Full);
        Assert.Equal(0, cached.RenderStatistics.CommandListReplayCount);
        var handles = Selection(frame);
        cached.SetHandleScene(handles);
        immediate.SetHandleScene(handles);
        cached.Render(CadRenderInvalidation.Full);
        immediate.Render(CadRenderInvalidation.Full);

        Assert.True(cached.RenderStatistics.TileReplayCount > 0, "The cached host did not replay any tile.");
        Assert.True(cached.RenderStatistics.CommandListReplayCount > 0, "No chunk was replayed in the strips.");
        Assert.True(cached.RenderStatistics.EntitySubmissionCount < immediate.RenderStatistics.EntitySubmissionCount / 4,
            $"{cached.RenderStatistics.EntitySubmissionCount} entities were drawn one by one, of {immediate.RenderStatistics.EntitySubmissionCount}.");
        Assert.Equal(immediate.CaptureBackBufferPixels(), cached.CaptureBackBufferPixels());
    }

    private static void AssertTilesReplayAroundTheSelection(
        CadDocument document,
        CadEntity frame,
        CadVectorD offset = default,
        int maximumSubmissions = 1_000)
    {
        AssertSameFrame(document, Selection(offset, frame), out var cached);
        Assert.True(cached.TileReplayCount > 0, "Selecting the frame switched the view off its tiles.");
        // Only what the strips touch is drawn entity by entity; the scene has 2,000 lines.
        Assert.True(cached.EntitySubmissionCount < maximumSubmissions, $"{cached.EntitySubmissionCount} entities were drawn one by one.");
    }

    private static void AssertSameFrame(CadDocument document, CadHandleScene handles, out CadRenderStatistics cachedStatistics)
    {
        using var cached = CreateHost(document, prepare: true, Options());
        using var immediate = CreateHost(document, prepare: false, Options());
        cached.SetHandleScene(handles);
        immediate.SetHandleScene(handles);
        cached.Render(CadRenderInvalidation.Full);
        immediate.Render(CadRenderInvalidation.Full);
        cachedStatistics = cached.RenderStatistics;
        Assert.Equal(0, immediate.RenderStatistics.TileReplayCount);
        var expected = immediate.CaptureBackBufferPixels();
        var actual = cached.CaptureBackBufferPixels();
        var different = 0;
        for (var i = 0; i < expected.Length; i += 4)
            if (expected[i] != actual[i] || expected[i + 1] != actual[i + 1] || expected[i + 2] != actual[i + 2])
                different++;
        Assert.True(different == 0,
            $"{different} pixels differ; tile replays {cachedStatistics.TileReplayCount}, submissions {cachedStatistics.EntitySubmissionCount}.");
    }

    private static CadHandleScene Selection(params CadEntity[] entities) => Selection(default, entities);

    private static CadHandleScene Selection(CadVectorD offset, params CadEntity[] entities)
    {
        var handles = new CadHandleScene();
        handles.Replace(entities.Select(entity => (CadHandleItem)new CadSelectionEntityReference(entity.Id, entity.Bounds,
            offset, new(Highlight, CadColor.Transparent, Size: 0, StrokeWidth: 3))).ToArray());
        return handles;
    }

    /// <summary>2,000 short lines over the view, which spans several 512-pixel tiles.</summary>
    private static CadDocument CreateScene()
    {
        var document = CadDocument.Create("Frame over tiles");
        document.GetLayer(LayerId.Default).SetColor(CadColor.Red);
        for (var i = 0; i < 2_000; i++)
        {
            var x = i % 50 * 20 + .3;
            var y = i / 50 * 20 + .3;
            document.AddLine(new(x, y), new(x + 13.6, y + 8.7));
        }
        return document;
    }

    private static CadRenderOptions Options(CadSpatialIndex? index = null) => new()
    {
        DrawGrid = false, DrawOrigin = false, DrawGripHandles = false,
        IsAntialiasingEnabled = false, IsLevelOfDetailEnabled = false,
        EnableGeometryRealizations = false,
        EntityBoundsQuery = index is null ? null : index.Query,
        EntityBoundsQueryInto = index is null ? null : index.Query,
        EntityBoundsCount = index is null ? null : index.CountIntersecting
    };

    private static Direct2DImageRenderHost CreateHost(CadDocument document, bool prepare, CadRenderOptions options)
    {
        // Zoom 1 is a tile zoom step and the offset is whole pixels, so tiles are drawn 1:1 and frames can match.
        var viewport = new CadViewport();
        viewport.SetSize(Width, Height);
        viewport.SetView(1, new(Width / 2.0 - 500, Height / 2.0 + 400));
        var host = new Direct2DImageRenderHost();
        host.AttachImageSource(new ImageSource());
        host.SetSize(Width, Height);
        host.SetScene(document, viewport, prepareResourcesInBackground: false);
        host.SetRenderOptions(options);
        if (prepare)
        {
            var watch = Stopwatch.StartNew();
            while (host.PrepareRenderCacheStep())
                if (watch.Elapsed > TimeSpan.FromSeconds(30))
                    throw new TimeoutException("The tile cache did not become ready.");
        }
        return host;
    }

    private const int Width = 1100;
    private const int Height = 800;

    private sealed class ImageSource : ID3D11ImageSource
    {
        public int SurfaceWidth => Width;
        public int SurfaceHeight => Height;
        public void SetSize(int width, int height) { }
        public void SetSurface(nint surface9Ptr) { }
        public void Present(Action presentAction, IReadOnlyList<IntRect>? dirtyRects = null) => presentAction();
        public void Invalidate() { }
        public void Invalidate(IntRect dirtyRect) { }
        public void Invalidate(IReadOnlyList<IntRect> dirtyRects) { }
    }
}
