using Direct2dCad.Db;
using Direct2dCad.Db.Cad;
using Direct2dCad.Db.Data.Entities;
using Direct2dCad.Db.Geometry;
using Direct2dCad.Rendering;
using Direct2dCad.Rendering.Direct2D.Hosting;

namespace Direct2dCad.Windows.IntegrationTests;

[Trait("Category", "WindowsIntegration")]
public sealed class LineTypeRenderingTests
{
    private const int Width = 260;
    private const int Height = 100;
    private const double Zoom = 2;

    [Theory]
    [InlineData(0.25)]
    [InlineData(2.0)]
    public void LineTypeDashesAreDocumentLengthsWhateverTheLineWeight(double lineWeight)
    {
        // Direct2D takes dash lengths in stroke widths; line types were passed in document units unscaled, so
        // their dashes grew with the line weight (and changed with zoom), while print drew document lengths.
        var document = CadDocument.Create("Line type");
        var lineType = document.CreateLineType("dash10", [10, -10]);
        var style = document.CreateGraphicStyle("dashed", CadColor.Red, new CadLineWeight(lineWeight), lineType);
        document.AddLine(new CadPointD(5, 24.75), new CadPointD(125, 24.75), graphicStyleId: style);

        var runs = LitRuns(Render(document), Height - 50);

        // 10 document units at zoom 2: 20 pixels on, 20 off.
        Assert.NotEmpty(runs);
        Assert.InRange(Median(runs), 17, 23);
    }

    [Fact]
    public void DotsAndShortDashesAreDrawnWithFlatDashCaps()
    {
        // Direct2D's dots are zero-length dashes, which a flat dash cap does not draw.
        var document = CadDocument.Create("Dots");
        // On pixel centres (screen rows 50 and 80): aliased thin lines on a pixel boundary cover no pixel.
        var dotted = document.AddLine(new CadPointD(5, 24.75), new CadPointD(125, 24.75));
        dotted.SetLineWeight(new CadLineWeight(1.0));
        dotted.SetStrokeStyle(new CadStrokeStyle(
            CadStrokeCap.Flat, CadStrokeCap.Flat, CadStrokeCap.Flat, CadStrokeDashStyle.Dot, CadStrokeLineJoin.Miter));
        // Line types cannot hold zero-length dashes, but a dash much shorter than the line is as thin a sliver.
        var lineType = document.CreateLineType("short dashes", [0.05, -2]);
        var style = document.CreateGraphicStyle("dotted", CadColor.Red, new CadLineWeight(1.0), lineType);
        document.AddLine(new CadPointD(5, 9.75), new CadPointD(125, 9.75), graphicStyleId: style);

        var pixels = Render(document);

        Assert.True(LitRuns(pixels, Height - 50).Count > 10, "the dotted stroke style drew no dots");
        Assert.True(LitRuns(pixels, Height - 20).Count > 10, "the line type's short dashes were not drawn");
    }

    private static byte[] Render(CadDocument document)
    {
        var viewport = new CadViewport();
        viewport.SetSize(Width, Height);
        viewport.SetView(Zoom, new CadPointD(0, Height));
        using var host = new Direct2DImageRenderHost();
        host.AttachImageSource(new ImageSource());
        host.SetSize(Width, Height);
        host.SetScene(document, viewport, prepareResourcesInBackground: false);
        host.SetRenderOptions(new CadRenderOptions
        {
            DrawGrid = false,
            DrawOrigin = false,
            DrawGripHandles = false,
            IsAntialiasingEnabled = false,
            IsLevelOfDetailEnabled = false
        });
        host.Render(CadRenderInvalidation.Full);
        return host.CaptureBackBufferPixels();
    }

    // Lengths of the runs of drawn pixels along the rows near y, in the middle of the line (ends excluded).
    private static List<int> LitRuns(byte[] bgra, int y)
    {
        var runs = new List<int>();
        var run = 0;
        for (var x = 20; x < Width - 20; x++)
        {
            var lit = false;
            for (var row = y - 3; row <= y + 3; row++)
            {
                var index = (row * Width + x) * 4;
                lit |= Math.Abs(bgra[index] - bgra[0]) + Math.Abs(bgra[index + 1] - bgra[1]) +
                       Math.Abs(bgra[index + 2] - bgra[2]) > 96;
            }
            if (lit)
                run++;
            else if (run > 0)
            {
                runs.Add(run);
                run = 0;
            }
        }
        return runs;
    }

    private static double Median(List<int> values)
    {
        var sorted = values.Order().ToArray();
        return sorted[sorted.Length / 2];
    }

    private sealed class ImageSource : ID3D11ImageSource
    {
        public int SurfaceWidth { get; private set; } = Width;
        public int SurfaceHeight { get; private set; } = Height;
        public void SetSize(int width, int height) => (SurfaceWidth, SurfaceHeight) = (width, height);
        public void SetSurface(nint surface9Ptr) { }
        public void Present(Action presentAction, IReadOnlyList<IntRect>? dirtyRects = null) => presentAction();
        public void Invalidate() { }
        public void Invalidate(IntRect dirtyRect) { }
        public void Invalidate(IReadOnlyList<IntRect> dirtyRects) { }
    }
}
