using Direct2dCad.Db;
using Direct2dCad.Db.Cad;
using Direct2dCad.Db.Data.Styles.FillStyles;
using Direct2dCad.Db.Geometry;
using Direct2dCad.Rendering;
using Direct2dCad.Rendering.Direct2D.Entities;
using Direct2dCad.Rendering.Direct2D.Hosting;
using Direct2dCad.Windows.Interop;

namespace Direct2dCad.Windows.IntegrationTests;

[Trait("Category", "WindowsIntegration")]
public sealed class VectorPageHatchTests
{
    // A 500-unit-tall rectangle hatched with horizontal lines 0.1 units apart: 5000 lines on a 600 x 600 DIP page.
    private const double DenseSpacing = 0.1;
    private const double DenseHeight = 500;
    private const int DenseLines = (int)(DenseHeight / DenseSpacing);

    [Fact]
    public void VectorPagesDrawHatchesAsLines()
    {
        // Pattern tiles are screen-resolution bitmaps; in a print or XPS page a hatch became a blurred bitmap.
        var document = CadDocument.Create("Vector hatch");
        var pattern = document.CreateHatchPattern("diagonal", [new CadHatchLineDefinition(45, default, new(0, 4))]);
        var fill = document.CreateHatchFillStyle("fill", pattern, CadColor.Green);
        document.AddPolyline([new(-60, -50), new(60, -50), new(60, 50), new(-60, 50)], true, fillStyleId: fill);
        var viewport = new CadViewport();
        viewport.SetSize(200, 200);
        viewport.SetView(1, new CadPointD(100, 100));
        var options = new CadRenderOptions { DrawGrid = false, DrawOrigin = false, DrawGripHandles = false };

        using var page = new Direct2DVectorPage(document, viewport, options);

        Assert.Equal(0, page.RenderStatistics.HatchTileCacheBytes);
        Assert.True(page.RenderStatistics.HatchLineSubmissionCount > 0, "the hatch lines were not drawn");
    }

    // The screen's budget (4096 lines a family) thinned a large dense hatch on paper too: every other one of these
    // lines, 1.25 DIPs apart (wider than their 1-DIP stroke, so each shows), was missing from the printed page.
    [Fact]
    [System.Runtime.Versioning.SupportedOSPlatform("windows10.0")]
    public async Task VectorPagesKeepEveryHatchLineItsStrokeCanSeparate()
    {
        var (document, viewport) = DenseHatch(zoom: 12.5);
        var submissions = 0L;

        var printed = await XpsPageInspector.ExportAsync(path =>
        {
            using var page = new Direct2DVectorPage(document, viewport, PageOptions, outputDpi: 1200);
            submissions = page.RenderStatistics.HatchLineSubmissionCount;
            VectorPrinting.ExportXps(page.DevicePointer, page.CommandListPointer, path,
                (float)viewport.ViewWidth, (float)viewport.ViewHeight);
        }, readDpi: 4);

        // Every line, and the few the hatch draws past its outline (where its clip hides them) on each side.
        Assert.InRange(submissions, DenseLines, DenseLines + 200);
        Assert.InRange(printed.Paths, DenseLines, DenseLines + 300);
        Assert.Equal(0, printed.Images);
    }

    // Hatch lines are one DIP wide. The page thinned them only once closer than a printer pixel, so between a printer
    // pixel and a DIP apart it kept up to dpi / 96 times the lines for the same solid ink (5000 lines here at 1200
    // DPI), and a preview below a pixel a DIP (an A0 sheet) kept them a preview pixel apart, 1.47 DIPs: grey stripes
    // where the page prints solid. Continuous lines closer than their stroke are one fill of that ink, whatever the
    // resolution.
    [Theory]
    [InlineData(1200, 1.0)]
    [InlineData(96, 1.0)]
    [InlineData(65.28, 0.68)]
    public void VectorPagesFillContinuousHatchLinesCloserThanTheirStroke(double outputDpi, double pixelScale)
    {
        var (document, viewport) = DenseHatch(zoom: 1);

        using var page = new Direct2DVectorPage(document, viewport, PageOptions, outputDpi: outputDpi);
        var frame = page.Rasterize(pixelScale);

        // The middle of the hatch (DIPs 100..400 across and down). Thinned to a DIP apart, the lines' abutting
        // antialiased edges left it 76% inked at a pixel a DIP, and 62% at 0.68.
        var first = (int)(100 * pixelScale);
        var last = (int)(400 * pixelScale);
        var coverage = MeanCoverage(frame.Pixels, frame.Stride, first, first, last, last);
        Assert.True(coverage > 0.97, $"The dense hatch shows {coverage:P0} inked at {pixelScale} pixels a DIP; it prints solid.");
        Assert.Equal(0, page.RenderStatistics.HatchLineSubmissionCount);
    }

