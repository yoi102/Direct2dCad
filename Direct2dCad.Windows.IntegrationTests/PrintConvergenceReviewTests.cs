using System.IO;
using System.Printing;
using System.Windows;
using System.Windows.Media;
using System.Windows.Xps.Packaging;
using Direct2dCad.Db.Geometry;
using Direct2dCad.Rendering;
using Direct2dCad.Rendering.Direct2D.Hosting;
using Direct2dCad.ViewModels.Services.Platform.Printing;
using Direct2dCad.Windows.Interop;
using Direct2dCad.wpf.Services.Printing.Vector;

namespace Direct2dCad.Windows.IntegrationTests;

/// <summary>
/// The gate for moving WPF printing onto the shared Direct2D print path (Direct2DVectorPage, then the Direct2D
/// print control in Windows.Interop) that Avalonia uses. Both outputs are written to XPS, read back through
/// WPF's XPS reader and compared: the same number of vector paths, glyph runs and images, and the same page
/// pixels within anti-aliasing tolerance. The skipped tests are the differences that still keep WPF on its own
/// print renderer (CadVectorPrintRenderer).
/// </summary>
[Trait("Category", "WindowsIntegration")]
public sealed class PrintConvergenceReviewTests
{
    [Fact]
    [System.Runtime.Versioning.SupportedOSPlatform("windows10.0")]
    public async Task SharedDirect2DPrintMatchesWpfVectorPrintForLinesArcsTextBlocksImagesAndOle()
    {
        var (wpf, shared) = await PrintBothAsync(PrintConvergenceDrawing.Create(includeHatch: false));

        Assert.Equal(wpf.Width, shared.Width, 2);
        Assert.Equal(wpf.Height, shared.Height, 2);
        Assert.Equal(wpf.Glyphs, shared.Glyphs);
        Assert.Equal(wpf.Paths, shared.Paths);
        Assert.Equal(wpf.Images, shared.Images);
        Assert.InRange(XpsPageInspector.DifferentPixelShare(wpf, shared, channelTolerance: 64, shift: 1), 0, 0.001);
    }

    // Direct2DHatchRenderer drew hatch lines inside a geometric-mask layer with PrimitiveBlend.Copy, which the
    // Direct2D print control cannot express in XPS: it rasterized the page at 300 DPI into eleven full-page
    // images, with the hatch and the model lines under it inside one of them.
    [Fact]
    [System.Runtime.Versioning.SupportedOSPlatform("windows10.0")]
    public async Task SharedDirect2DPrintKeepsHatchesVectorLikeWpf()
    {
        var (wpf, shared) = await PrintBothAsync(PrintConvergenceDrawing.Create(includeHatch: true));

        Assert.Equal(wpf.Images, shared.Images);
        Assert.Equal(wpf.Glyphs, shared.Glyphs);
        Assert.InRange(XpsPageInspector.DifferentPixelShare(wpf, shared, channelTolerance: 64, shift: 1), 0, 0.001);
    }

    // Text was drawn with a layout clip (DrawTextOptions.Clip), which the print control rasterizes under a rotated
    // or slanted transform: rotated text and oblique styles became images, and a rotated layout viewport became
    // one image with its lines. Glyph runs are not counted: WPF and DirectWrite split font fallback differently.
    [Fact]
    [System.Runtime.Versioning.SupportedOSPlatform("windows10.0")]
    public async Task SharedDirect2DPrintKeepsRotatedSlantedAndCjkTextVectorLikeWpf()
    {
        var (wpf, shared) = await PrintBothAsync(PrintConvergenceDrawing.CreateText());

        Assert.Equal(0, wpf.Images);
        Assert.Equal(0, shared.Images);
        Assert.InRange(shared.Glyphs, 4, int.MaxValue);
        Assert.InRange(XpsPageInspector.DifferentPixelShare(wpf, shared, channelTolerance: 64, shift: 1), 0, 0.001);
    }

    [Fact]
    [System.Runtime.Versioning.SupportedOSPlatform("windows10.0")]
    public async Task SharedDirect2DPrintMatchesWpfForHatchPatternsLineTypesLineWeightsAndImages()
    {
        var (wpf, shared) = await PrintBothAsync(PrintConvergenceDrawing.CreateStyles());

        Assert.Equal(wpf.Images, shared.Images);
        Assert.InRange(XpsPageInspector.DifferentPixelShare(wpf, shared, channelTolerance: 64, shift: 1), 0, 0.001);
    }

    [Theory]
    [InlineData(CadPaperScaling.ActualSize)]
    [InlineData(CadPaperScaling.Fit)]
    [System.Runtime.Versioning.SupportedOSPlatform("windows10.0")]
    public async Task SharedDirect2DPrintPlacesTheSheetLikeWpf(CadPaperScaling scaling)
    {
        var (wpf, shared) = await PrintBothAsync(PrintConvergenceDrawing.Create(includeHatch: true), scaling);

        Assert.Equal(wpf.Width, shared.Width, 2);
        Assert.Equal(wpf.Height, shared.Height, 2);
        Assert.InRange(XpsPageInspector.DifferentPixelShare(wpf, shared, channelTolerance: 64, shift: 1), 0, 0.001);
    }

