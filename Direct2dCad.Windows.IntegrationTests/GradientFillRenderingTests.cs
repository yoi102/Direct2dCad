using System.Diagnostics;
using Direct2dCad.Commands;
using Direct2dCad.Db;
using Direct2dCad.Db.Cad;
using Direct2dCad.Db.Data.Entities;
using Direct2dCad.Db.Data.Styles.FillStyles;
using Direct2dCad.Db.Geometry;
using Direct2dCad.Editor;
using Direct2dCad.Rendering;
using Direct2dCad.Rendering.Direct2D.Hosting;
using Direct2dCad.Rendering.Transient;

namespace Direct2dCad.Windows.IntegrationTests;

/// <summary>
/// Gradient fills on screen. Direct2DResourceCache made a brush only for a gradient whose stops all share one colour,
/// so every real gradient drew no fill at all: on screen, in chunk and tile recordings, in blocks and in print. The
/// layout is CadGradientFillLayout's (WPF print's RelativeToBoundingBox): the unit square stretched over the frame.
/// </summary>
[Collection("Native zoom pixel comparisons")]
public sealed class GradientFillRenderingTests
{
    private const int Size = 160;

    [Theory]
    [InlineData("polyline")]
    [InlineData("rectangle")]
    [InlineData("rounded rectangle")]
    [InlineData("ellipse")]
    [Trait("Category", "WindowsIntegration")]
    public void ATwoStopLinearGradientShowsBothColoursAtItsEnds(string shape)
    {
        var document = Blank();
        var fill = Linear(document, 0);
        Shape(document, shape, fill);

        var pixels = Render(document);

        // World x -55 and 55 on the centre line; the gradient runs from the frame's left edge to its right.
        AssertColour(pixels, -55, 0, red: (200, 255), blue: (0, 50), $"{shape}: left end");
        AssertColour(pixels, 55, 0, red: (0, 50), blue: (200, 255), $"{shape}: right end");
        AssertColour(pixels, 0, 0, red: (95, 160), blue: (95, 160), $"{shape}: middle");
    }

    [Fact]
    [Trait("Category", "WindowsIntegration")]
    public void TheGradientAngleIsReadInRadians()
    {
        // A quarter turn: from the bottom edge to the top. Read as degrees it would be 1.6 degrees, left to right.
        var document = Blank();
        Shape(document, "polyline", Linear(document, Math.PI / 2));

        var pixels = Render(document);

        AssertColour(pixels, 0, -35, red: (190, 255), blue: (0, 65), "bottom");
        AssertColour(pixels, 0, 35, red: (0, 65), blue: (190, 255), "top");
        AssertColour(pixels, -55, 0, red: (95, 160), blue: (95, 160), "left on the centre line");
        AssertColour(pixels, 55, 0, red: (95, 160), blue: (95, 160), "right on the centre line");
    }

