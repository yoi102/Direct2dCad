using Direct2dCad.Db;
using Direct2dCad.Db.Cad;
using Direct2dCad.Db.Data.Entities;
using Direct2dCad.Db.Geometry;
using Direct2dCad.Desktop.Printing;
using Direct2dCad.ViewModels.Services.Platform.Printing;
using Direct2dCad.Windows.Interop;

namespace Direct2dCad.Windows.IntegrationTests;

/// <summary>
/// The page both desktop hosts print (CadPrintPages, the Direct2D print control in Windows.Interop), written to XPS
/// and read back through WPF's XPS reader: its size and placement, what stays vector (paths and glyph runs) and what
/// is a picture, and the print behaviour WPF's own print renderer had before WPF moved onto this page.
/// </summary>
[Trait("Category", "WindowsIntegration")]
public sealed class SharedPrintPageTests
{
    [Fact]
    [System.Runtime.Versioning.SupportedOSPlatform("windows10.0")]
    public async Task PrintsLinesArcsTextAndBlocksAsVectorsAndOnlyTheImageAndOleAsPictures()
    {
        var page = await XpsPageInspector.PrintAsync(PrintConvergenceDrawing.Create(includeHatch: false));

        Assert.Equal(PrintConvergenceDrawing.PageWidth, page.Width, 2);
        Assert.Equal(PrintConvergenceDrawing.PageHeight, page.Height, 2);
        Assert.Equal(2, page.Glyphs);
        Assert.Equal(2, page.Images);
        Assert.InRange(page.Paths, 13, int.MaxValue);
    }

    // Direct2DHatchRenderer drew hatch lines inside a geometric-mask layer with PrimitiveBlend.Copy, which the
    // Direct2D print control cannot express in XPS: it rasterized the page at 300 DPI into eleven full-page images,
    // with the hatch and the model lines under it inside one of them.
    [Fact]
    [System.Runtime.Versioning.SupportedOSPlatform("windows10.0")]
    public async Task KeepsHatchesVector()
    {
        var plain = await XpsPageInspector.PrintAsync(PrintConvergenceDrawing.Create(includeHatch: false));
        var hatched = await XpsPageInspector.PrintAsync(PrintConvergenceDrawing.Create(includeHatch: true));

        Assert.Equal(plain.Images, hatched.Images);
        Assert.Equal(plain.Glyphs, hatched.Glyphs);
        Assert.InRange(hatched.Paths - plain.Paths, 15, int.MaxValue);
    }

    // Text was drawn with a layout clip (DrawTextOptions.Clip), which the print control rasterizes under a rotated or
    // slanted transform: rotated text and oblique styles became images, and a rotated layout viewport became one
    // image with its lines.
    [Fact]
    [System.Runtime.Versioning.SupportedOSPlatform("windows10.0")]
    public async Task KeepsRotatedSlantedAndCjkTextVector()
    {
        var page = await XpsPageInspector.PrintAsync(PrintConvergenceDrawing.CreateText());

        Assert.Equal(0, page.Images);
        Assert.InRange(page.Glyphs, 4, int.MaxValue);
    }

    [Fact]
    [System.Runtime.Versioning.SupportedOSPlatform("windows10.0")]
    public async Task KeepsHatchPatternsLineTypesAndLineWeightsVectorAroundTwoImages()
    {
        var page = await XpsPageInspector.PrintAsync(PrintConvergenceDrawing.CreateStyles());

        Assert.Equal(2, page.Images);
        // Each hatch line is one path, a dashed family's line one dashed path (not one a dash).
        Assert.InRange(page.Paths, 100, int.MaxValue);
    }

    [Fact]
    [System.Runtime.Versioning.SupportedOSPlatform("windows10.0")]
    public async Task DrawsGradientFillsAsVectors()
    {
        var page = await XpsPageInspector.PrintAsync(PrintConvergenceDrawing.CreateGradients());

        Assert.Equal(0, page.Images);
        Assert.InRange(page.Paths, 10, int.MaxValue);
    }