    // Dash budget: a family whose dashes came to more than 262,144 on a page was drawn as continuous lines, so a dot
    // or sand fill of an A1 or A0 sheet printed as dark stripes. Each line is now one dashed stroke. Dots (zero-length
    // dashes) are a stroke width long, as the line path draws them.
    [Theory]
    [InlineData(0.0, -2.0, 0.5)]
    [InlineData(0.5, -1.5, 0.25)]
    [System.Runtime.Versioning.SupportedOSPlatform("windows10.0")]
    public async Task LargeDashedAndDottedHatchesPrintTheirDashes(double dash, double gap, double expectedInk)
    {
        // 500 lines 1.25 DIPs apart, about 316 dash cycles along each: about 318,000 dashes.
        var dashed = await PrintAsync(new CadHatchLineDefinition(0, default, new(0, 1.25), [dash, gap]));
        var solid = await PrintAsync(new CadHatchLineDefinition(0, default, new(0, 1.25)));

        var ink = dashed.Ink / solid.Ink;
        Assert.True(Math.Abs(ink - expectedInk) < 0.12,
            $"The dashed hatch printed {ink:P0} of the ink of continuous lines; its dashes cover {expectedInk:P0}.");
        Assert.Equal(0, dashed.Simplified);
        // One path a line, not one a dash.
        Assert.InRange(dashed.Contents.Paths, solid.Contents.Paths - 5, solid.Contents.Paths + 5);

        static async Task<(XpsPageContents Contents, double Ink, int Simplified)> PrintAsync(CadHatchLineDefinition line)
        {
            var document = CadDocument.Create("Large dashes");
            var pattern = document.CreateHatchPattern("pattern", [line]);
            var fill = document.CreateHatchFillStyle("fill", pattern, CadColor.Black);
            document.AddPolyline([new(0, 0), new(620, 0), new(620, 620), new(0, 620)], true, fillStyleId: fill);
            var viewport = new CadViewport();
            viewport.SetSize(640, 640);
            viewport.SetView(1, new CadPointD(10, 630));
            var simplified = 0;
            var contents = await XpsPageInspector.ExportAsync(path =>
            {
                using var page = new Direct2DVectorPage(document, viewport, PageOptions, outputDpi: 600);
                simplified = page.RenderStatistics.HatchSimplifiedLineFamilyCount;
                VectorPrinting.ExportXps(page.DevicePointer, page.CommandListPointer, path, 640, 640);
            });
            return (contents, MeanCoverage(contents.Pixels, contents.PixelWidth * 4, 120, 120, 520, 520), simplified);
        }
    }

    public static TheoryData<string, CadHatchLineDefinition[], double, double, double, double> DashCases() => new()
    {
        { "dash 45", [new(45, default, new(0, 4), [3, -1.5])], 1, 1, 0, 0 },
        { "dash, dot", [new(45, default, new(0, 3), [2, -1, 0, -1])], 2, 1, 0, 0 },
        { "dots 60", [new(60, default, new(0.5, 3), [0, -2])], 3, 1, 0, 0 },
        { "gap first", [new(10, default, new(0, 3), [-1, 2])], 2, 1, 0, 0 },
        { "scaled, turned", [new(15, new CadPointD(0.3, 0.7), new(0.4, 2.5), [2, -0.7, 0, -0.7])], 2, 1.7, 0.3, 1.2 },
        { "sand", [new(37.5, default, new(1.236, 0.211), [0.18, -1.39]), new(7.5, default, new(2.4, 0.7), [0, -1.45])], 6, 1, 0, 0 }
    };

