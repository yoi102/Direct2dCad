using Direct2dCad.Db.Geometry;
using Direct2dCad.Rendering;
using Direct2dCad.Rendering.Direct2D.Hosting;
using Direct2dCad.ViewModels.Services.Platform.Printing;

namespace Direct2dCad.Desktop.Printing;

/// <summary>
/// The printed page both desktop hosts preview and submit. The shared Direct2D renderer records the sheet, or the
/// model range, into a command list (<see cref="Direct2DVectorPage"/>) placed on the paper by
/// <see cref="CadPrintPlacement"/> and clipped to that range and the printable area; the hosts hand it to the
/// Direct2D print control (Direct2dCad.Windows.Interop.VectorPrinting). Only their dialogs differ.
/// </summary>
public static class CadPrintPages
{
    /// <summary>The resolution a preview is drawn at, as sharp as the embedded pictures of the earlier WPF preview.</summary>
    public const double PreviewDpi = 150;

    /// <summary>
    /// The longest side of a preview in pixels. A large sheet at <see cref="PreviewDpi"/> (A0 is about 5000 x 7000)
    /// would take hundreds of megabytes; this is still more than a preview window can show on any screen.
    /// </summary>
    public const int MaximumPreviewPixelSide = 3072;

    /// <summary>
    /// How far past the model extents the page still prints, in millimetres of paper. The extents are the entities'
    /// geometric bounds, without their line weights (which print at their plotted width whatever the scale), so a heavy
    /// line on the extents would lose the outer half of its width. Nothing else lies outside the extents.
    /// </summary>
    public const double ExtentsStrokeMarginMillimeters = 5;

    /// <summary>
    /// Whether a range prints best on landscape paper (wider than tall), the orientation a print preview starts in, as
    /// the drawing is laid out rather than as the driver's default.
    /// </summary>
    public static bool PrefersLandscape(CadRectD range) => range.Width > range.Height;

    /// <summary>
    /// The page to print: <paramref name="bounds"/> (millimetres of the sheet, or model units) placed on a
    /// <paramref name="width"/> x <paramref name="height"/> DIP page by <paramref name="scaling"/>, clipped to it and
    /// to <paramref name="printable"/>, recorded for <paramref name="dpi"/>.
    /// </summary>
    public static Direct2DVectorPage CreateVectorPage(
        CadPrintRequest request, CadRectD bounds, double width, double height, CadRectD printable, CadPaperScaling scaling, double percent = 100,
        int dpi = 96) =>
        CreateVectorPage(request, bounds, CadPrintPlacement.Calculate(bounds, printable, scaling, percent), width, height, dpi);

