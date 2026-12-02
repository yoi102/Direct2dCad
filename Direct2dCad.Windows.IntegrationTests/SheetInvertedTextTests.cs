using Direct2dCad.Db;
using Direct2dCad.Db.Cad;
using Direct2dCad.Db.Data.Entities;
using Direct2dCad.Db.Geometry;
using Direct2dCad.Rendering;
using Direct2dCad.Rendering.Direct2D.Hosting;

namespace Direct2dCad.Windows.IntegrationTests;

/// <summary>
/// Inverted text on a sheet knocks its letters out in the paper colour, as WPF print does: on paper and in the
/// model a layout viewport shows. The layout's options dropped the background, so the letters took the model-space
/// background colour (black by default) on a sheet of any colour, immediately and from layout tiles.
/// </summary>
[Collection("Native zoom pixel comparisons")]
public sealed class SheetInvertedTextTests
{
    private const int Width = 320, Height = 240;
    private static readonly CadColor Paper = CadColor.FromRgb(250, 240, 200);

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    [Trait("Category", "WindowsIntegration")]
    public void InvertedTextOnASheetKnocksOutInThePaperColour(bool prepared)
    {
        var (document, layoutId, paperText, modelText) = Sheet();
        if (prepared)
        {
            // Scene tiles are kept for 1024 entities or more: tiny lines in a corner of the paper and of the model.
            var paperSpace = document.GetLayout(layoutId).PaperSpaceBlockId;
            for (var i = 0; i < 1200; i++)
            {
                document.MoveEntityToBlock(document.AddLine(new(145 + i % 30 * 0.4, 100 + i / 30 * 0.4), new(145.2 + i % 30 * 0.4, 100 + i / 30 * 0.4)).Id, paperSpace);
                document.AddLine(new(50 + i % 30 * 0.4, 10 + i / 30 * 0.3), new(50.2 + i % 30 * 0.4, 10 + i / 30 * 0.3));
            }
        }
        using var host = Host(document, layoutId);
        if (prepared)
        {
            var steps = 0;
            while (steps < 2000 && host.PrepareRenderCacheStep())
                steps++;
            Assert.True(steps < 2000, "preparation never finished");
        }
        host.Render(CadRenderInvalidation.Full);
        var pixels = host.CaptureBackBufferPixels();
        if (prepared)
            Assert.True(host.RenderStatistics.TileReplayCount > 0, $"The frame must come from tiles ({host.RenderStatistics}).");

        AssertKnockedOutInPaper(pixels, paperText.TextBounds, "paper text");
        // The viewport shows the model at scale 1 around the origin, centred on the viewport.
        AssertKnockedOutInPaper(pixels, modelText.TextBounds.Translate(new CadVectorD(75, 35)), "model text in the viewport");
    }

    private static void AssertKnockedOutInPaper(byte[] pixels, CadRectD paperBounds, string what)
    {
        int paper = 0, background = 0;
        for (var y = (int)Math.Ceiling(Height - paperBounds.MaxY * 2); y < (int)(Height - paperBounds.MinY * 2); y++)
        for (var x = (int)Math.Ceiling(paperBounds.MinX * 2); x < (int)(paperBounds.MaxX * 2); x++)
        {
            var index = (y * Width + x) * 4;
            int b = pixels[index], g = pixels[index + 1], r = pixels[index + 2];
            if (Math.Abs(r - Paper.R) + Math.Abs(g - Paper.G) + Math.Abs(b - Paper.B) < 40)
                paper++;
            if (r + g + b < 40)
                background++;
        }
        Assert.True(paper > 60 && background < 5,
            $"{what}: {paper} letter pixels in the paper colour, {background} in the model background colour.");
    }

    private static (CadDocument Document, LayoutId Layout, CadText Paper, CadText Model) Sheet()
    {
        var document = CadDocument.Create("inverted sheet");
        document.GetLayer(LayerId.Default).SetColor(CadColor.FromRgb(0, 0, 128));
        var layoutId = document.CreateLayout("paper", 160, 120, createDefaultViewport: false);
        var layout = document.GetLayout(layoutId);
        layout.SetPaperColor(Paper);
        document.AddLayoutViewport(layoutId, CadRectD.FromXYWH(10, 10, 130, 50), CadPointD.Origin, 1);
        var model = document.AddText("WWWW", new CadPointD(-50, -6), 12, isInverted: true);
        var paper = document.AddText("MMMM", new CadPointD(15, 80), 12, isInverted: true);
        document.MoveEntityToBlock(paper.Id, layout.PaperSpaceBlockId);
        using var writeFactory = Vortice.DirectWrite.DWrite.DWriteCreateFactory<Vortice.DirectWrite.IDWriteFactory>();
        foreach (var text in new[] { model, paper })
            if (Direct2dCad.Rendering.Direct2D.Resources.Direct2DTextServices.TryMeasureTextBounds(writeFactory, document, text, out var bounds))
                text.SetLocalBounds(bounds);
        return (document, layoutId, paper, model);
    }

    private static Direct2DImageRenderHost Host(CadDocument document, LayoutId layoutId)
    {
        var viewport = new CadViewport();
        viewport.SetSize(Width, Height);
        viewport.SetView(2, new CadPointD(0, Height));
        var host = new Direct2DImageRenderHost();
        host.AttachImageSource(new ImageSource());
        host.SetSize(Width, Height);
        host.SetScene(document, viewport, prepareResourcesInBackground: false);
        host.SetRenderOptions(new CadRenderOptions
        {
            ActiveLayoutId = layoutId,
            ActiveOwnerBlockId = document.GetLayout(layoutId).PaperSpaceBlockId,
            DrawGrid = false, DrawOrigin = false, DrawGripHandles = false, DrawLayoutGuides = false,
            IsLevelOfDetailEnabled = false, IsAntialiasingEnabled = false, IsTextAntialiasingEnabled = false
        });
        return host;
    }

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