    // A page draws each dashed line as one stroke from a whole dash cycle before it, so its dashes and dots must land
    // where the screen's line path puts them one by one: a whole number of cycles from the family's origin.
    [Theory]
    [MemberData(nameof(DashCases))]
    public void PageDashesAndDotsSitWhereTheScreenDrawsThem(
        string name, CadHatchLineDefinition[] lines, double zoom, double scale, double angle, double originX)
    {
        const int width = 260, height = 220;
        var document = CadDocument.Create(name);
        document.GetLayer(LayerId.Default).SetColor(CadColor.Transparent);
        var pattern = document.CreateHatchPattern("pattern", lines);
        var fill = document.CreateHatchFillStyle("fill", pattern, CadColor.Green, scale, angle, new CadPointD(originX, -originX / 3));
        document.AddPolyline([new(-60, -50), new(60, -50), new(60, 50), new(-60, 50)], true, fillStyleId: fill);
        var viewport = new CadViewport();
        viewport.SetSize(width, height);
        viewport.SetView(zoom, new CadPointD(width / 2.0 + 0.3, height / 2.0 + 0.4));
        var options = new CadRenderOptions
        {
            DrawGrid = false, DrawOrigin = false, DrawGripHandles = false, IsAntialiasingEnabled = true,
            IsLevelOfDetailEnabled = false, EnableGeometryRealizations = false, KeepStrokeWidthScreenConstant = false
        };

        byte[] page;
        using (var vectorPage = new Direct2DVectorPage(document, viewport, options, outputDpi: 600))
            page = vectorPage.Rasterize(1).Pixels;
        using var host = new Direct2DImageRenderHost();
        host.AttachImageSource(new FixedImageSource(width, height));
        host.SetSize(width, height);
        host.SetScene(document, viewport, prepareResourcesInBackground: false);
        host.SetRenderOptions(options);
        for (var step = 0; step < 2000 && host.PrepareRenderCacheStep(); step++)
            Thread.Sleep(1);
        host.Render(CadRenderInvalidation.Full);
        Assert.Equal(0, host.RenderStatistics.HatchTileCacheBytes);
        var screen = host.CaptureBackBufferPixels();

        // Green ink on white paper and on the grey screen alike: how far green stands above blue.
        static double Ink(byte[] pixels, int i) => Math.Abs(pixels[i + 1] - pixels[i]) / 255.0;
        double pageInk = 0, screenInk = 0;
        int inked = 0, misplaced = 0;
        for (var i = 0; i < page.Length; i += 4)
        {
            double p = Ink(page, i), s = Ink(screen, i);
            pageInk += p;
            screenInk += s;
            if (Math.Max(p, s) >= 0.25) inked++;
            if (p >= 0.63 && s < 0.06 || s >= 0.63 && p < 0.06) misplaced++;
        }

        Assert.True(inked > 500, $"{name}: no hatch drawn ({inked} inked pixels).");
        var ratio = pageInk / screenInk;
        Assert.True(ratio is > 0.9 and < 1.1, $"{name}: the page has {ratio:P0} of the screen's ink.");
        Assert.True(misplaced <= inked * 0.03, $"{name}: {misplaced} of {inked} inked pixels misplaced.");
    }

    [Fact]
    public void DashPatternsTurnIntoTheInkOfOneCycle()
    {
        // Stroke widths of 1: dash and gap lengths come out as they are.
        AssertPattern([0, -2], VectorDashKind.Dashed, [1, 1], 0);
        AssertPattern([-1, 2], VectorDashKind.Dashed, [2, 1], 1);
        // A dot where a dash begins, or at the end of a cycle where the next begins, adds nothing.
        AssertPattern([0, 1.5, -1], VectorDashKind.Dashed, [1.5f, 1], 0);
        AssertPattern([1.5, -1, 0], VectorDashKind.Dashed, [1.5f, 1], 0);
        // A dot in the last stroke width of a cycle runs on into the first dash of the next.
        AssertPattern([1, -1.5, 0, -0.5], VectorDashKind.Dashed, [1.5f, 1.5f], -0.5);
        // Dots closer than their own length are a continuous line; a cycle without ink is nothing.
        AssertPattern([0, -0.5], VectorDashKind.Solid, [], 0);
        AssertPattern([-1, -2], VectorDashKind.Empty, [], 0);

        static void AssertPattern(double[] pattern, VectorDashKind kind, float[] dashes, double phase)
        {
            var length = pattern.Sum(Math.Abs);
            var result = Direct2DHatchRenderer.ResolveVectorDashPattern(pattern, 1, length, 1);
            Assert.Equal(kind, result.Kind);
            Assert.Equal(dashes, result.Dashes, (a, b) => Math.Abs(a - b) < 1e-5);
            Assert.Equal(phase, result.Phase, 9);
        }
    }