    /// <inheritdoc cref="CreateVectorPage(CadPrintRequest, CadRectD, double, double, CadRectD, CadPaperScaling, double, int)"/>
    public static Direct2DVectorPage CreateVectorPage(
        CadPrintRequest request, CadRectD bounds, CadPrintPlacement placement, double width, double height, int dpi = 96)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(placement);
        // Only the range is printed, as WPF print clipped it before it moved onto this page: content beside the range
        // would otherwise print wherever the printable area reaches past it.
        var clip = Intersect(Outward(RangeClip(request, bounds, placement), 0, 0, width, height), Inward(placement.Printable));
        return Create(request, bounds, placement, CadRectD.FromXYWH(0, 0, width, height), clip, dpi);
    }

    /// <summary>
    /// The page as a preview shows it: <paramref name="area"/> (page DIPs, which may reach past the paper so that
    /// what the printable area clips stays visible) drawn with the range unclipped by the printable area, at
    /// <see cref="PreviewDpi"/>, at most <see cref="MaximumPreviewPixelSide"/> pixels a side and no larger than the
    /// device can rasterize.
    /// </summary>
    public static Direct2DRenderedFrame RenderPreview(CadPrintRequest request, CadRectD bounds, CadPrintPlacement placement, CadRectD area) =>
        RenderPreview(request, bounds, placement, area, out _);

    /// <inheritdoc cref="RenderPreview(CadPrintRequest, CadRectD, CadPrintPlacement, CadRectD)"/>
    /// <param name="pixelScale">The preview pixels per page DIP it was drawn at.</param>
    public static Direct2DRenderedFrame RenderPreview(
        CadPrintRequest request, CadRectD bounds, CadPrintPlacement placement, CadRectD area, out double pixelScale)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(placement);
        if (area.IsEmpty || !(area.Width > 0) || !(area.Height > 0) || !double.IsFinite(area.Width) || !double.IsFinite(area.Height))
            throw new ArgumentOutOfRangeException(nameof(area));
        pixelScale = ResolvePreviewPixelScale(area);
        using var page = Create(request, bounds, placement, area, Outward(RangeClip(request, bounds, placement), area.MinX, area.MinY, area.Width, area.Height), pixelScale * 96);
        // Direct2D devices of feature level 9.x rasterize at most 2048 pixels a side (Direct2DVectorPage.Rasterize
        // refuses a larger preview); later ones 16384.
        pixelScale = Math.Min(pixelScale, ResolvePreviewPixelScale(area, page.MaximumBitmapSize));
        return page.Rasterize(pixelScale);
    }

    /// <summary>Preview pixels per page DIP for <paramref name="area"/>.</summary>
    public static double ResolvePreviewPixelScale(CadRectD area) =>
        Math.Min(PreviewDpi / 96, MaximumPreviewPixelSide / Math.Max(Math.Max(area.Width, area.Height), 1));

    /// <summary>
    /// Preview pixels per page DIP for <paramref name="area"/> on a device that rasterizes at most
    /// <paramref name="maximumBitmapSize"/> pixels a side.
    /// </summary>
    public static double ResolvePreviewPixelScale(CadRectD area, int maximumBitmapSize)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(maximumBitmapSize, 2);
        // One pixel short of the limit: the page's pixel size is rounded up.
        return Math.Min(ResolvePreviewPixelScale(area), (maximumBitmapSize - 1) / Math.Max(Math.Max(area.Width, area.Height), 1));
    }

    // The range on the page, grown past the model extents by the margin their line weights may need (see
    // ExtentsStrokeMarginMillimeters). A sheet keeps its paper edge and the current view its window edge.
    private static CadRectD RangeClip(CadPrintRequest request, CadRectD bounds, CadPrintPlacement placement)
    {
        if (!request.IsModelSpace || !bounds.Equals(request.PaperBounds))
            return placement.Output;
        var margin = ExtentsStrokeMarginMillimeters * CadPrintPlacement.DipsPerMillimeter;
        var output = placement.Output;
        return CadRectD.FromLTRB(output.MinX - margin, output.MinY - margin, output.MaxX + margin, output.MaxY + margin);
    }

    private static Direct2DVectorPage Create(
        CadPrintRequest request, CadRectD bounds, CadPrintPlacement placement, CadRectD area, CadScreenRect clip, double dpi)
    {
        var viewport = new CadViewport();
        viewport.SetSize(area.Width, area.Height);
        viewport.SetView(
            placement.Scale,
            new CadPointD(
                placement.Output.MinX - area.MinX - bounds.MinX * placement.Scale,
                placement.Output.MinY - area.MinY + bounds.MaxY * placement.Scale));
        var options = new CadRenderOptions
        {
            ActiveLayoutId = request.IsModelSpace ? null : request.ActiveLayoutId,
            DrawGrid = false,
            DrawOrigin = false,
            DrawGripHandles = false,
            DrawLayoutGuides = false,
            KeepStrokeWidthScreenConstant = false,
            MinimumScreenStrokeWidth = 0,
            EnableGeometryRealizations = false,
            IsLevelOfDetailEnabled = false
        };
        // OLE objects are rasterized at the print resolution; hatch lines are kept down to one of its pixels apart.
        return new(request.Document, viewport, options, request.OleDrawCallback, clip, outputDpi: dpi);
    }

    // Whole DIPs covering a rectangle (the range keeps strokes on its edge), relative to an origin and clamped to
    // the target area so huge scaled coordinates cannot overflow 32-bit integers into a blank clip.
    private static CadScreenRect Outward(CadRectD bounds, double originX, double originY, double maxWidth, double maxHeight)
    {
        var limitX = Math.Clamp(Math.Ceiling(maxWidth), 0, int.MaxValue / 2);
        var limitY = Math.Clamp(Math.Ceiling(maxHeight), 0, int.MaxValue / 2);
        var left = (int)Math.Clamp(Math.Floor(bounds.MinX - originX), 0, limitX);
        var top = (int)Math.Clamp(Math.Floor(bounds.MinY - originY), 0, limitY);
        var right = (int)Math.Clamp(Math.Ceiling(bounds.MaxX - originX), left, limitX);
        var bottom = (int)Math.Clamp(Math.Ceiling(bounds.MaxY - originY), top, limitY);
        return new(left, top, right - left, bottom - top);
    }

    // Whole DIPs inside the printable area: nothing reaches where the printer cannot print. The far edges are rounded
    // down themselves (a rounded-up start plus a rounded-down width can still end past them).
    private static CadScreenRect Inward(CadRectD bounds)
    {
        const double max = int.MaxValue / 2;
        var left = (int)Math.Clamp(Math.Ceiling(bounds.MinX), 0, max);
        var top = (int)Math.Clamp(Math.Ceiling(bounds.MinY), 0, max);
        var right = (int)Math.Clamp(Math.Floor(bounds.MaxX), left, max);
        var bottom = (int)Math.Clamp(Math.Floor(bounds.MaxY), top, max);
        return new(left, top, right - left, bottom - top);
    }

    private static CadScreenRect Intersect(CadScreenRect first, CadScreenRect second)
    {
        var left = Math.Max(first.X, second.X);
        var top = Math.Max(first.Y, second.Y);
        var right = Math.Min(first.X + first.Width, second.X + second.Width);
        var bottom = Math.Min(first.Y + first.Height, second.Y + second.Height);
        return new(left, top, Math.Max(0, right - left), Math.Max(0, bottom - top));
    }
}
