using System.Diagnostics;
using Direct2dCad.Db;
using Direct2dCad.Db.Cad;
using Direct2dCad.Db.Data.Entities;
using Direct2dCad.Db.Geometry;
using Direct2dCad.Rendering;
using Direct2dCad.Rendering.Direct2D.Hosting;
using Direct2dCad.Rendering.Handles;
using Direct2dCad.Rendering.Transient;

namespace Direct2dCad.Windows.IntegrationTests;

/// <summary>
/// Selecting or dragging a few entities must not switch a large scene off its tiles: only the tiles
/// around those entities are redrawn, in draw order, and the frame matches immediate rendering.
/// </summary>
[Collection("Native zoom pixel comparisons")]
public sealed class SelectionTileReuseIntegrationTests
{
    private static readonly CadColor Highlight = CadColor.FromArgb(255, 30, 200, 255);

    [Fact]
    public void SelectedEntityUnderAFillIsRedrawnInPlaceWhileOtherTilesReplay()
    {
        var (document, selected) = CreateScene();
        using var cached = CreateHost(document, prepare: true);
        using var immediate = CreateHost(document, prepare: false);
        var handles = new CadHandleScene();
        handles.Replace([new CadSelectionEntityReference(selected.Id, selected.Bounds, CadVectorD.Zero,
            new(Highlight, CadColor.Transparent, Size: 0, StrokeWidth: 3))]);
        cached.SetHandleScene(handles);
        immediate.SetHandleScene(handles);

        AssertSameFrame(cached, immediate);
    }

    [Fact]
    public void DraggedEntityIsHiddenAndPreviewedInPlaceWhileOtherTilesReplay()
    {
        var (document, selected) = CreateScene();
        using var cached = CreateHost(document, prepare: true);
        using var immediate = CreateHost(document, prepare: false);
        var hidden = new HashSet<EntityId> { selected.Id };
        var transient = new CadTransientScene();
        transient.Replace([new CadTransientGroup(
            [new CadTransientEntityReference(selected.Id, CadVectorD.Zero, new(Highlight, StrokeWidth: 3))],
            // Far enough that the source and destination regions are separate.
            CadMatrixD.CreateTranslation(60, -45))]);
        foreach (var host in new[] { cached, immediate })
        {
            host.SetRenderOptions(Options(hidden));
            host.SetTransientScene(transient);
        }

        AssertSameFrame(cached, immediate);
    }

    [Theory]
    [InlineData(512_000.0, 4_000_000.0)]
    [InlineData(512_000.0625, 4_000_000.0625)]
    [InlineData(1_000_000.1875, 16_000_000.0625)]
    public void SelectionFarFromTheOriginIsRedrawnFlushWithTheTilesAroundIt(double originX, double originY)
    {
        // Survey coordinates (millions of units) viewed at 16 pixels per unit: the view offset reaches 2.6e8,
        // which a float holds only to within 16 pixels. The redrawn selection region must be clipped in the
        // same double-precision screen space as the tile pieces it fills, or a seam opens beside it. Origins
        // are whole pixels on screen (tiles at fractional offsets are resampled by design).
        var origin = new CadPointD(originX, originY);
        // 16 pixels per unit is a tile zoom step, so the tiles are drawn 1:1 and the frames can match exactly.
        const double unit = 1 / 16.0;
        var (document, selected) = CreateScene(origin, unit);
        var viewOffset = new CadPointD(Width / 2.0 - 500 - origin.X / unit, Height / 2.0 + 400 + origin.Y / unit);
        using var cached = CreateHost(document, prepare: true, 1 / unit, viewOffset);
        using var immediate = CreateHost(document, prepare: false, 1 / unit, viewOffset);
        var handles = new CadHandleScene();
        handles.Replace([new CadSelectionEntityReference(selected.Id, selected.Bounds, CadVectorD.Zero,
            new(Highlight, CadColor.Transparent, Size: 0, StrokeWidth: 3))]);
        cached.SetHandleScene(handles);
        immediate.SetHandleScene(handles);

        cached.Render(CadRenderInvalidation.Full);
        immediate.Render(CadRenderInvalidation.Full);
        Assert.True(cached.RenderStatistics.TileReplayCount > 0, "The cached host did not replay any tile.");
        var expected = immediate.CaptureBackBufferPixels();
        var actual = cached.CaptureBackBufferPixels();
        var different = 0;
        for (var i = 0; i < expected.Length; i += 4)
            if (expected[i] != actual[i] || expected[i + 1] != actual[i + 1] || expected[i + 2] != actual[i + 2])
                different++;
        Assert.True(different == 0, $"{different} pixels differ; replays {cached.RenderStatistics.TileReplayCount}, submissions {cached.RenderStatistics.EntitySubmissionCount}.");
    }

