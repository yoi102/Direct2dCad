using Direct2dCad.Db;
using Direct2dCad.Db.Cad;
using Direct2dCad.Db.Data.Entities;
using Direct2dCad.Db.Data.Styles.FillStyles;
using Direct2dCad.Db.Geometry;
using Direct2dCad.Desktop.Printing;
using Direct2dCad.ViewModels.Services.Platform.Printing;
using Direct2dCad.Windows.Interop;

namespace Direct2dCad.Windows.IntegrationTests;

/// <summary>
/// Print styles that must match the model and the screen, on the printed page both hosts submit (WPF print had
/// these wrong before it moved onto that page; it must keep them right).
/// </summary>
[Trait("Category", "WindowsIntegration")]
public sealed class VectorPrintStyleTests
{
    private const int PagePixels = 200;

    [Fact]
    [System.Runtime.Versioning.SupportedOSPlatform("windows10.0")]
    public async Task PrintedLinearGradientsReadTheirAngleInRadians()
    {
        // The model stores the gradient angle in radians (the fill tools convert from degrees, the SVG export
        // reads radians). WPF print read it as degrees, so a 90 degree gradient printed almost left to right.
        var document = CadDocument.Create("Printed gradient");
        var fill = document.CreateGradientFillStyle(
            "upwards", CadGradientKind.Linear, [new(0, CadColor.Red), new(1, CadColor.Blue)], gradientAngle: Math.PI / 2);
        document.AddRectangle(CadRectD.FromXYWH(0, 0, 100, 100), fillStyleId: fill);
        var pixels = await PrintAsync(document, CadRectD.FromXYWH(0, 0, 100, 100));

        // Angle 90 degrees runs from the first stop at the bottom to the last at the top, the same across a row.
        var top = At(pixels, 100, 10);
        var bottom = At(pixels, 100, 190);
        var left = At(pixels, 10, 100);
        var right = At(pixels, 190, 100);
        Assert.True(top.B > 200 && top.R < 60, $"top is B={top.B} R={top.R}, expected blue");
        Assert.True(bottom.R > 200 && bottom.B < 60, $"bottom is B={bottom.B} R={bottom.R}, expected red");
        Assert.True(Math.Abs(left.R - right.R) <= 8 && Math.Abs(left.B - right.B) <= 8,
            $"left is B={left.B} R={left.R}, right is B={right.B} R={right.R}; expected the same colour");
    }

    [Fact]
    [System.Runtime.Versioning.SupportedOSPlatform("windows10.0")]
    public async Task PrintedTextFollowsItsStyleWidthFactorAndObliqueAngleLikeTheScreen()
    {
        // The screen scales and slants text by its style's width factor and oblique angle
        // (Direct2DTextServices.ResolveWidthAndShear); WPF print drew every style upright at width 1.
        var document = CadDocument.Create("Printed text styles");
        var normalStyle = document.CreateTextStyle("normal", "Arial", 10);
        var wideStyle = document.CreateTextStyle("wide", "Arial", 10, widthFactor: 2);
        var slantedStyle = document.CreateTextStyle("slanted", "Arial", 10, obliqueAngle: Math.PI / 6);
        var normalText = document.AddText("HHH", new CadPointD(5, 70), 10, textStyleId: normalStyle);
        var wideText = document.AddText("HHH", new CadPointD(5, 40), 10, textStyleId: wideStyle);
        var slantedText = document.AddText("III", new CadPointD(5, 10), 10, textStyleId: slantedStyle);
        using (var writeFactory = Vortice.DirectWrite.DWrite.DWriteCreateFactory<Vortice.DirectWrite.IDWriteFactory>())
            foreach (var text in new[] { normalText, wideText, slantedText })
                if (Direct2dCad.Rendering.Direct2D.Resources.Direct2DTextServices.TryMeasureTextBounds(writeFactory, document, text, out var bounds))
                    text.SetLocalBounds(bounds);
        var pixels = await PrintAsync(document, CadRectD.FromXYWH(0, 0, 100, 100));
        var (normal, wide, slanted) = (Rows(normalText), Rows(wideText), Rows(slantedText));

        var normalInk = InkColumns(pixels, normal.Top, normal.Bottom);
        var wideInk = InkColumns(pixels, wide.Top, wide.Bottom);
        var ratio = (wideInk.Right - wideInk.Left) / (double)(normalInk.Right - normalInk.Left);
        Assert.InRange(ratio, 1.8, 2.2);

        // A 30 degree slant moves the tops of the upright strokes right of their feet.
        var ink = InkRows(pixels, slanted.Top, slanted.Bottom);
        var band = Math.Max(1, (ink.Bottom - ink.Top) / 4);
        var top = InkColumns(pixels, ink.Top, ink.Top + band);
        var bottom = InkColumns(pixels, ink.Bottom - band, ink.Bottom);
        Assert.True(top.Left - bottom.Left >= 4, $"tops start at x={top.Left}, feet at x={bottom.Left}; expected a slant");
    }

