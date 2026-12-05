using System.Diagnostics;
using Direct2dCad.ChangeTracking;
using Direct2dCad.Db;
using Direct2dCad.Db.Cad;
using Direct2dCad.Db.Cad.Settings;
using Direct2dCad.Db.Geometry;
using Direct2dCad.Rendering;
using Direct2dCad.Rendering.Direct2D.Entities;
using Direct2dCad.Rendering.Direct2D.Hosting;

namespace Direct2dCad.Windows.IntegrationTests;

/// <summary>What an independent check of the 2026-12-04 review fixes found wrong in the rendering ones.</summary>
public sealed class RenderingReviewFollowUpTests
{
    [Fact]
    public void ADashedHatchLineStartingWhereADashEndsStaysDashed()
    {
        // The lines of a staggered pattern start half a period apart: every other one begins exactly where a
        // dash ends, its offset into that dash equal to the dash's length to within rounding. The guard against
        // patterns that cannot advance took that for one and drew the line solid: a quarter of the lines of an
        // inch-scaled DASH pattern came out as solid lines.
        double[] pattern = [0.125, -0.125];
        const double scale = 25.4;
        var dash = 0.125 * scale;
        var period = (0.125 + 0.125) * scale;
        for (var k = 0; k < 4_000; k++)
        {
            foreach (var start in new[] { k * dash, Math.BitDecrement(k * dash), Math.BitIncrement(k * dash), k * dash - 1e-9, k * dash + 1e-9 })
            {
                var pieces = new Recorder([]);
                var drawn = Direct2DHatchRenderer.WalkDashes(ref pieces, start, start + 50, pattern, scale, period, strokeWidth: 1);

                Assert.Equal(pieces.Pieces.Count, drawn);
                Assert.InRange(drawn, 7, 9);
                Assert.All(pieces.Pieces, piece => Assert.True(piece.To - piece.From <= dash + 1e-6,
                    $"A piece of {piece.To - piece.From} was drawn from {piece.From} on a line starting at {start:R}."));
            }
        }
    }

    [Fact]
    public void ADashPatternThatCannotAdvanceEndsInOneSolidPiece()
    {
        // No segment long enough to step by: one solid line, not an endless walk.
        var short1 = new Recorder([]);
        Assert.Equal(1, Direct2DHatchRenderer.WalkDashes(ref short1, 0, 40, [5e-7, -5e-7], 1.5, 1.5e-6, strokeWidth: 1));
        Assert.Equal((0, 40), Assert.Single(short1.Pieces));

        // Segments shorter than the spacing of doubles this far out: adding one leaves the position where it was.
        var far = new Recorder([]);
        Assert.Equal(1, Direct2DHatchRenderer.WalkDashes(ref far, 1e17, 1e17 + 1e6, [1, -1], 1, 2, strokeWidth: 1));
        Assert.Equal((1e17, 1e17 + 1e6), Assert.Single(far.Pieces));

        // Only gaps: nothing to draw.
        var gaps = new Recorder([]);
        Assert.Equal(0, Direct2DHatchRenderer.WalkDashes(ref gaps, 0, 40, [-5e-7, -5e-7], 1.5, 1.5e-6, strokeWidth: 1));
        Assert.Empty(gaps.Pieces);
    }

    [Fact]
    public void ADotInADashPatternIsDrawnOnceEachPeriod()
    {
        var dots = new Recorder([]);
        Assert.Equal(5, Direct2DHatchRenderer.WalkDashes(ref dots, 0, 10, [0, -2], 1, 2, strokeWidth: 0.5f));
        Assert.Equal([0.0, 2, 4, 6, 8], dots.Pieces.Select(piece => piece.From));
        Assert.All(dots.Pieces, piece => Assert.Equal(0.5, piece.To - piece.From, 6));
    }

    [Fact]
    public void AnItalicLettersBoundsReachPastItsAdvanceToWhereItsInkEnds()
    {
        // The top of an italic "f" leans over the letter after it: its ink ends well past the point the next
        // letter starts at. The measured bounds ended at that point, and text is clipped to its bounds, so the
        // overhang of the last letter was cut off. "ff" is one advance wider than "f" either way, which gives the
        // advance to compare with.
        var document = CadDocument.Create("Italic overhang");
        var italic = document.CreateTextStyle("Italic", "Times New Roman", 28, isBold: false, isItalic: true);
        var one = document.AddText("f", new CadPointD(30, 20), 28, textStyleId: italic);
        var two = document.AddText("ff", new CadPointD(30, 80), 28, textStyleId: italic);
        var viewport = new CadViewport();
        viewport.SetSize(240, 160);
        viewport.SetView(1, new CadPointD(0, 160));
        using var host = new Direct2DImageRenderHost();
        host.AttachImageSource(new ImageSource());
        host.SetSize(240, 160);
        host.SetScene(document, viewport, prepareResourcesInBackground: false);

        new Direct2dCad.Editor.CadEditor(document).ApplyDerivedTextBounds(host.MeasurePendingTextBounds(document));

        var advance = two.Bounds.MaxX - one.Bounds.MaxX;
        var reach = one.Bounds.MaxX - 30;
        Assert.True(advance > 28 * 0.2, $"The advance of an italic f came out as {advance}.");
        Assert.True(reach - advance > 28 * 0.05,
            $"The bounds of an italic f end {reach} from its origin; its advance is {advance}.");
    }