    // Direct2DResourceCache gave a gradient fill style a brush only when all its stops shared one colour, so the
    // screen and the shared print path drew no fill at all for real gradients; WPF print drew them. Both now lay a
    // gradient out by CadGradientFillLayout, which turns it with a rotated rectangle and a rotated block reference.
    [Fact]
    [System.Runtime.Versioning.SupportedOSPlatform("windows10.0")]
    public async Task SharedDirect2DPrintDrawsGradientFillsLikeWpf()
    {
        var (wpf, shared) = await PrintBothAsync(PrintConvergenceDrawing.CreateGradients());

        Assert.Equal(0, shared.Images);
        Assert.InRange(XpsPageInspector.DifferentPixelShare(wpf, shared, channelTolerance: 64, shift: 1), 0, 0.001);
    }

    // Direct2DLayoutRenderer.CreatePaperSpaceOptions dropped BackgroundColorOverride, so inverted text on a sheet
    // took the model-space background colour (dark by default) for its letters; WPF print uses the paper colour.
    // A sheet of a non-white paper colour shows it, here and in the layout viewport's model.
    [Fact]
    [System.Runtime.Versioning.SupportedOSPlatform("windows10.0")]
    public async Task SharedDirect2DPrintKnocksInvertedTextOutInThePaperColourLikeWpf()
    {
        var (wpf, shared) = await PrintBothAsync(PrintConvergenceDrawing.CreateInvertedText());

        Assert.InRange(XpsPageInspector.DifferentPixelShare(wpf, shared, channelTolerance: 64, shift: 1), 0, 0.001);
    }

    // WPF print draws every line weight at its plotted width (CadLineWeight: millimetres on paper) whatever the
    // print scale. The shared path drew them in drawing units (KeepStrokeWidthScreenConstant off): they scaled
    // with Fit and Custom, and in model space a 1 mm weight became 1 model unit, a hairline on this page.
    [Fact]
    [System.Runtime.Versioning.SupportedOSPlatform("windows10.0")]
    public async Task SharedDirect2DPrintKeepsModelSpaceLineWeightsAtTheirPlottedWidthLikeWpf()
    {
        var (wpf, shared) = await PrintBothAsync(PrintConvergenceDrawing.CreateModelSpaceLineWeights(), CadPaperScaling.Fit);

        Assert.InRange(XpsPageInspector.DifferentPixelShare(wpf, shared, channelTolerance: 64, shift: 1), 0, 0.001);
    }

    // A sheet printed at half its size keeps its line weights, on paper and through a layout viewport.
    [Theory]
    [InlineData(CadPaperScaling.Fit)]
    [InlineData(CadPaperScaling.Custom)]
    [System.Runtime.Versioning.SupportedOSPlatform("windows10.0")]
    public async Task SharedDirect2DPrintKeepsSheetLineWeightsAtTheirPlottedWidthWhenScaledLikeWpf(CadPaperScaling scaling)
    {
        var (wpf, shared) = await PrintBothAsync(PrintConvergenceDrawing.CreateSheetLineWeights(), scaling, percent: 50);

        Assert.InRange(XpsPageInspector.DifferentPixelShare(wpf, shared, channelTolerance: 64, shift: 1), 0, 0.001);
    }

    [Fact]
    [System.Runtime.Versioning.SupportedOSPlatform("windows10.0")]
    public async Task SharedDirect2DPrintHatchesRotatedRectanglesAndEllipsesLikeWpf()
    {
        var (wpf, shared) = await PrintBothAsync(PrintConvergenceDrawing.CreateRotatedHatches());

        Assert.InRange(XpsPageInspector.DifferentPixelShare(wpf, shared, channelTolerance: 64, shift: 1), 0, 0.001);
    }

    // The print page rasterized OLE objects at its own 96 DPI whatever print resolution was chosen; WPF print asks the
    // OLE server for the pixels the object covers at the print resolution.
    [Theory]
    [InlineData(96)]
    [InlineData(300)]
    [InlineData(600)]
    [System.Runtime.Versioning.SupportedOSPlatform("windows10.0")]
    public async Task SharedDirect2DPrintRasterizesOleAtThePrintResolutionLikeWpf(int dpi)
    {
        var request = PrintConvergenceDrawing.Create(includeHatch: false);
        var placement = CadPrintPlacement.Calculate(request.PaperBounds, PrintConvergenceDrawing.Printable, CadPaperScaling.Fit);

        var wpf = await StaThread.RunAsync(() => OleRasterSizes(request, recorded =>
            CadVectorPrintRenderer.CreateVisual(recorded, recorded.Document.GetLayout(recorded.ActiveLayoutId),
                new Rect(placement.Output.MinX, placement.Output.MinY, placement.Output.Width, placement.Output.Height), dpi)));
        var shared = await StaThread.RunAsync(() => OleRasterSizes(request, recorded =>
            CreateSharedPage(recorded, placement, dpi).Dispose()));

        var (wpfWidth, wpfHeight) = Assert.Single(wpf);
        var (sharedWidth, sharedHeight) = Assert.Single(shared);
        Assert.InRange(sharedWidth, wpfWidth - 1, wpfWidth + 1);
        Assert.InRange(sharedHeight, wpfHeight - 1, wpfHeight + 1);
        Assert.InRange(wpfWidth, 45 * placement.Scale * dpi / 96 - 1, 45 * placement.Scale * dpi / 96 + 1);
    }

