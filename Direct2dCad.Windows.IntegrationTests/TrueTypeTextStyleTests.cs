using Direct2dCad.Db.Cad;
using Direct2dCad.Db.Geometry;
using Direct2dCad.Rendering;
using Direct2dCad.Rendering.Direct2D.Hosting;

namespace Direct2dCad.Windows.IntegrationTests;

[Trait("Category", "WindowsIntegration")]
public sealed class TrueTypeTextStyleTests
{
    private const int Width = 320;
    private const int Height = 200;

    [Fact]
    public void TextStyleWidthFactorAndObliqueShapeTrueTypeTextAndItsBounds()
    {
        // Both were applied to stroke-font text only; TrueType text ignored them when drawn and measured.
        var plain = Render(widthFactor: 1, obliqueDegrees: 0);
        var wide = Render(widthFactor: 2, obliqueDegrees: 0);
        var slanted = Render(widthFactor: 1, obliqueDegrees: 30);

        Assert.InRange(wide.InkWidth / (double)plain.InkWidth, 1.8, 2.2);
        Assert.InRange(wide.BoundsWidth / plain.BoundsWidth, 1.8, 2.2);
        // Slanting by 30 degrees moves the top of the letters right by tan 30 = 0.58 of their height.
        var lean = slanted.InkWidth - plain.InkWidth;
        Assert.InRange(lean, plain.InkHeight * 0.4, plain.InkHeight * 0.75);
        Assert.True(slanted.BoundsWidth > plain.BoundsWidth + plain.InkHeight * 0.4);
        foreach (var result in new[] { plain, wide, slanted })
            Assert.Equal(0, result.InkOutsideBounds);
    }

    private static Result Render(double widthFactor, double obliqueDegrees)
    {
        var document = CadDocument.Create("Text style");
        var styleId = document.CreateTextStyle("style", "Arial", 20, widthFactor, obliqueDegrees * Math.PI / 180);
        var text = document.AddText("HHHH", new CadPointD(20, 80), 20, textStyleId: styleId);
        var viewport = new CadViewport();
        viewport.SetSize(Width, Height);
        viewport.SetView(1, new CadPointD(0, Height));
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
            IsTextAntialiasingEnabled = false,
            IsLevelOfDetailEnabled = false
        });
        new Direct2dCad.Editor.CadEditor(document).ApplyDerivedTextBounds(host.MeasurePendingTextBounds(document));
        host.RebuildAll(document);
        host.Render(CadRenderInvalidation.Full);

        var pixels = host.CaptureBackBufferPixels();
        var bounds = text.Bounds;
        var boundsLeft = (int)Math.Floor(bounds.MinX) - 1;
        var boundsRight = (int)Math.Ceiling(bounds.MaxX) + 1;
        var boundsTop = (int)Math.Floor(Height - bounds.MaxY) - 1;
        var boundsBottom = (int)Math.Ceiling(Height - bounds.MinY) + 1;
        int minX = int.MaxValue, maxX = -1, minY = int.MaxValue, maxY = -1, outside = 0;
        for (var y = 0; y < Height; y++)
        {
            for (var x = 0; x < Width; x++)
            {
                var index = (y * Width + x) * 4;
                if (Math.Abs(pixels[index] - pixels[0]) + Math.Abs(pixels[index + 1] - pixels[1]) +
                    Math.Abs(pixels[index + 2] - pixels[2]) < 96)
                {
                    continue;
                }
                minX = Math.Min(minX, x);
                maxX = Math.Max(maxX, x);
                minY = Math.Min(minY, y);
                maxY = Math.Max(maxY, y);
                if (x < boundsLeft || x > boundsRight || y < boundsTop || y > boundsBottom)
                    outside++;
            }
        }
        Assert.True(maxX >= 0, "no text was drawn");
        return new Result(maxX - minX + 1, maxY - minY + 1, bounds.Width, outside);
    }

    private sealed record Result(int InkWidth, int InkHeight, double BoundsWidth, int InkOutsideBounds);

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
