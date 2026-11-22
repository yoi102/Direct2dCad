using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Direct2dCad.Db;
using Direct2dCad.Db.Cad;
using Direct2dCad.Db.Geometry;
using Direct2dCad.wpf.Services.Printing.Vector;
using Direct2dCad.ViewModels.Services.Platform.Printing;

namespace Direct2dCad.Windows.IntegrationTests;

[Trait("Category", "WindowsIntegration")]
public sealed class VectorPrintImageTests
{
    [Fact]
    public void PrintedLayoutViewportsLeaveOutWhatTheyDoNotShow()
    {
        // Each viewport put the whole of model space into the page under a clip.
        var document = CadDocument.Create("Printed viewport");
        for (var index = 0; index < 2000; index++)
            document.AddLine(new CadPointD(index * 10, 0), new CadPointD(index * 10 + 5, 5));
        var layoutId = document.CreateLayout("paper", 200, 100, createDefaultViewport: false);
        document.AddLayoutViewport(layoutId, CadRectD.FromXYWH(10, 10, 50, 50), new CadPointD(100, 2), 1);
        var layout = document.GetLayout(layoutId);
        var request = new CadPrintRequest("Printed viewport", document, layout.PaperBounds, layoutId);

        var visual = CadVectorPrintRenderer.CreateVisual(request, layout, new Rect(0, 0, 800, 400), embeddedRasterDpi: 96);

        // The viewport shows model x 75..125: a handful of the lines.
        var geometries = Drawings(VisualTreeHelper.GetDrawing(visual)).Count(drawing => drawing is GeometryDrawing);
        Assert.InRange(geometries, 1, 50);
    }

    private static IEnumerable<Drawing> Drawings(Drawing? drawing)
    {
        if (drawing is null)
            yield break;
        yield return drawing;
        if (drawing is DrawingGroup group)
        {
            foreach (var child in group.Children)
            foreach (var descendant in Drawings(child))
                yield return descendant;
        }
    }

    [Fact]
    public void PrintedImagesAreTheRightWayUp()
    {
        // Image pixels are stored bottom row first, as the importers flip them and the screen draws them. Print
        // flipped them once more, so photos came out upside down on paper.
        var document = CadDocument.Create("Printed image");
        document.AddImage(CadRectD.FromXYWH(10, 10, 40, 40), 4, 4, 16, TopRedBottomBlue());
        var request = new CadPrintRequest("Printed image", document, CadRectD.FromXYWH(0, 0, 100, 100), LayoutId.Default)
        {
            IsModelSpace = true
        };

        var visual = CadVectorPrintRenderer.CreateVisual(
            request, document.GetLayout(LayoutId.Default), new Rect(0, 0, 200, 200), embeddedRasterDpi: 96);
        var bitmap = new RenderTargetBitmap(200, 200, 96, 96, PixelFormats.Pbgra32);
        bitmap.Render(visual);
        var pixels = new byte[200 * 200 * 4];
        bitmap.CopyPixels(pixels, 200 * 4, 0);

        // Model (10..50, 10..50) prints at output rows 100..180: red on top, blue below.
        static (byte B, byte R) At(byte[] bgra, int x, int y) => (bgra[(y * 200 + x) * 4], bgra[(y * 200 + x) * 4 + 2]);
        var top = At(pixels, 60, 110);
        var bottom = At(pixels, 60, 170);
        Assert.True(top.R > 200 && top.B < 60, $"top is B={top.B} R={top.R}, expected red");
        Assert.True(bottom.B > 200 && bottom.R < 60, $"bottom is B={bottom.B} R={bottom.R}, expected blue");
    }

    [Fact]
    public void TheScreenShowsTheTestImageRedOnTop()
    {
        // The reference for the print test: what the screen shows.
        var document = CadDocument.Create("Screen image");
        document.AddImage(CadRectD.FromXYWH(10, 10, 40, 40), 4, 4, 16, TopRedBottomBlue());
        var viewport = new Direct2dCad.Rendering.CadViewport();
        viewport.SetSize(200, 200);
        viewport.SetView(2, new CadPointD(0, 200));
        using var host = new Direct2dCad.Rendering.Direct2D.Hosting.Direct2DImageRenderHost();
        host.AttachImageSource(new ImageSource());
        host.SetSize(200, 200);
        host.SetScene(document, viewport, prepareResourcesInBackground: false);
        host.SetRenderOptions(new Direct2dCad.Rendering.CadRenderOptions { DrawGrid = false, DrawOrigin = false, DrawGripHandles = false });
        host.Render(Direct2dCad.Rendering.CadRenderInvalidation.Full);
        var pixels = host.CaptureBackBufferPixels();

        Assert.True(pixels[(110 * 200 + 60) * 4 + 2] > 200, "the screen does not show red on top");
        Assert.True(pixels[(170 * 200 + 60) * 4] > 200, "the screen does not show blue below");
    }

    private sealed class ImageSource : Direct2dCad.Rendering.ID3D11ImageSource
    {
        public int SurfaceWidth { get; private set; } = 200;
        public int SurfaceHeight { get; private set; } = 200;
        public void SetSize(int width, int height) => (SurfaceWidth, SurfaceHeight) = (width, height);
        public void SetSurface(nint surface9Ptr) { }
        public void Present(Action presentAction, IReadOnlyList<Direct2dCad.Rendering.IntRect>? dirtyRects = null) => presentAction();
        public void Invalidate() { }
        public void Invalidate(Direct2dCad.Rendering.IntRect dirtyRect) { }
        public void Invalidate(IReadOnlyList<Direct2dCad.Rendering.IntRect> dirtyRects) { }
    }

    // Stored bottom row first: rows 0-1 are the bottom of the picture (blue), rows 2-3 its top (red).
    private static byte[] TopRedBottomBlue()
    {
        var pixels = new byte[4 * 4 * 4];
        for (var row = 0; row < 4; row++)
        for (var column = 0; column < 4; column++)
        {
            var index = (row * 4 + column) * 4;
            if (row < 2)
                pixels[index] = 255;
            else
                pixels[index + 2] = 255;
            pixels[index + 3] = 255;
        }
        return pixels;
    }
}