    private static HashSet<(int Width, int Height)> OleRasterSizes(CadPrintRequest request, Action<CadPrintRequest> print)
    {
        var sizes = new HashSet<(int Width, int Height)>();
        print(request with
        {
            OleDrawCallback = oleRequest =>
            {
                sizes.Add((oleRequest.FullPixelWidth, oleRequest.FullPixelHeight));
                return PrintConvergenceDrawing.DrawOle(oleRequest);
            }
        });
        return sizes;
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

    [System.Runtime.Versioning.SupportedOSPlatform("windows10.0")]
    private static async Task<(XpsPageContents Wpf, XpsPageContents Shared)> PrintBothAsync(
        CadPrintRequest request, CadPaperScaling scaling = CadPaperScaling.ActualSize, double percent = 100)
    {
        var directory = Path.Combine(Path.GetTempPath(), $"Direct2dCad-PrintConvergence-{Guid.NewGuid():N}");
        Directory.CreateDirectory(directory);
        try
        {
            var wpfPath = Path.Combine(directory, "wpf.xps");
            var sharedPath = Path.Combine(directory, "shared.xps");
            var placement = CadPrintPlacement.Calculate(request.PaperBounds, PrintConvergenceDrawing.Printable, scaling, percent);
            await StaThread.RunAsync(() => WriteWpf(request, placement, wpfPath));
            await StaThread.RunAsync(() => WriteShared(request, placement, sharedPath));
            return (await XpsPageInspector.ReadAsync(wpfPath), await XpsPageInspector.ReadAsync(sharedPath));
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    // What CadPrintService hands to the XPS print writer.
    private static bool WriteWpf(CadPrintRequest request, CadPrintPlacement placement, string path)
    {
        var source = CadVectorPrintRenderer.CreateVisual(request, request.Document.GetLayout(request.ActiveLayoutId),
            new Rect(placement.Output.MinX, placement.Output.MinY, placement.Output.Width, placement.Output.Height), 96);
        var visual = new DrawingVisual();
        using (var context = visual.RenderOpen())
        {
            context.DrawRectangle(Brushes.White, null, new Rect(0, 0, PrintConvergenceDrawing.PageWidth, PrintConvergenceDrawing.PageHeight));
            context.PushClip(new RectangleGeometry(new Rect(placement.Printable.MinX, placement.Printable.MinY, placement.Printable.Width, placement.Printable.Height)));
            context.DrawDrawing(VisualTreeHelper.GetDrawing(source));
            context.Pop();
        }
        using var document = new XpsDocument(path, FileAccess.ReadWrite);
        var ticket = new PrintTicket { PageMediaSize = new PageMediaSize(PrintConvergenceDrawing.PageWidth, PrintConvergenceDrawing.PageHeight) };
        XpsDocument.CreateXpsDocumentWriter(document).Write(visual, ticket);
        return true;
    }

    // What the Avalonia WindowsPrintService hands to the Direct2D print control (see its CreateVectorPage).
    [System.Runtime.Versioning.SupportedOSPlatform("windows10.0")]
    private static bool WriteShared(CadPrintRequest request, CadPrintPlacement placement, string path)
    {
        using var page = CreateSharedPage(request, placement, dpi: 96);
        VectorPrinting.ExportXps(page.DevicePointer, page.CommandListPointer, path, (float)PrintConvergenceDrawing.PageWidth, (float)PrintConvergenceDrawing.PageHeight);
        return true;
    }

    private static Direct2DVectorPage CreateSharedPage(CadPrintRequest request, CadPrintPlacement placement, int dpi)
    {
        var bounds = request.PaperBounds;
        var printable = placement.Printable;
        var viewport = new CadViewport();
        viewport.SetSize(PrintConvergenceDrawing.PageWidth, PrintConvergenceDrawing.PageHeight);
        viewport.SetView(placement.Scale, new CadPointD(placement.Output.MinX - bounds.MinX * placement.Scale, placement.Output.MinY + bounds.MaxY * placement.Scale));
        var options = new CadRenderOptions
        {
            ActiveLayoutId = request.IsModelSpace ? null : request.ActiveLayoutId, DrawGrid = false, DrawOrigin = false, DrawGripHandles = false,
            DrawLayoutGuides = false, KeepStrokeWidthScreenConstant = false, MinimumScreenStrokeWidth = 0, EnableGeometryRealizations = false,
            IsLevelOfDetailEnabled = false
        };
        var clip = new CadScreenRect((int)Math.Ceiling(printable.MinX), (int)Math.Ceiling(printable.MinY), (int)Math.Floor(printable.Width), (int)Math.Floor(printable.Height));
        return new Direct2DVectorPage(request.Document, viewport, options, request.OleDrawCallback, clip, oleRasterDpi: dpi);
    }
}