    // The sheet's border (5 mm inside its 200 x 150 mm edge) lands where the placement puts the sheet on the page.
    [Theory]
    [InlineData(CadPaperScaling.ActualSize)]
    [InlineData(CadPaperScaling.Fit)]
    [InlineData(CadPaperScaling.Custom)]
    [System.Runtime.Versioning.SupportedOSPlatform("windows10.0")]
    public async Task PlacesTheSheetOnThePageByItsScaling(CadPaperScaling scaling)
    {
        var request = PrintConvergenceDrawing.Create(includeHatch: true);
        var placement = CadPrintPlacement.Calculate(request.PaperBounds, PrintConvergenceDrawing.Printable, scaling, percent: 80);
        var page = await XpsPageInspector.PrintAsync(request, placement);

        Assert.Equal(PrintConvergenceDrawing.PageWidth, page.Width, 2);
        Assert.Equal(PrintConvergenceDrawing.PageHeight, page.Height, 2);
        var row = (int)Math.Round(placement.Output.MinY + (150 - 85) * placement.Scale);
        var (left, right) = InkColumns(page, row);
        Assert.InRange(left, placement.Output.MinX + 5 * placement.Scale - 2, placement.Output.MinX + 5 * placement.Scale + 1);
        Assert.InRange(right, placement.Output.MinX + 195 * placement.Scale - 1, placement.Output.MinX + 195 * placement.Scale + 2);
    }

    // WPF print clipped the page to the range (the sheet, the model extents or the current view); the shared page
    // clipped only to the printable area, so model content beside the current view printed in the page's margins.
    [Fact]
    [System.Runtime.Versioning.SupportedOSPlatform("windows10.0")]
    public async Task PrintsOnlyTheRangeNotContentBesideIt()
    {
        var document = CadDocument.Create("Print range");
        var heavy = document.CreateGraphicStyle("Print heavy", CadColor.Black, new CadLineWeight(1.0), LineTypeId.Continuous);
        document.AddLine(new CadPointD(10, 10), new CadPointD(90, 90), graphicStyleId: heavy);
        // Beside the range, within the printable area once the range is fitted to the page (page x 26 to 83).
        document.AddLine(new CadPointD(-15, 50), new CadPointD(-5, 50), graphicStyleId: heavy);
        var request = new CadPrintRequest(document.Name, document, CadRectD.FromXYWH(0, 0, 100, 100), LayoutId.Default) { IsModelSpace = true };
        var placement = CadPrintPlacement.Calculate(request.PaperBounds, PrintConvergenceDrawing.Printable, CadPaperScaling.Fit);

        var page = await XpsPageInspector.PrintAsync(request, placement);

        var row = (int)Math.Round(placement.Output.MinY + 50 * placement.Scale);
        var (left, _) = InkColumns(page, row);
        Assert.InRange(left, placement.Output.MinX - 2, placement.Output.MaxX);
    }

    // The model extents are the entities' geometric bounds, without line weights: clipped to them (with under a DIP to
    // spare), a 2 mm border on the extents lost the outer half of its width, 3.8 of its 7.6 DIPs. The extents keep a
    // margin for their line weights; the printable area still limits it.
    [Fact]
    [System.Runtime.Versioning.SupportedOSPlatform("windows10.0")]
    public async Task KeepsTheWholeWidthOfAHeavyBorderOnTheModelExtents()
    {
        var document = CadDocument.Create("Heavy border");
        var heavy = document.CreateGraphicStyle("Print border", CadColor.Black, new CadLineWeight(2.0), LineTypeId.Continuous);
        CadPointD[] corners = [new(0, 0), new(100, 0), new(100, 100), new(0, 100)];
        for (var index = 0; index < corners.Length; index++)
            document.AddLine(corners[index], corners[(index + 1) % corners.Length], graphicStyleId: heavy);
        var request = new CadPrintRequest(document.Name, document, CadRectD.FromXYWH(0, 0, 100, 100), LayoutId.Default) { IsModelSpace = true };
        var placement = CadPrintPlacement.Calculate(request.PaperBounds, PrintConvergenceDrawing.Printable, CadPaperScaling.Fit);

        var page = await XpsPageInspector.PrintAsync(request, placement);

        // The left border's centre is the extents' left edge, 100 DIPs inside the printable area.
        var row = (int)Math.Round(placement.Output.MinY + 50 * placement.Scale);
        var halfWidth = CadPrintPlacement.DipsPerMillimeter;
        var (left, right) = InkColumns(page, row);
        Assert.InRange(left, placement.Output.MinX - halfWidth - 1.5, placement.Output.MinX - halfWidth + 1);
        Assert.InRange(right, placement.Output.MaxX + halfWidth - 1.5, placement.Output.MaxX + halfWidth + 1);
    }

