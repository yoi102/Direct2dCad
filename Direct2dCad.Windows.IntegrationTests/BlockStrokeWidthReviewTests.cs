using System.Diagnostics;
using Direct2dCad.Db;
using Direct2dCad.Db.Cad;
using Direct2dCad.Db.Data.Entities;
using Direct2dCad.Db.Geometry;
using Direct2dCad.Rendering;
using Direct2dCad.Rendering.Direct2D.Hosting;
using Direct2dCad.Rendering.Handles;

namespace Direct2dCad.Windows.IntegrationTests;

/// <summary>
/// A line weight is not block geometry: a line inside a block reference is as wide on screen (model space) or
/// on paper (layouts) as the same line outside it, whatever the insertion scale and nesting. Children were
/// stroked with the parent view's pen under the reference transform, which scaled the pen by the insertion
/// scale: a 1 mm line came out ten times as wide in a block inserted at scale 10.
/// </summary>
[Collection("Native zoom pixel comparisons")]
[Trait("Category", "WindowsIntegration")]
public sealed class BlockStrokeWidthReviewTests
{
    private const int Size = 256;
    private const double Zoom = 4;
    // World (0, 0) lands on screen (48, 200) and world y points up: x -12..52 and y -14..50 are in view.
    private static readonly CadPointD Origin = new(48, 200);
    private static readonly CadLineWeight Weight = new(1.0);
    private static readonly CadColor Highlight = CadColor.FromArgb(255, 255, 214, 92);

    [Theory]
    [InlineData(0.1, 1.0)]
    [InlineData(1.0, 1.0)]
    [InlineData(10.0, 1.0)]
    [InlineData(100.0, 1.0)]
    [InlineData(10.0, 10.0)]
    public void BlockChildLinesKeepThePlainLineWidthAtAnyInsertionScale(double scale, double nestedScale)
    {
        // Nested 10 x 10: the line sits in a block inserted at 10 inside a block inserted at 10.
        var document = CadDocument.Create("Scaled block strokes");
        AddLine(document, new(0, 0), new(40, 0));
        var total = scale * nestedScale;
        var inner = document.CreateBlockDefinition("Inner", CadPointD.Origin);
        document.MoveEntityToBlock(AddLine(document, new(0, 0), new(40 / total, 0)).Id, inner);
        var placed = inner;
        if (nestedScale != 1.0)
        {
            placed = document.CreateBlockDefinition("Outer", CadPointD.Origin);
            document.AddBlockReference(inner, CadPointD.Origin, scaleX: nestedScale, scaleY: nestedScale,
                ownerBlockId: placed);
        }
        document.AddBlockReference(placed, new(0, 15), scaleX: scale, scaleY: scale);

        var pixels = RenderOffscreen(document, CreateViewport()).Pixels;

        var plain = RowThickness(pixels, Size, WorldToScreen(new(20, 0)));
        Assert.InRange(plain, 3, 5);
        Assert.InRange(RowThickness(pixels, Size, WorldToScreen(new(20, 15))), plain - 1, plain + 1);
    }

    [Fact]
    public void NonUniformBlockLinesKeepThePlainLineWidthInBothDirections()
    {
        // A straight line is compensated by the scale across it: a horizontal line in a 10 x 1 block is not
        // widened at all and a vertical one ten times; both must come out as wide as a plain line.
        var document = CadDocument.Create("Non-uniform block strokes");
        AddLine(document, new(0, 0), new(20, 0));
        AddLine(document, new(30, -12), new(30, -2));
        var wide = document.CreateBlockDefinition("Wide", CadPointD.Origin);
        document.MoveEntityToBlock(AddLine(document, new(0, 0), new(2, 0)).Id, wide);
        document.MoveEntityToBlock(AddLine(document, new(0.4, 1), new(0.4, 6)).Id, wide);
        document.AddBlockReference(wide, new(0, 15), scaleX: 10, scaleY: 1);
        var tall = document.CreateBlockDefinition("Tall", CadPointD.Origin);
        document.MoveEntityToBlock(AddLine(document, new(0, 0), new(18, 0)).Id, tall);
        document.MoveEntityToBlock(AddLine(document, new(10, 0.02), new(10, 0.2)).Id, tall);
        document.AddBlockReference(tall, new(30, 25), scaleX: 1, scaleY: 100);

        var pixels = RenderOffscreen(document, CreateViewport()).Pixels;

        var plain = RowThickness(pixels, Size, WorldToScreen(new(10, 0)));
        Assert.InRange(plain, 3, 5);
        Assert.InRange(ColumnThickness(pixels, Size, WorldToScreen(new(30, -7))), plain - 1, plain + 1);
        Assert.InRange(RowThickness(pixels, Size, WorldToScreen(new(10, 15))), plain - 1, plain + 1);
        Assert.InRange(ColumnThickness(pixels, Size, WorldToScreen(new(4, 18.5))), plain - 1, plain + 1);
        Assert.InRange(RowThickness(pixels, Size, WorldToScreen(new(35, 25))), plain - 1, plain + 1);
        Assert.InRange(ColumnThickness(pixels, Size, WorldToScreen(new(40, 36))), plain - 1, plain + 1);
    }