    [Fact]
    public void ASelectionSpanningMostOfTheViewIsDrawnOnceInsteadOfTileByTile()
    {
        // A selected title-block frame or long diagonal has bounds covering the whole view. Cutting all of it
        // out of the tiles and redrawing it tile by tile submits every entity crossing a tile edge again for
        // each tile, without chunk replay: slower than not using tiles at all.
        var (document, _) = CreateScene();
        var diagonal = document.AddLine(new(-40, 5), new(1040, 795));
        using var cached = CreateHost(document, prepare: true);
        using var immediate = CreateHost(document, prepare: false);
        var handles = new CadHandleScene();
        handles.Replace([new CadSelectionEntityReference(diagonal.Id, diagonal.Bounds, CadVectorD.Zero,
            new(Highlight, CadColor.Transparent, Size: 0, StrokeWidth: 3))]);
        cached.SetHandleScene(handles);
        immediate.SetHandleScene(handles);

        cached.Render(CadRenderInvalidation.Full);
        immediate.Render(CadRenderInvalidation.Full);
        Assert.Equal(0, cached.RenderStatistics.TileReplayCount);
        Assert.True(cached.RenderStatistics.EntitySubmissionCount <= immediate.RenderStatistics.EntitySubmissionCount,
            $"{cached.RenderStatistics.EntitySubmissionCount} submissions against {immediate.RenderStatistics.EntitySubmissionCount}.");
        Assert.Equal(immediate.CaptureBackBufferPixels(), cached.CaptureBackBufferPixels());
    }

    [Fact]
    public void AWideSelectionStrokeIsRedrawnWhole()
    {
        // The selection stroke width is a user setting with no upper limit. A highlight wider than the fixed
        // allowance around the selected entity was cut off where the redrawn region met the tiles.
        var (document, selected) = CreateScene();
        using var cached = CreateHost(document, prepare: true);
        using var immediate = CreateHost(document, prepare: false);
        var handles = new CadHandleScene();
        handles.Replace([new CadSelectionEntityReference(selected.Id, selected.Bounds, CadVectorD.Zero,
            new(Highlight, CadColor.Transparent, Size: 0, StrokeWidth: 120))]);
        cached.SetHandleScene(handles);
        immediate.SetHandleScene(handles);

        cached.Render(CadRenderInvalidation.Full);
        immediate.Render(CadRenderInvalidation.Full);
        Assert.Equal(immediate.CaptureBackBufferPixels(), cached.CaptureBackBufferPixels());
    }

    private static void AssertSameFrame(Direct2DImageRenderHost cached, Direct2DImageRenderHost immediate)
    {
        cached.Render(CadRenderInvalidation.Full);
        immediate.Render(CadRenderInvalidation.Full);
        Assert.True(cached.RenderStatistics.TileReplayCount > 0, "The cached host did not replay any tile.");
        Assert.Equal(0, immediate.RenderStatistics.TileReplayCount);
        Assert.True(cached.RenderStatistics.EntitySubmissionCount < immediate.RenderStatistics.EntitySubmissionCount,
            "Tiles away from the selection should replace entity submission.");
        Assert.Equal(immediate.CaptureBackBufferPixels(), cached.CaptureBackBufferPixels());
    }

    private static (CadDocument Document, CadLine Selected) CreateScene() => CreateScene(default, 1);

    /// <summary>The scene at <paramref name="origin"/>, <paramref name="unit"/> world units per layout unit.</summary>
    private static (CadDocument Document, CadLine Selected) CreateScene(CadPointD origin, double unit)
    {
        var document = CadDocument.Create("Selection over tiles");
        document.GetLayer(LayerId.Default).SetColor(CadColor.Red);
        for (var i = 0; i < 2_000; i++)
        {
            var x = i % 50 * 20 + .3;
            var y = i / 50 * 20 + .3;
            document.AddLine(At(x, y), At(x + 13.6, y + 8.7));
        }

        // The selected line is partly covered by a fill drawn after it, so draw order shows in the pixels.
        var selected = document.AddLine(At(470.3, 390.4), At(530.7, 415.2));
        var fill = document.CreateSolidFillStyle("Cover", CadColor.Green);
        var corner = At(500.2, 380.1);
        document.AddRectangle(CadRectD.FromXYWH(corner.X, corner.Y, 14.4 * unit, 45.3 * unit), fillStyleId: fill);
        return (document, selected);

        CadPointD At(double x, double y) => new(origin.X + x * unit, origin.Y + y * unit);
    }

    private static CadRenderOptions Options(IReadOnlySet<EntityId>? hidden = null) => new()
    {
        DrawGrid = false, DrawOrigin = false, DrawGripHandles = false,
        IsAntialiasingEnabled = false, IsLevelOfDetailEnabled = false,
        EnableGeometryRealizations = false, IsBackgroundChunkRecordingEnabled = false,
        HiddenEntityIds = hidden ?? CadRenderOptions.NoHiddenEntities
    };

    private static Direct2DImageRenderHost CreateHost(CadDocument document, bool prepare) =>
        CreateHost(document, prepare, 1, new(Width / 2.0 - 500, Height / 2.0 + 400));

    private static Direct2DImageRenderHost CreateHost(CadDocument document, bool prepare, double zoom, CadPointD offset)
    {
        // A view spanning several 512-pixel tiles around the selected line.
        var viewport = new CadViewport();
        viewport.SetSize(Width, Height);
        viewport.SetView(zoom, offset);
        var host = new Direct2DImageRenderHost();
        host.AttachImageSource(new ImageSource());
        host.SetSize(Width, Height);
        host.SetScene(document, viewport, prepareResourcesInBackground: false);
        host.SetRenderOptions(Options());
        if (prepare)
        {
            var watch = Stopwatch.StartNew();
            while (host.PrepareRenderCacheStep())
                if (watch.Elapsed > TimeSpan.FromSeconds(20))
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
