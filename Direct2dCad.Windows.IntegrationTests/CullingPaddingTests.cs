using Direct2dCad.Db.Cad;
using Direct2dCad.Db.Data.Entities;
using Direct2dCad.Db.Geometry;
using Direct2dCad.Rendering;
using Direct2dCad.Rendering.Direct2D.Hosting;

namespace Direct2dCad.Windows.IntegrationTests;

[Trait("Category", "WindowsIntegration")]
public sealed class CullingPaddingTests
{
    private const int Width = 200;
    private const int Height = 200;

    [Fact]
    public void ARegionRedrawnOnItsOwnKeepsTheCornerOfASquareCap()
    {
        // A square cap on a diagonal line reaches 0.71 of the width past the line's bounds, but culling allowed
        // 0.5: a region holding only the cap's corner did not draw the line, and was cleared there.
        var document = CadDocument.Create("Square cap");
        var line = document.AddLine(new CadPointD(50, 50), new CadPointD(100, 100));
        line.SetLineWeight(new CadLineWeight(60 / CadLineWeightDisplay.DipsPerMillimeter));
        line.SetStrokeStyle(new CadStrokeStyle(
            CadStrokeCap.Square, CadStrokeCap.Square, CadStrokeCap.Flat, CadStrokeDashStyle.Solid, CadStrokeLineJoin.Miter));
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
            IsLevelOfDetailEnabled = false
        });
        host.Render(CadRenderInvalidation.Full);
        var full = host.CaptureBackBufferPixels();
        // World (137..141, 98..102), inside the cap but more than 0.5 width plus padding from the bounds.
        var region = new CadScreenRect(137, 98, 4, 4);
        var index = (100 * Width + 139) * 4;
        Assert.True(Math.Abs(full[index] - full[0]) + Math.Abs(full[index + 1] - full[1]) + Math.Abs(full[index + 2] - full[2]) > 96,
            "the test point is not inside the cap");

        host.Render(CadRenderInvalidation.FromScreenRect(region));

        Assert.Equal(full, host.CaptureBackBufferPixels());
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