    [Fact]
    public void DashedBlockLinesKeepTheirWidthAndScaleTheirDashesWithTheBlock()
    {
        // The pen is undone, the dash pattern is not: line-type lengths are in the definition's units and scale
        // with the reference like its geometry, as vector print draws them. A [1, -1] pattern in a block at
        // scale 10 must look exactly like the same line exploded out of it, a [10, -10] pattern ten times as long.
        const int width = 300;
        var document = CadDocument.Create("Dashed block strokes");
        var outside = document.CreateGraphicStyle("dash10", CadColor.Red, Weight,
            document.CreateLineType("dash10", [10, -10]));
        var inside = document.CreateGraphicStyle("dash1", CadColor.Red, Weight,
            document.CreateLineType("dash1", [1, -1]));
        document.AddLine(new(0, 0), new(120, 0), graphicStyleId: outside);
        var block = document.CreateBlockDefinition("Dashed", CadPointD.Origin);
        document.MoveEntityToBlock(document.AddLine(new(0, 0), new(12, 0), graphicStyleId: inside).Id, block);
        document.AddBlockReference(block, new(0, 30), scaleX: 10, scaleY: 10);
        var viewport = new CadViewport();
        viewport.SetSize(width, Size);
        viewport.SetView(2, new(20, 200));

        var pixels = RenderOffscreen(document, viewport, width).Pixels;

        var plainAt = Round(viewport.WorldToScreen(new(5, 0)));
        var blockAt = Round(viewport.WorldToScreen(new(5, 30)));
        var plainRuns = LitRuns(pixels, width, plainAt.Y);
        var blockRuns = LitRuns(pixels, width, blockAt.Y);
        // 10 units at zoom 2: 20 pixels on, 20 off.
        Assert.InRange(Median(plainRuns), 18, 22);
        Assert.InRange(Median(blockRuns), Median(plainRuns) - 1, Median(plainRuns) + 1);
        Assert.Equal(plainRuns.Count, blockRuns.Count);
        var plain = RowThickness(pixels, width, plainAt);
        Assert.InRange(plain, 3, 5);
        Assert.InRange(RowThickness(pixels, width, blockAt), plain - 1, plain + 1);
    }