    // The pixel rows a text's bounds cover on the printed page (model 0..100 maps onto 200 pixels, y up).
    private static (int Top, int Bottom) Rows(CadText text) =>
        ((int)Math.Ceiling((100 - text.Bounds.MaxY) * 2), (int)Math.Floor((100 - text.Bounds.MinY) * 2));

    // The shared print page of the model range on a 200 x 200 DIP page, through the Direct2D print control to XPS.
    [System.Runtime.Versioning.SupportedOSPlatform("windows10.0")]
    private static async Task<byte[]> PrintAsync(CadDocument document, CadRectD paper)
    {
        var request = new CadPrintRequest(document.Name, document, paper, LayoutId.Default) { IsModelSpace = true };
        var placement = CadPrintPlacement.Calculate(paper, CadRectD.FromXYWH(0, 0, PagePixels, PagePixels), CadPaperScaling.Fit);
        var printed = await XpsPageInspector.ExportAsync(path =>
        {
            using var page = CadPrintPages.CreateVectorPage(request, paper, placement, PagePixels, PagePixels);
            VectorPrinting.ExportXps(page.DevicePointer, page.CommandListPointer, path, PagePixels, PagePixels);
        });
        Assert.Equal(PagePixels, printed.PixelWidth);
        Assert.Equal(PagePixels, printed.PixelHeight);
        return printed.Pixels;
    }

    private static (byte B, byte R) At(byte[] bgra, int x, int y) =>
        (bgra[(y * PagePixels + x) * 4], bgra[(y * PagePixels + x) * 4 + 2]);

    // The leftmost and rightmost columns with ink between two rows.
    private static (int Left, int Right) InkColumns(byte[] bgra, int top, int bottom)
    {
        int left = PagePixels, right = -1;
        for (var y = Math.Max(0, top); y <= Math.Min(PagePixels - 1, bottom); y++)
        for (var x = 0; x < PagePixels; x++)
        {
            if (!IsInk(bgra, x, y))
                continue;
            left = Math.Min(left, x);
            right = Math.Max(right, x);
        }
        Assert.True(right >= left, $"no ink between rows {top} and {bottom}");
        return (left, right);
    }

    // The first and last rows with ink between two rows.
    private static (int Top, int Bottom) InkRows(byte[] bgra, int top, int bottom)
    {
        int first = PagePixels, last = -1;
        for (var y = Math.Max(0, top); y <= Math.Min(PagePixels - 1, bottom); y++)
        for (var x = 0; x < PagePixels; x++)
        {
            if (!IsInk(bgra, x, y))
                continue;
            first = Math.Min(first, y);
            last = Math.Max(last, y);
        }
        Assert.True(last >= first, $"no ink between rows {top} and {bottom}");
        return (first, last);
    }

    // Any pixel not near white.
    private static bool IsInk(byte[] bgra, int x, int y)
    {
        var offset = (y * PagePixels + x) * 4;
        return bgra[offset] <= 160 || bgra[offset + 1] <= 160 || bgra[offset + 2] <= 160;
    }
}