    [Theory]
    // The screen keeps its budget of 4096 lines a family whatever the spacing.
    [InlineData(5_000, 1.25, false, false, 1, 2)]
    [InlineData(5_000, 0.1, false, false, 1, 2)]
    [InlineData(100_000, 50, false, false, 1, 25)]
    // Paper keeps every continuous line its stroke can separate, and closer ones at most a stroke width apart.
    [InlineData(5_000, 1.25, true, false, 1, 1)]
    [InlineData(5_000, 1.0, true, false, 1, 1)]
    [InlineData(5_000, 0.6, true, false, 1, 1)]
    [InlineData(5_000, 0.5, true, false, 1, 2)]
    [InlineData(5_000, 0.3, true, false, 1, 3)]
    [InlineData(5_000, 0.1, true, false, 1, 10)]
    // Dashed lines that close fill each other's gaps: they are kept.
    [InlineData(5_000, 0.1, true, true, 1, 1)]
    // And never draws more than 65536 lines a family, which bounds the page and its spool file.
    [InlineData(1_000_000, 2, true, false, 1, 16)]
    [InlineData(1_000_000, 0.5, true, false, 1, 16)]
    [InlineData(1_000_000, 0.01, true, false, 1, 100)]
    // A page over its hatch budget thins any family closer than its minimum spacing to at most that far apart.
    [InlineData(5_000, 0.1, true, true, 4, 40)]
    [InlineData(5_000, 1.5, true, true, 4, 2)]
    [InlineData(5_000, 1.5, true, false, 4, 2)]
    [InlineData(5_000, 3, true, false, 4, 1)]
    [InlineData(5_000, 5, true, true, 4, 1)]
    public void HatchLineBudgetIsTheScreensOnScreenAndTheStrokesOnPaper(
        double lineSets, double spacingStrokeWidths, bool vectorOutput, bool dashed, double minimumSpacing, double expectedStep)
    {
        Assert.Equal(expectedStep, Direct2DHatchRenderer.ResolveLineSetStep(
            lineSets, spacingStrokeWidths, vectorOutput, dashed, minimumSpacing));
    }

    // A page of many dense hatches came to millions of lines (1.2 million for 1024 hatches on an A0 sheet: 22 s to
    // export to XPS, 16 MB, 1.5 GB). Over its budget, a page is recorded again with the densest families thinned
    // until it fits; families of overlapping lines are a fill either way.
    [Fact]
    public void PagesOverTheirHatchBudgetThinTheDensestFamilies()
    {
        const long budget = 2_500;
        var document = CadDocument.Create("Hatch budget");
        var solidPattern = document.CreateHatchPattern("solid ink", [new CadHatchLineDefinition(0, default, new(0, 0.5))]);
        var linesPattern = document.CreateHatchPattern("lines", [
            new CadHatchLineDefinition(90, default, new(1.2, 0)),
            new CadHatchLineDefinition(45, default, new(0, 1.2), [3, -1])]);
        var solidFill = document.CreateHatchFillStyle("solid ink", solidPattern, CadColor.Black);
        var linesFill = document.CreateHatchFillStyle("lines", linesPattern, CadColor.Black);
        for (var row = 0; row < 6; row++)
        for (var column = 0; column < 6; column++)
        {
            var x = column * 100.0;
            var y = row * 100.0;
            document.AddPolyline([new(x, y), new(x + 90, y), new(x + 90, y + 90), new(x, y + 90)], true,
                fillStyleId: (row + column) % 2 == 0 ? solidFill : linesFill);
        }
        var viewport = new CadViewport();
        viewport.SetSize(600, 600);
        viewport.SetView(1, new CadPointD(0, 600));

        using var unbounded = new Direct2DVectorPage(document, viewport, PageOptions);
        using var page = new Direct2DVectorPage(document, viewport, PageOptions, null, null, 96, budget);

        var allLines = unbounded.RenderStatistics.HatchLineSubmissionCount;
        Assert.InRange(allLines, budget + 1, 2 * budget);
        Assert.Equal(0, unbounded.RenderStatistics.HatchSimplifiedLineFamilyCount);
        var lines = page.RenderStatistics.HatchLineSubmissionCount;
        Assert.InRange(lines, allLines / 3, budget);
        // The 18 hatches of lines, each of whose two families is thinned.
        Assert.Equal(36, page.RenderStatistics.HatchSimplifiedLineFamilyCount);

        var frame = page.Rasterize(1);
        // Inside a solid-ink hatch (the one at 0, 0) and inside a hatch of lines (at 100, 0); y runs down the page.
        var solid = MeanCoverage(frame.Pixels, frame.Stride, 20, 530, 70, 580);
        var thinned = MeanCoverage(frame.Pixels, frame.Stride, 120, 530, 170, 580);
        Assert.True(solid > 0.97, $"The overlapping lines' fill is {solid:P0} inked.");
        Assert.InRange(thinned, 0.2, 0.9);
    }