    [Fact]
    public void RecordedBlockDefinitionsKeepThePlainLineWidth()
    {
        // The interactive host records a definition once per view and reference scale and replays it under
        // the reference transform. The recording's pens must undo that scale too, and a reference at another
        // scale must not reuse a recording made with another pen.
        var document = CadDocument.Create("Recorded block strokes");
        AddLine(document, new(0, 0), new(10, 0));
        AddLine(document, new(-8, -12), new(-8, -2));
        var cross = document.CreateBlockDefinition("Cross", CadPointD.Origin);
        document.MoveEntityToBlock(AddLine(document, new(0, 0), new(1, 0)).Id, cross);
        document.MoveEntityToBlock(AddLine(document, new(1.2, 0.2), new(1.2, 1.2)).Id, cross);
        var wide = document.CreateBlockDefinition("Wide", CadPointD.Origin);
        document.MoveEntityToBlock(AddLine(document, new(0, 0), new(1, 0)).Id, wide);
        document.MoveEntityToBlock(AddLine(document, new(1.2, 1), new(1.2, 6)).Id, wide);
        // Two references per key: a definition is recorded once at least two references share it.
        foreach (var y in new[] { 15.0, 30.0 })
        {
            document.AddBlockReference(cross, new(0, y), scaleX: 10, scaleY: 10);
            document.AddBlockReference(wide, new(25, y), scaleX: 10, scaleY: 1);
        }
        document.AddBlockReference(cross, new(40, 0));
        document.AddBlockReference(cross, new(40, -10));

        using var host = new Direct2DImageRenderHost();
        host.AttachImageSource(new ImageSource());
        host.SetSize(Size, Size);
        host.SetScene(document, CreateViewport(), prepareResourcesInBackground: false);
        host.SetRenderOptions(Options());
        host.Render(CadRenderInvalidation.Full);
        AssertWidths(host.CaptureBackBufferPixels());
        var watch = Stopwatch.StartNew();
        while (host.PrepareRenderCacheStep())
            if (watch.Elapsed > TimeSpan.FromSeconds(20))
                throw new TimeoutException("The caches did not become ready.");
        host.Render(CadRenderInvalidation.Full);

        Assert.True(host.RenderStatistics.BlockDefinitionCommandListReplayCount > 0,
            "the references were not drawn from their definition recordings");
        AssertWidths(host.CaptureBackBufferPixels());

        static void AssertWidths(byte[] pixels)
        {
            var plain = RowThickness(pixels, Size, WorldToScreen(new(5, 0)));
            Assert.InRange(plain, 3, 5);
            Assert.InRange(ColumnThickness(pixels, Size, WorldToScreen(new(-8, -7))), plain - 1, plain + 1);
            foreach (var y in new[] { 15.0, 30.0 })
            {
                Assert.InRange(RowThickness(pixels, Size, WorldToScreen(new(5, y))), plain - 1, plain + 1);
                Assert.InRange(ColumnThickness(pixels, Size, WorldToScreen(new(12, y + 7))), plain - 1, plain + 1);
                Assert.InRange(RowThickness(pixels, Size, WorldToScreen(new(30, y))), plain - 1, plain + 1);
                Assert.InRange(ColumnThickness(pixels, Size, WorldToScreen(new(37, y + 3.5))), plain - 1, plain + 1);
            }
            Assert.InRange(RowThickness(pixels, Size, WorldToScreen(new(40.25, 0))), plain - 1, plain + 1);
        }
    }

    [Fact]
    public void SelectedBlockChildrenKeepThePlainLineHighlightWidth()
    {
        // A selected entity is drawn by the selection renderer instead, which walks block children itself.
        var document = CadDocument.Create("Selected block strokes");
        var plain = AddLine(document, new(0, 0), new(40, 0));
        var block = document.CreateBlockDefinition("Tick", CadPointD.Origin);
        document.MoveEntityToBlock(AddLine(document, new(0, 0), new(4, 0)).Id, block);
        var reference = document.AddBlockReference(block, new(0, 15), scaleX: 10, scaleY: 10);
        using var host = new Direct2DImageRenderHost();
        host.AttachImageSource(new ImageSource());
        host.SetSize(Size, Size);
        host.SetScene(document, CreateViewport(), prepareResourcesInBackground: false);
        host.SetRenderOptions(Options());
        var handles = new CadHandleScene();
        handles.Replace([
            new CadSelectionEntityReference(plain.Id, plain.Bounds, CadVectorD.Zero,
                new(Highlight, CadColor.Transparent, Size: 0, StrokeWidth: 2)),
            new CadSelectionEntityReference(reference.Id, reference.Bounds, CadVectorD.Zero,
                new(Highlight, CadColor.Transparent, Size: 0, StrokeWidth: 2))
        ]);
        host.SetHandleScene(handles);
        host.Render(CadRenderInvalidation.Full);
        var pixels = host.CaptureBackBufferPixels();

        var plainWidth = RowThickness(pixels, Size, WorldToScreen(new(20, 0)));
        Assert.InRange(plainWidth, 3, 5);
        Assert.InRange(RowThickness(pixels, Size, WorldToScreen(new(20, 15))), plainWidth - 1, plainWidth + 1);
    }