    // The printable clip took its right edge as the rounded-up left edge plus the rounded-down width: a printable area
    // from 18.1 to 773.6 DIPs let the page print to 774, past what the printer can print.
    [Fact]
    [System.Runtime.Versioning.SupportedOSPlatform("windows10.0")]
    public async Task NothingPrintsPastTheEdgeOfThePrintableArea()
    {
        var document = CadDocument.Create("Printable edge");
        var heavy = document.CreateGraphicStyle("Print band", CadColor.Black, new CadLineWeight(2.0), LineTypeId.Continuous);
        document.AddLine(new CadPointD(-50, 50), new CadPointD(350, 50), graphicStyleId: heavy);
        var request = new CadPrintRequest(document.Name, document, CadRectD.FromXYWH(0, 0, 300, 100), LayoutId.Default) { IsModelSpace = true };
        var printable = CadRectD.FromXYWH(18.1, 12, 755.5, 576);
        // At actual size the 300 mm range runs past both sides of the printable area.
        var placement = CadPrintPlacement.Calculate(request.PaperBounds, printable, CadPaperScaling.ActualSize);

        var page = await XpsPageInspector.PrintAsync(request, placement);

        var row = (int)Math.Round(placement.Output.MinY + 50 * placement.Scale);
        var (left, right) = InkColumns(page, row);
        Assert.Equal(19, left);
        Assert.Equal(772, right);
    }

    // A device of Direct2D feature level 9.x rasterizes at most 2048 pixels a side: the preview of a large sheet
    // (up to 3072) then failed. Its pixel scale stays within the device's limit.
    [Theory]
    [InlineData(2048)]
    [InlineData(16384)]
    public void KeepsThePreviewWithinTheDevicesBitmapSize(int maximumBitmapSize)
    {
        // A0 portrait in DIPs.
        var area = CadRectD.FromXYWH(0, 0, 841 * CadPrintPlacement.DipsPerMillimeter, 1189 * CadPrintPlacement.DipsPerMillimeter);

        var scale = CadPrintPages.ResolvePreviewPixelScale(area, maximumBitmapSize);

        Assert.InRange(Math.Ceiling(area.Height * scale), 1, Math.Min(maximumBitmapSize, CadPrintPages.MaximumPreviewPixelSide));
        Assert.True(scale <= CadPrintPages.ResolvePreviewPixelScale(area));
    }

    // The preview draws the same recording the print control prints: the XPS page and the preview at its own
    // resolution agree pixel for pixel, within anti-aliasing.
    [Fact]
    [System.Runtime.Versioning.SupportedOSPlatform("windows10.0")]
    public async Task PreviewShowsWhatIsPrinted()
    {
        var request = PrintConvergenceDrawing.Create(includeHatch: true);
        var placement = CadPrintPlacement.Calculate(request.PaperBounds, PrintConvergenceDrawing.Printable, CadPaperScaling.Fit);
        var area = CadRectD.FromXYWH(0, 0, PrintConvergenceDrawing.PageWidth, PrintConvergenceDrawing.PageHeight);
        var previewScale = CadPrintPages.ResolvePreviewPixelScale(area);

        var printed = await XpsPageInspector.PrintAsync(request, placement, printDpi: 150, readDpi: previewScale * 96);
        var preview = await StaThread.RunAsync(() => CadPrintPages.RenderPreview(request, request.PaperBounds, placement, area));

        Assert.Equal(CadPrintPages.PreviewDpi / 96, previewScale, 6);
        var previewPage = new XpsPageContents(
            area.Width, area.Height, 0, 0, 0, preview.Pixels, preview.PixelWidth, preview.PixelHeight);
        Assert.InRange(XpsPageInspector.DifferentPixelShare(printed, previewPage, channelTolerance: 64, shift: 1), 0, 0.002);
    }

    // Inverted text knocks its letters out in the paper colour, as WPF print did: the layout's options dropped the
    // background, so the letters took the model-space background colour (dark by default).
    [Fact]
    [System.Runtime.Versioning.SupportedOSPlatform("windows10.0")]
    public async Task KnocksInvertedTextOutInThePaperColour()
    {
        var request = PrintConvergenceDrawing.CreateInvertedText();
        request.Document.GetLayer(LayerId.Default).SetColor(CadColor.FromRgb(0, 0, 128));
        var text = request.Document.Entities.Values.OfType<CadText>().Single(t => t.Text == "Inverted text");
        var placement = CadPrintPlacement.Calculate(request.PaperBounds, PrintConvergenceDrawing.Printable, CadPaperScaling.ActualSize);

        var page = await XpsPageInspector.PrintAsync(request, placement);

        int paper = 0, dark = 0;
        var bounds = text.TextBounds;
        for (var y = (int)Math.Ceiling(placement.Output.MinY + (150 - bounds.MaxY) * placement.Scale);
             y < placement.Output.MinY + (150 - bounds.MinY) * placement.Scale; y++)
        for (var x = (int)Math.Ceiling(placement.Output.MinX + bounds.MinX * placement.Scale);
             x < placement.Output.MinX + bounds.MaxX * placement.Scale; x++)
        {
            var (b, g, r) = Pixel(page, x, y);
            if (Math.Abs(r - 250) + Math.Abs(g - 240) + Math.Abs(b - 200) < 40)
                paper++;
            if (r + g + b < 40)
                dark++;
        }
        Assert.True(paper > 60 && dark < 5, $"{paper} letter pixels in the paper colour, {dark} dark.");
    }