    [Fact]
    public void HatchBudgetRaisesTheMinimumSpacingJustEnoughToFit()
    {
        var budget = new Direct2DVectorHatchBudget(100_000);
        // 1000 dashed families of 150 lines half a stroke width apart, and 1000 continuous families of 40 lines 4
        // stroke widths apart: 190,000 lines.
        for (var family = 0; family < 1000; family++)
        {
            budget.Record(150, 0.5, dashed: true, drawnLines: 150);
            budget.Record(40, 4, dashed: false, drawnLines: 40);
        }
        Assert.True(budget.TryTighten());
        // Only the densest give way: every third dashed line is kept (half of them, 75,000 with the other 40,000,
        // would still be too many), and the families 4 stroke widths apart keep all theirs.
        Assert.InRange(budget.MinimumSpacingStrokeWidths, 1.5, 1.6);
        Assert.Equal(3, Direct2DHatchRenderer.ResolveLineSetStep(150, 0.5, true, true, budget.MinimumSpacingStrokeWidths));
        Assert.Equal(1, Direct2DHatchRenderer.ResolveLineSetStep(40, 4, true, false, budget.MinimumSpacingStrokeWidths));
        // A page recorded again is not tightened twice.
        budget.Record(150, 0.5, dashed: true, drawnLines: 200_000);
        Assert.False(budget.TryTighten());

        var underBudget = new Direct2DVectorHatchBudget(100_000);
        underBudget.Record(150, 0.5, dashed: true, drawnLines: 100_000);
        Assert.False(underBudget.TryTighten());
        Assert.Equal(1, underBudget.MinimumSpacingStrokeWidths);
    }

    private static CadRenderOptions PageOptions => new()
    {
        DrawGrid = false,
        DrawOrigin = false,
        DrawGripHandles = false,
        KeepStrokeWidthScreenConstant = false,
        EnableGeometryRealizations = false,
        IsLevelOfDetailEnabled = false
    };

    /// <summary>
    /// A rectangle 500 units square hatched with horizontal lines 0.1 units apart, <paramref name="zoom"/> DIPs to a
    /// unit, on a page 600 units square.
    /// </summary>
    private static (CadDocument Document, CadViewport Viewport) DenseHatch(double zoom)
    {
        var document = CadDocument.Create("Dense hatch");
        var pattern = document.CreateHatchPattern("dense", [new CadHatchLineDefinition(0, default, new(0, DenseSpacing))]);
        var fill = document.CreateHatchFillStyle("fill", pattern, CadColor.Black);
        document.AddPolyline([new(0, 0), new(500, 0), new(500, DenseHeight), new(0, DenseHeight)], true, fillStyleId: fill);
        var viewport = new CadViewport();
        viewport.SetSize(600 * zoom, 600 * zoom);
        viewport.SetView(zoom, new CadPointD(50 * zoom, 550 * zoom));
        return (document, viewport);
    }

    /// <summary>The mean ink (1 - green) of the BGRA pixels from (x0, y0) up to (x1, y1) on a white page.</summary>
    private static double MeanCoverage(byte[] pixels, int stride, int x0, int y0, int x1, int y1)
    {
        double ink = 0;
        for (var y = y0; y < y1; y++)
        for (var x = x0; x < x1; x++)
            ink += 1 - pixels[y * stride + x * 4 + 1] / 255.0;
        return ink / ((x1 - x0) * (y1 - y0));
    }

    private sealed class FixedImageSource(int width, int height) : ID3D11ImageSource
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