    [Fact]
    public void SnapGridAndOriginSettingsLeaveTilesChunksAndBlockRecordingsInPlace()
    {
        // These settings raise the same change as the background colour does, and every cache was thrown away
        // on it: pressing the snap toggle in a large drawing redrew and re-recorded all of it.
        var document = CreateBlockScene();
        using var host = CreateHost(document);
        host.Render(CadRenderInvalidation.Full);
        var before = host.RenderStatistics;
        Assert.True(before.TileReplayCount > 0, "The scene was not drawn from tiles.");
        Assert.True(before.SceneTileCacheBytes > 0 && before.BlockDefinitionCacheBytes > 0);
        var expected = host.CaptureBackBufferPixels();

        document.ViewSettings.Snap = new CadSnapSettings();
        document.ViewSettings.Grid = new CadGridSettings();
        document.ViewSettings.Origin = new CadOriginSettings();
        host.ApplyChanges(document, CadDocumentChangeSet.Empty.WithViewSettingsChanged());
        host.Render(CadRenderInvalidation.Full);

        var after = host.RenderStatistics;
        Assert.Equal(before.SceneTileCacheBytes, after.SceneTileCacheBytes);
        Assert.Equal(before.CommandListCacheBytes, after.CommandListCacheBytes);
        Assert.Equal(before.BlockDefinitionCacheBytes, after.BlockDefinitionCacheBytes);
        Assert.True(after.TileReplayCount > 0, "The frame after a snap setting change was not drawn from tiles.");
        Assert.Equal(0, after.TileBuildCount);
        Assert.Equal(0, after.CommandListBuildCount);
        Assert.Equal(0, after.BlockDefinitionCommandListBuildCount);
        Assert.Equal(expected, host.CaptureBackBufferPixels());
    }

    [Theory]
    [InlineData("background")]
    [InlineData("unit")]
    [InlineData("precision")]
    public void SettingsThatChangeWhatIsDrawnStillDropTheCaches(string setting)
    {
        var document = CreateBlockScene();
        using var host = CreateHost(document);
        host.Render(CadRenderInvalidation.Full);
        Assert.True(host.RenderStatistics.SceneTileCacheBytes > 0);

        switch (setting)
        {
            case "background":
                document.ViewSettings.BackgroundColor = CadColor.FromRgb(0, 0, 90);
                break;
            case "unit":
                document.DocumentSettings.SetUnit(document.DocumentSettings.Unit == CadUnit.Meter ? CadUnit.Millimeter : CadUnit.Meter);
                break;
            default:
                document.DocumentSettings.SetLengthPrecision(document.DocumentSettings.LengthPrecision == 5 ? 4 : 5);
                break;
        }
        host.ApplyChanges(document, CadDocumentChangeSet.Empty.WithViewSettingsChanged());
        host.Render(CadRenderInvalidation.Full);

        // Nothing was prepared since, so a frame drawn from tiles would be one drawn from the old ones.
        Assert.Equal(0, host.RenderStatistics.TileReplayCount);
    }

    private readonly record struct Recorder(List<(double From, double To)> Pieces) : Direct2DHatchRenderer.IDashSink
    {
        public void Draw(double from, double to) => Pieces.Add((from, to));
    }

    /// <summary>A grid of references to one small definition, enough for tiles, chunks and a definition recording.</summary>
    private static CadDocument CreateBlockScene()
    {
        var document = CadDocument.Create("Caches");
        document.GetLayer(LayerId.Default).SetColor(CadColor.Red);
        var definition = document.CreateBlockDefinition("Symbol", default);
        document.MoveEntityToBlock(document.AddLine(new(-4, -3), new(4, 3)).Id, definition);
        document.MoveEntityToBlock(document.AddLine(new(-4, 3), new(4, -3)).Id, definition);
        for (var i = 0; i < 1500; i++)
            document.AddBlockReference(definition, new(i % 50 * 20 + 6.3, i / 50 * 20 + 6.7));
        for (var i = 0; i < 1500; i++)
            document.AddLine(new(i % 50 * 20 + 1.3, i / 50 * 20 + 14.2), new(i % 50 * 20 + 9.1, i / 50 * 20 + 17.9));
        return document;
    }

    private static Direct2DImageRenderHost CreateHost(CadDocument document)
    {
        var viewport = new CadViewport();
        viewport.SetSize(Width, Height);
        viewport.SetView(1, new(Width / 2.0 - 500, Height / 2.0 + 300));
        var host = new Direct2DImageRenderHost();
        host.AttachImageSource(new ImageSource());
        host.SetSize(Width, Height);
        host.SetScene(document, viewport, prepareResourcesInBackground: false);
        host.SetRenderOptions(new CadRenderOptions
        {
            DrawGrid = false, DrawOrigin = false, DrawGripHandles = false,
            IsAntialiasingEnabled = false, IsLevelOfDetailEnabled = false,
            EnableGeometryRealizations = false
        });
        var watch = Stopwatch.StartNew();
        while (host.PrepareRenderCacheStep())
            if (watch.Elapsed > TimeSpan.FromSeconds(30))
                throw new TimeoutException("The caches did not become ready.");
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