    // Line weights are millimetres on paper whatever the print scale: the shared page drew them in drawing units,
    // so they scaled with Fit and Custom, and in model space a 1 mm weight became 1 model unit, a hairline here.
    [Fact]
    [System.Runtime.Versioning.SupportedOSPlatform("windows10.0")]
    public async Task KeepsModelSpaceLineWeightsAtTheirPlottedWidth()
    {
        var request = PrintConvergenceDrawing.CreateModelSpaceLineWeights();
        var placement = CadPrintPlacement.Calculate(request.PaperBounds, PrintConvergenceDrawing.Printable, CadPaperScaling.Fit);

        var page = await XpsPageInspector.PrintAsync(request, placement);

        // The top of the 200-unit circle around (500, 300): a 1 mm stroke is 3.78 DIPs.
        var x = (int)Math.Round(placement.Output.MinX + 500 * placement.Scale);
        var y = placement.Output.MinY + (600 - 500) * placement.Scale;
        Assert.InRange(InkRun(page, x, y), 3, 5);
    }

    // A sheet printed at half its size keeps its line weights, on paper and through a layout viewport.
    [Theory]
    [InlineData(CadPaperScaling.Fit)]
    [InlineData(CadPaperScaling.Custom)]
    [System.Runtime.Versioning.SupportedOSPlatform("windows10.0")]
    public async Task KeepsSheetLineWeightsAtTheirPlottedWidthWhenScaled(CadPaperScaling scaling)
    {
        var request = PrintConvergenceDrawing.CreateSheetLineWeights();
        var placement = CadPrintPlacement.Calculate(request.PaperBounds, PrintConvergenceDrawing.Printable, scaling, percent: 50);

        var page = await XpsPageInspector.PrintAsync(request, placement);

        var dipsPerMillimeter = CadPrintPlacement.DipsPerMillimeter;
        for (var index = 0; index < 3; index++)
        {
            // Each paper line runs from (20, 40 + 60i) to (200, 70 + 60i) mm: a vertical cut through its middle is its
            // width over cos(9.46 degrees).
            var x = (int)Math.Round(placement.Output.MinX + 110 * placement.Scale);
            var y = placement.Output.MinY + (297 - (55 + 60 * index)) * placement.Scale;
            var expected = (index + 1) * dipsPerMillimeter / Math.Cos(Math.Atan2(30, 180));
            Assert.InRange(InkRun(page, x, y), expected - 1.5, expected + 1.5);
        }

        // The middle circle in the half-scale viewport: model (0, 0) radius 40 is sheet (310, 145) radius 20, 2 mm wide.
        var top = placement.Output.MinY + (297 - 165) * placement.Scale;
        Assert.InRange(InkRun(page, (int)Math.Round(placement.Output.MinX + 310 * placement.Scale), top), 2 * dipsPerMillimeter - 1.5,
            2 * dipsPerMillimeter + 1.5);
    }

    // The hatch follows the rotated rectangle: inside it the lines print, at a corner of its unrotated frame (outside
    // the turned rectangle) nothing does.
    [Fact]
    [System.Runtime.Versioning.SupportedOSPlatform("windows10.0")]
    public async Task HatchesRotatedRectanglesAndEllipsesWithinTheirTurnedOutline()
    {
        var request = PrintConvergenceDrawing.CreateRotatedHatches();
        var placement = CadPrintPlacement.Calculate(request.PaperBounds, PrintConvergenceDrawing.Printable, CadPaperScaling.ActualSize);

        var page = await XpsPageInspector.PrintAsync(request, placement);

        Assert.Equal(0, page.Images);
        (double X, double Y) ToPage(double x, double y) => (placement.Output.MinX + x * placement.Scale, placement.Output.MinY + (150 - y) * placement.Scale);
        var center = ToPage(55, 50);
        Assert.True(HasInk(page, center.X, center.Y, radius: 7), "no hatch inside the rotated rectangle");
        var corner = ToPage(22, 32);
        Assert.False(HasInk(page, corner.X, corner.Y, radius: 2), "hatch outside the rotated rectangle");
        var ellipseCenter = ToPage(140, 70);
        Assert.True(HasInk(page, ellipseCenter.X, ellipseCenter.Y, radius: 7), "no hatch inside the rotated ellipse");
    }