    [Fact]
    [Trait("Category", "WindowsIntegration")]
    public void ARadialGradientRunsFromTheCentreToTheInscribedEllipse()
    {
        var document = Blank();
        var fill = document.CreateGradientFillStyle(
            "radial", CadGradientKind.Radial, [new(0, CadColor.White), new(1, CadColor.Blue)]);
        document.AddCircle(CadPointD.Origin, 60, fillStyleId: fill);

        var pixels = Render(document);

        AssertColour(pixels, 0, 0, red: (220, 255), blue: (220, 255), "centre");
        AssertColour(pixels, 55, 0, red: (0, 45), blue: (220, 255), "near the edge");
        AssertColour(pixels, 0, -30, red: (100, 160), blue: (220, 255), "half way");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    [Trait("Category", "WindowsIntegration")]
    public void AGradientTurnsWithItsRectangleAndItsBlockReference(bool prepared)
    {
        // A left-to-right gradient on a 120 x 80 frame turned a quarter: it runs from the bottom to the top. A rotated
        // rectangle and a rotated block reference holding the same rectangle draw the same pixels, immediately and
        // from retained block and tile recordings.
        var rotated = Blank();
        var rectangle = rotated.AddRectangle(CadRectD.FromXYWH(-60, -40, 120, 80), fillStyleId: Linear(rotated, 0));
        rectangle.SetRotation(Math.PI / 2);
        AddCacheableClutter(rotated);

        var referenced = Blank();
        var block = referenced.CreateBlockDefinition("gradient block", CadPointD.Origin);
        var child = referenced.AddPolyline([new(-60, -40), new(60, -40), new(60, 40), new(-60, 40)], true, fillStyleId: Linear(referenced, 0));
        referenced.MoveEntityToBlock(child.Id, block);
        referenced.AddBlockReference(block, CadPointD.Origin, rotationRadians: Math.PI / 2);
        AddCacheableClutter(referenced);

        var rotatedPixels = Render(rotated, prepared, out _);
        var referencedPixels = Render(referenced, prepared, out var statistics);

        if (prepared)
            Assert.True(statistics.TileReplayCount > 0, $"The prepared frame must come from tiles ({statistics}).");
        AssertColour(referencedPixels, 0, -55, red: (200, 255), blue: (0, 50), "bottom of the turned block");
        AssertColour(referencedPixels, 0, 55, red: (0, 50), blue: (200, 255), "top of the turned block");
        AssertSimilar(rotatedPixels, referencedPixels, channelTolerance: 6);
    }

    [Fact]
    [Trait("Category", "WindowsIntegration")]
    public void AMirroredBlockReferenceMirrorsItsGradient()
    {
        var document = Blank();
        var block = document.CreateBlockDefinition("gradient block", CadPointD.Origin);
        var child = document.AddPolyline([new(-60, -40), new(60, -40), new(60, 40), new(-60, 40)], true, fillStyleId: Linear(document, 0));
        document.MoveEntityToBlock(child.Id, block);
        document.AddBlockReference(block, CadPointD.Origin, scaleX: -1);

        var pixels = Render(document);

        AssertColour(pixels, -55, 0, red: (0, 50), blue: (200, 255), "left of the mirrored block");
        AssertColour(pixels, 55, 0, red: (200, 255), blue: (0, 50), "right of the mirrored block");
    }

    [Fact]
    [Trait("Category", "WindowsIntegration")]
    public void TiledFramesMatchTheImmediateFrame()
    {
        var document = Blank();
        var linear = Linear(document, Math.PI / 6);
        var radial = document.CreateGradientFillStyle(
            "radial", CadGradientKind.Radial, [new(0, CadColor.White), new(0.5, CadColor.Red), new(1, CadColor.Blue)]);
        document.AddPolyline([new(-70, -60), new(-5, -60), new(-5, 10), new(-70, 10)], true, fillStyleId: linear);
        document.AddEllipse(new CadPointD(35, -25), 35, 25, fillStyleId: radial);
        var rectangle = document.AddRectangle(CadRectD.FromXYWH(10, 15, 50, 30), fillStyleId: linear);
        rectangle.SetRotation(0.5);
        AddCacheableClutter(document);

        var immediate = Render(document, prepared: false, out var immediateStatistics);
        var tiled = Render(document, prepared: true, out var tiledStatistics);

        Assert.Equal(0, immediateStatistics.TileReplayCount);
        Assert.True(tiledStatistics.TileReplayCount > 0, $"The prepared frame must come from tiles ({tiledStatistics}).");
        AssertColour(tiled, -67, -35, red: (150, 255), blue: (0, 110), "the linear gradient's start in a tile");
        AssertColour(tiled, 35, -25, red: (220, 255), blue: (220, 255), "the radial gradient's centre in a tile");
        AssertSimilar(immediate, tiled, channelTolerance: 6);
    }

    [Fact]
    [Trait("Category", "WindowsIntegration")]
    public void MovingAGradientFilledShapeMovesItsGradient()
    {
        // The brush is stretched over the entity's frame when it is made; a move must make it again.
        var document = Blank();
        var shape = document.AddPolyline([new(-60, -40), new(0, -40), new(0, 40), new(-60, 40)], true, fillStyleId: Linear(document, 0));
        using var host = Host(document);
        var editor = new CadEditor(document);
        editor.RegisterGeometryResourceManager(host, rebuildExistingResources: false);
        host.Render(CadRenderInvalidation.Full);
        AssertColour(host.CaptureBackBufferPixels(), -57, 0, red: (190, 255), blue: (0, 65), "before the move");

        editor.Execute(new MoveEntitiesCommand([shape.Id], new(60, 0)));
        host.Render(CadRenderInvalidation.Full);

        var moved = host.CaptureBackBufferPixels();
        AssertColour(moved, 3, 0, red: (190, 255), blue: (0, 65), "left end after the move");
        AssertColour(moved, 57, 0, red: (0, 65), blue: (190, 255), "right end after the move");
    }

    [Fact]
    [Trait("Category", "WindowsIntegration")]
    public void ChangingASolidFillToAGradientDrawsTheGradient()
    {
        var document = Blank();
        var solid = document.CreateSolidFillStyle("solid", CadColor.Black);
        var gradient = Linear(document, 0);
        var shape = document.AddPolyline([new(-60, -40), new(60, -40), new(60, 40), new(-60, 40)], true, fillStyleId: solid);
        using var host = Host(document);
        var editor = new CadEditor(document);
        editor.RegisterGeometryResourceManager(host, rebuildExistingResources: false);

        editor.Execute(new SetEntityFillStyleCommand([shape.Id], gradient));
        host.Render(CadRenderInvalidation.Full);

        var pixels = host.CaptureBackBufferPixels();
        AssertColour(pixels, -55, 0, red: (200, 255), blue: (0, 50), "left end");
        AssertColour(pixels, 55, 0, red: (0, 50), blue: (200, 255), "right end");
    }

    [Fact]
    [Trait("Category", "WindowsIntegration")]
    public void AScaledLinearGradientSpreadsItsStopsAboutItsCentre()
    {
        // At half scale the stops run from x -30 to 30 on the 120-wide frame; the end colours continue beyond them.
        var document = Blank();
        var fill = document.CreateGradientFillStyle(
            "half", CadGradientKind.Linear, [new(0, CadColor.Red), new(1, CadColor.Blue)], gradientScale: 0.5);
        Shape(document, "polyline", fill);

        var pixels = Render(document);

        AssertColour(pixels, -35, 0, red: (235, 255), blue: (0, 20), "before the first stop");
        AssertColour(pixels, 35, 0, red: (0, 20), blue: (235, 255), "after the last stop");
        AssertColour(pixels, 0, 0, red: (95, 160), blue: (95, 160), "centre");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    [Trait("Category", "WindowsIntegration")]
    public void AnUncentredGradientMovesItsCentreAlongTheTurnedFramesAxes(bool prepared)
    {
        // A 120 x 80 rectangle turned a quarter: its frame's x axis points up, so the (20, 0) offset puts the centre
        // of the radial gradient at (0, 20), immediately and from tiles.
        var document = Blank();
        var fill = document.CreateGradientFillStyle("off centre", CadGradientKind.Radial,
            [new(0, CadColor.White), new(1, CadColor.Blue)], gradientOrigin: new CadPointD(20, 0), isCentered: false);
        document.AddRectangle(CadRectD.FromXYWH(-60, -40, 120, 80), fillStyleId: fill).SetRotation(Math.PI / 2);
        AddCacheableClutter(document);

        var pixels = Render(document, prepared, out var statistics);

        if (prepared)
            Assert.True(statistics.TileReplayCount > 0, $"The prepared frame must come from tiles ({statistics}).");
        AssertColour(pixels, 0, 20, red: (225, 255), blue: (225, 255), "the moved centre");
        // 40 from the centre along the 60-long half axis.
        AssertColour(pixels, 0, -20, red: (55, 115), blue: (225, 255), "two thirds out");
    }

    [Fact]
    [Trait("Category", "WindowsIntegration")]
    public void APreviewDrawsTheScaleAndCentreOfItsGradient()
    {
        // The drawing and paste previews carry the style's scale and centre; the preview of a turned ellipse lays them
        // out along its own axes as the committed ellipse does.
        var document = Blank();
        using var host = Host(document);
        var gradient = new CadTransientGradientFill(CadGradientKind.Radial, [new(0, CadColor.White), new(1, CadColor.Blue)],
            GradientAngle: 0, GradientScale: 0.5, IsCentered: false, GradientOrigin: new CadPointD(20, 0));
        var style = new CadTransientStyle(CadColor.Transparent, GradientFill: gradient);
        var scene = new CadTransientScene();
        scene.Replace([new CadTransientEllipse(CadPointD.Origin, 60, 40, style, Math.PI / 2)]);
        host.SetTransientScene(scene);

        host.Render(CadRenderInvalidation.Full);
        var pixels = host.CaptureBackBufferPixels();

        AssertColour(pixels, 0, 20, red: (225, 255), blue: (225, 255), "the moved centre");
        // 35 from the centre: beyond the last stop at half of the 60-long half axis.
        AssertColour(pixels, 0, -15, red: (0, 20), blue: (225, 255), "beyond the last stop");
    }

    internal static StyleId Linear(CadDocument document, double angleRadians) =>
        document.CreateGradientFillStyle(
            $"linear {angleRadians}", CadGradientKind.Linear, [new(0, CadColor.Red), new(1, CadColor.Blue)], gradientAngle: angleRadians);

    private static CadDocument Blank()
    {
        var document = CadDocument.Create("gradients");
        // Only fills reach the image.
        document.GetLayer(LayerId.Default).SetColor(CadColor.Transparent);
        document.ViewSettings.BackgroundColor = CadColor.Black;
        return document;
    }

    private static CadEntity Shape(CadDocument document, string shape, StyleId fill) => shape switch
    {
        "polyline" => document.AddPolyline([new(-60, -40), new(60, -40), new(60, 40), new(-60, 40)], true, fillStyleId: fill),
        "rectangle" => document.AddRectangle(CadRectD.FromXYWH(-60, -40, 120, 80), fillStyleId: fill),
        "rounded rectangle" => document.AddRectangle(CadRectD.FromXYWH(-60, -40, 120, 80), 4, 4, fillStyleId: fill),
        "ellipse" => document.AddEllipse(CadPointD.Origin, 60, 40, fillStyleId: fill),
        _ => throw new ArgumentOutOfRangeException(nameof(shape))
    };

    // Scene tiles are kept for scenes of 1024 entities or more: tiny lines in the top-left corner, clear of the fills.
    private static void AddCacheableClutter(CadDocument document)
    {
        var layer = document.CreateLayer("clutter", CadColor.White, CadLineWeight.Default);
        for (var i = 0; i < 1200; i++)
            document.AddLine(new(-78 + i % 30 * 0.5, 66 + i / 30 * 0.3), new(-77.8 + i % 30 * 0.5, 66 + i / 30 * 0.3), layerId: layer);
    }

    private static byte[] Render(CadDocument document) => Render(document, prepared: false, out _);

    private static byte[] Render(CadDocument document, bool prepared, out CadRenderStatistics statistics)
    {
        using var host = Host(document);
        if (prepared)
        {
            var started = Stopwatch.GetTimestamp();
            while (host.PrepareRenderCacheStep())
            {
                Assert.True(Stopwatch.GetElapsedTime(started) < TimeSpan.FromSeconds(20), "Cache preparation must finish.");
                Thread.Sleep(1);
            }
        }
        host.Render(CadRenderInvalidation.Full);
        statistics = host.RenderStatistics;
        return host.CaptureBackBufferPixels();
    }

    private static Direct2DImageRenderHost Host(CadDocument document)
    {
        var viewport = new CadViewport();
        viewport.SetSize(Size, Size);
        viewport.SetView(1, new(Size / 2.0, Size / 2.0));
        var host = new Direct2DImageRenderHost();
        host.AttachImageSource(new ImageSource());
        host.SetSize(Size, Size);
        host.SetScene(document, viewport, prepareResourcesInBackground: false);
        host.SetRenderOptions(new CadRenderOptions
        {
            DrawGrid = false, DrawOrigin = false, DrawGripHandles = false,
            IsAntialiasingEnabled = false, IsLevelOfDetailEnabled = false, EnableGeometryRealizations = false
        });
        return host;
    }

    // World (x, y) at zoom 1 around the image centre; pixels are BGRA, y down.
    private static void AssertColour(byte[] pixels, double x, double y, (int Min, int Max) red, (int Min, int Max) blue, string where)
    {
        var px = (int)Math.Round(Size / 2.0 + x);
        var py = (int)Math.Round(Size / 2.0 - y);
        var index = (py * Size + px) * 4;
        int b = pixels[index], r = pixels[index + 2];
        Assert.True(r >= red.Min && r <= red.Max && b >= blue.Min && b <= blue.Max,
            $"{where} at ({x}, {y}): red {r}, blue {b}; expected red {red.Min}-{red.Max}, blue {blue.Min}-{blue.Max}.");
    }

    private static void AssertSimilar(byte[] expected, byte[] actual, int channelTolerance)
    {
        Assert.Equal(expected.Length, actual.Length);
        var different = 0;
        var largest = 0;
        for (var i = 0; i < expected.Length; i++)
        {
            var difference = Math.Abs(expected[i] - actual[i]);
            largest = Math.Max(largest, difference);
            if (difference > channelTolerance)
                different++;
        }
        Assert.True(different <= expected.Length / 4 / 200,
            $"{different} channel values differ by more than {channelTolerance} (largest difference {largest}).");
    }

    private sealed class ImageSource : ID3D11ImageSource
    {
        public int SurfaceWidth => Size;
        public int SurfaceHeight => Size;
        public void SetSize(int width, int height) { }
        public void SetSurface(nint surface9Ptr) { }
        public void Present(Action presentAction, IReadOnlyList<IntRect>? dirtyRects = null) => presentAction();
        public void Invalidate() { }
        public void Invalidate(IntRect dirtyRect) { }
        public void Invalidate(IReadOnlyList<IntRect> dirtyRects) { }
    }
}