    [Fact]
    public void LayoutBlockLinesKeepThePlottedLineWeight()
    {
        // In layouts a line weight is a width on paper. Neither a paper-space block's scale nor the scale of a
        // block seen through a model viewport may change it.
        const int width = 600;
        const int height = 420;
        var document = CadDocument.Create("Layout block strokes");
        var layout = document.GetLayout(LayoutId.Default);
        foreach (var view in layout.Viewports.ToArray())
            document.RemoveLayoutViewport(layout.Id, view.Id);
        var viewportId = document.AddLayoutViewport(layout.Id, CadRectD.FromXYWH(10, 10, 130, 180), CadPointD.Origin, 0.5);
        var layoutViewport = layout.GetViewport(viewportId);
        var weight = new CadLineWeight(2.0);
        var definition = document.CreateBlockDefinition("Tick", CadPointD.Origin);
        var child = document.AddLine(new(0, 0), new(8, 0));
        child.SetLineWeight(weight);
        document.MoveEntityToBlock(child.Id, definition);
        // Model space, seen at half scale: a plain line and the block at 20.
        document.AddLine(new(-80, 0), new(80, 0)).SetLineWeight(weight);
        document.AddBlockReference(definition, new(-80, 60), scaleX: 20, scaleY: 20);
        // Paper space: a plain line and the block at 10.
        var paperLine = document.AddLine(new(160, 40), new(260, 40));
        paperLine.SetLineWeight(weight);
        document.MoveEntityToBlock(paperLine.Id, layout.PaperSpaceBlockId);
        document.AddBlockReference(definition, new(160, 80), scaleX: 10, scaleY: 10,
            ownerBlockId: layout.PaperSpaceBlockId);
        var paper = new CadViewport();
        paper.SetSize(width, height);
        paper.SetView(2, new(0, height));

        var pixels = Direct2DOffscreenRenderer.Render(
            document,
            paper,
            new CadRenderOptions
            {
                ActiveLayoutId = layout.Id,
                ActiveOwnerBlockId = layout.PaperSpaceBlockId,
                ActiveLayoutViewportId = null,
                DrawGrid = false,
                DrawOrigin = false,
                DrawGripHandles = false,
                DrawLayoutGuides = false,
                IsAntialiasingEnabled = false
            },
            width,
            height).Pixels;

        ScreenPoint Model(double x, double y) =>
            Round(CadLayoutViewportMapper.ModelToScreen(paper, layoutViewport, new(x, y)));
        // 2 mm on paper at 2 pixels per millimetre.
        var plain = RowThickness(pixels, width, Round(paper.WorldToScreen(new(200, 40))));
        Assert.InRange(plain, 3, 5);
        Assert.InRange(RowThickness(pixels, width, Round(paper.WorldToScreen(new(200, 80)))), plain - 1, plain + 1);
        Assert.InRange(RowThickness(pixels, width, Model(0, 0)), plain - 1, plain + 1);
        Assert.InRange(RowThickness(pixels, width, Model(0, 60)), plain - 1, plain + 1);
    }

    [Fact]
    public void LevelOfDetailJudgesBlockChildrenByTheirPlottedLineWeight()
    {
        // Level of detail drops geometry whose extent and stroke together cover less than a pixel. A child
        // under a 0.1 reference counted its 2 mm stroke as 0.2 mm and was dropped, although it is drawn 2 mm wide.
        const int width = 600;
        const int height = 420;
        var document = CadDocument.Create("Level of detail in blocks");
        var layout = document.GetLayout(LayoutId.Default);
        foreach (var view in layout.Viewports.ToArray())
            document.RemoveLayoutViewport(layout.Id, view.Id);
        var round = new CadStrokeStyle(CadStrokeCap.Round, CadStrokeCap.Round, CadStrokeCap.Round,
            CadStrokeDashStyle.Solid, CadStrokeLineJoin.Round);
        CadLine Dot(CadPointD start, CadPointD end, BlockId owner)
        {
            var line = document.AddLine(start, end);
            line.SetLineWeight(new CadLineWeight(2.0));
            line.SetStrokeStyle(round);
            document.MoveEntityToBlock(line.Id, owner);
            return line;
        }
        // 0.05 mm long on paper (0.1 pixels), 2 mm wide: a dot of about 4 pixels.
        Dot(new(100, 100), new(100.05, 100), layout.PaperSpaceBlockId);
        var definition = document.CreateBlockDefinition("Dots", CadPointD.Origin);
        // A long line keeps the reference itself large enough to be drawn.
        var keep = document.AddLine(new(0, 0), new(1000, 0));
        document.MoveEntityToBlock(keep.Id, definition);
        Dot(new(500, 500), new(500.5, 500), definition);
        document.AddBlockReference(definition, new(150, 50), scaleX: 0.1, scaleY: 0.1,
            ownerBlockId: layout.PaperSpaceBlockId);
        var paper = new CadViewport();
        paper.SetSize(width, height);
        paper.SetView(2, new(0, height));

        // The interactive host: offscreen rendering (printing) draws everything at full detail.
        using var host = new Direct2DImageRenderHost();
        host.AttachImageSource(new ImageSource(width, height));
        host.SetSize(width, height);
        host.SetScene(document, paper, prepareResourcesInBackground: false);
        host.SetRenderOptions(new CadRenderOptions
        {
            ActiveLayoutId = layout.Id,
            ActiveOwnerBlockId = layout.PaperSpaceBlockId,
            DrawGrid = false,
            DrawOrigin = false,
            DrawGripHandles = false,
            DrawLayoutGuides = false,
            IsAntialiasingEnabled = false,
            IsLevelOfDetailEnabled = true
        });
        host.Render(CadRenderInvalidation.Full);
        var pixels = host.CaptureBackBufferPixels();

        int LitAround(CadPointD paperPoint)
        {
            var at = Round(paper.WorldToScreen(paperPoint));
            var count = 0;
            for (var y = at.Y - 8; y <= at.Y + 8; y++)
            for (var x = at.X - 8; x <= at.X + 8; x++)
                count += IsLit(pixels, width, x, y) ? 1 : 0;
            return count;
        }
        var plain = LitAround(new(100, 100));
        Assert.InRange(plain, 6, 40);
        Assert.InRange(LitAround(new(200, 100)), plain / 2, plain * 2);
    }