    // The print page rasterized OLE objects at its own 96 DPI whatever print resolution was chosen; WPF print asked the
    // OLE server for the pixels the object covers at the print resolution, and so does the page now.
    [Theory]
    [InlineData(96)]
    [InlineData(300)]
    [InlineData(600)]
    [System.Runtime.Versioning.SupportedOSPlatform("windows10.0")]
    public async Task RasterizesOleAtThePrintResolution(int dpi)
    {
        var request = PrintConvergenceDrawing.Create(includeHatch: false);
        var placement = CadPrintPlacement.Calculate(request.PaperBounds, PrintConvergenceDrawing.Printable, CadPaperScaling.Fit);
        var sizes = new HashSet<(int Width, int Height)>();
        var recorded = request with
        {
            OleDrawCallback = oleRequest =>
            {
                sizes.Add((oleRequest.FullPixelWidth, oleRequest.FullPixelHeight));
                return PrintConvergenceDrawing.DrawOle(oleRequest);
            }
        };

        await StaThread.RunAsync(() =>
        {
            using var page = CadPrintPages.CreateVectorPage(
                recorded, recorded.PaperBounds, placement, PrintConvergenceDrawing.PageWidth, PrintConvergenceDrawing.PageHeight, dpi);
            return true;
        });

        var (width, height) = Assert.Single(sizes);
        Assert.InRange(width, 45 * placement.Scale * dpi / 96 - 1, 45 * placement.Scale * dpi / 96 + 1);
        Assert.InRange(height, 35 * placement.Scale * dpi / 96 - 1, 35 * placement.Scale * dpi / 96 + 1);
    }

    [Theory]
    [InlineData(float.NaN)]
    [InlineData(float.PositiveInfinity)]
    [InlineData(0f)]
    [InlineData(-72f)]
    [System.Runtime.Versioning.SupportedOSPlatform("windows10.0")]
    public void VectorPrintingSubmitRejectsNonFiniteOrNonPositiveDpi(float dpi)
    {
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            VectorPrinting.Submit(1, 1, "Printer", "Job", 0, 100, 100, dpi));
    }

    private static (byte B, byte G, byte R) Pixel(XpsPageContents page, int x, int y)
    {
        var index = (y * page.PixelWidth + x) * 4;
        return (page.Pixels[index], page.Pixels[index + 1], page.Pixels[index + 2]);
    }

    private static bool IsInk(XpsPageContents page, int x, int y)
    {
        var (b, g, r) = Pixel(page, x, y);
        return b < 160 || g < 160 || r < 160;
    }

    private static bool HasInk(XpsPageContents page, double x, double y, int radius)
    {
        for (var row = Math.Max(0, (int)Math.Round(y) - radius); row <= Math.Min(page.PixelHeight - 1, (int)Math.Round(y) + radius); row++)
        for (var column = Math.Max(0, (int)Math.Round(x) - radius); column <= Math.Min(page.PixelWidth - 1, (int)Math.Round(x) + radius); column++)
        {
            if (IsInk(page, column, row))
                return true;
        }
        return false;
    }

    // The leftmost and rightmost columns with ink in a row.
    private static (int Left, int Right) InkColumns(XpsPageContents page, int row)
    {
        int left = -1, right = -1;
        for (var x = 0; x < page.PixelWidth; x++)
        {
            if (!IsInk(page, x, row))
                continue;
            if (left < 0)
                left = x;
            right = x;
        }
        Assert.True(left >= 0, $"no ink in row {row}");
        return (left, right);
    }

    // The length of the ink run in column x through the row nearest y (the width of a horizontal-ish stroke there).
    private static int InkRun(XpsPageContents page, int x, double y)
    {
        var start = (int)Math.Round(y);
        var found = -1;
        for (var offset = 0; offset <= 4 && found < 0; offset++)
        {
            if (start + offset < page.PixelHeight && IsInk(page, x, start + offset))
                found = start + offset;
            else if (start - offset >= 0 && IsInk(page, x, start - offset))
                found = start - offset;
        }
        Assert.True(found >= 0, $"no ink near ({x}, {y:0.#})");
        var top = found;
        while (top > 0 && IsInk(page, x, top - 1))
            top--;
        var bottom = found;
        while (bottom < page.PixelHeight - 1 && IsInk(page, x, bottom + 1))
            bottom++;
        return bottom - top + 1;
    }
}
