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
/// pixels within anti-aliasing tolerance.
/// </summary>
[Trait("Category", "WindowsIntegration")]
public sealed class PrintConvergenceReviewTests
{
    [Fact]
    [System.Runtime.Versioning.SupportedOSPlatform("windows10.0")]
    public async Task SharedDirect2DPrintMatchesWpfVectorPrintForLinesArcsTextBlocksImagesAndOle()
    {
        var (wpf, shared) = await PrintBothAsync(includeHatch: false);

        Assert.Equal(wpf.Width, shared.Width, 2);
        Assert.Equal(wpf.Height, shared.Height, 2);
        Assert.Equal(wpf.Glyphs, shared.Glyphs);
        Assert.Equal(wpf.Paths, shared.Paths);
        Assert.Equal(wpf.Images, shared.Images);
        Assert.InRange(XpsPageInspector.DifferentPixelShare(wpf, shared, channelTolerance: 64, shift: 1), 0, 0.001);
    }

    // Blocked: Direct2DHatchRenderer draws hatch lines inside a geometric-mask layer with PrimitiveBlend.Copy.
    // The Direct2D print control cannot express that in XPS, so it rasterizes the page at 300 DPI: eleven
    // full-page images, with the hatch and the model lines under it inside one of them. The WPF renderer
    // prints the same hatch as vector lines. WPF keeps its own renderer until Rendering.Direct2D prints
    // hatches as vectors (for example by clipping the hatch lines without the Copy blend in print recordings).
    [Fact(Skip = "Shared Direct2D print path rasterizes hatches; see the comment above.")]
    [System.Runtime.Versioning.SupportedOSPlatform("windows10.0")]
    public async Task SharedDirect2DPrintKeepsHatchesVectorLikeWpf()
    {
        var (wpf, shared) = await PrintBothAsync(includeHatch: true);

        Assert.Equal(wpf.Images, shared.Images);
        Assert.Equal(wpf.Glyphs, shared.Glyphs);
        Assert.InRange(XpsPageInspector.DifferentPixelShare(wpf, shared, channelTolerance: 64, shift: 1), 0, 0.001);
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
    private static async Task<(XpsPageContents Wpf, XpsPageContents Shared)> PrintBothAsync(bool includeHatch)
    {
        var directory = Path.Combine(Path.GetTempPath(), $"Direct2dCad-PrintConvergence-{Guid.NewGuid():N}");
        Directory.CreateDirectory(directory);
        try
        {
            var wpfPath = Path.Combine(directory, "wpf.xps");
            var sharedPath = Path.Combine(directory, "shared.xps");
            var request = PrintConvergenceDrawing.Create(includeHatch);
            var placement = CadPrintPlacement.Calculate(request.PaperBounds, PrintConvergenceDrawing.Printable, CadPaperScaling.ActualSize);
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

    // What the Avalonia WindowsPrintService hands to the Direct2D print control.
    [System.Runtime.Versioning.SupportedOSPlatform("windows10.0")]
    private static bool WriteShared(CadPrintRequest request, CadPrintPlacement placement, string path)
    {
        var bounds = request.PaperBounds;
        var printable = placement.Printable;
        var viewport = new CadViewport();
        viewport.SetSize(PrintConvergenceDrawing.PageWidth, PrintConvergenceDrawing.PageHeight);
        viewport.SetView(placement.Scale, new CadPointD(placement.Output.MinX - bounds.MinX * placement.Scale, placement.Output.MinY + bounds.MaxY * placement.Scale));
        var options = new CadRenderOptions
        {
            ActiveLayoutId = request.ActiveLayoutId, DrawGrid = false, DrawOrigin = false, DrawGripHandles = false, DrawLayoutGuides = false,
            KeepStrokeWidthScreenConstant = false, MinimumScreenStrokeWidth = 0, EnableGeometryRealizations = false, IsLevelOfDetailEnabled = false
        };
        var clip = new CadScreenRect((int)Math.Ceiling(printable.MinX), (int)Math.Ceiling(printable.MinY), (int)Math.Floor(printable.Width), (int)Math.Floor(printable.Height));
        using var page = new Direct2DVectorPage(request.Document, viewport, options, request.OleDrawCallback, clip);
        VectorPrinting.ExportXps(page.DevicePointer, page.CommandListPointer, path, (float)PrintConvergenceDrawing.PageWidth, (float)PrintConvergenceDrawing.PageHeight);
        return true;
    }
}