    private static CadLine AddLine(CadDocument document, CadPointD start, CadPointD end)
    {
        var line = document.AddLine(start, end);
        line.SetLineWeight(Weight);
        return line;
    }

    private readonly record struct ScreenPoint(int X, int Y);

    private static ScreenPoint Round(CadPointD point) => new((int)Math.Round(point.X), (int)Math.Round(point.Y));

    private static ScreenPoint WorldToScreen(CadPointD world) => Round(CreateViewport().WorldToScreen(world));

    private static CadViewport CreateViewport()
    {
        var viewport = new CadViewport();
        viewport.SetSize(Size, Size);
        viewport.SetView(Zoom, Origin);
        return viewport;
    }

    private static CadRenderOptions Options() => new()
    {
        DrawGrid = false,
        DrawOrigin = false,
        DrawGripHandles = false,
        IsAntialiasingEnabled = false
    };

    private static Direct2DRenderedFrame RenderOffscreen(CadDocument document, CadViewport viewport, int width = Size) =>
        Direct2DOffscreenRenderer.Render(document, viewport, Options(), width, Size);

    private static bool IsLit(byte[] bgra, int width, int x, int y)
    {
        var index = (y * width + x) * 4;
        return Math.Abs(bgra[index] - bgra[0]) + Math.Abs(bgra[index + 1] - bgra[1]) +
               Math.Abs(bgra[index + 2] - bgra[2]) > 96;
    }

    // Drawn pixels in the column through a horizontal line, within 25 rows of where it should be.
    private static int RowThickness(byte[] bgra, int width, ScreenPoint at)
    {
        var height = bgra.Length / 4 / width;
        var count = 0;
        for (var y = Math.Max(0, at.Y - 25); y <= Math.Min(height - 1, at.Y + 25); y++)
            count += IsLit(bgra, width, at.X, y) ? 1 : 0;
        return count;
    }

    // Drawn pixels in the row through a vertical line, within 25 columns of where it should be.
    private static int ColumnThickness(byte[] bgra, int width, ScreenPoint at)
    {
        var count = 0;
        for (var x = Math.Max(0, at.X - 25); x <= Math.Min(width - 1, at.X + 25); x++)
            count += IsLit(bgra, width, x, at.Y) ? 1 : 0;
        return count;
    }

    // Lengths of the runs of drawn pixels along the row y, from x 30 to 250 (the dashed lines' ends excluded).
    private static List<int> LitRuns(byte[] bgra, int width, int y)
    {
        var runs = new List<int>();
        var run = 0;
        for (var x = 30; x < Math.Min(width, 250); x++)
        {
            if (IsLit(bgra, width, x, y))
                run++;
            else if (run > 0)
            {
                runs.Add(run);
                run = 0;
            }
        }
        return runs;
    }

    private static int Median(List<int> values)
    {
        Assert.NotEmpty(values);
        var sorted = values.Order().ToArray();
        return sorted[sorted.Length / 2];
    }

    private sealed class ImageSource(int width = Size, int height = Size) : ID3D11ImageSource
    {
        public int SurfaceWidth => width;
        public int SurfaceHeight => height;
        public void SetSize(int width, int height) { }
        public void SetSurface(nint surface9Ptr) { }
        public void Present(Action presentAction, IReadOnlyList<IntRect>? dirtyRects = null) => presentAction();
        public void Invalidate() { }
        public void Invalidate(IntRect dirtyRect) { }
        public void Invalidate(IReadOnlyList<IntRect> dirtyRects) { }
    }
}
