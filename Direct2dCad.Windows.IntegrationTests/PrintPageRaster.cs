using Direct2dCad.Db.Cad;
using Direct2dCad.Db.Geometry;
using Direct2dCad.Rendering;
using Direct2dCad.Rendering.Direct2D.Hosting;

namespace Direct2dCad.Windows.IntegrationTests;

/// <summary>
/// The model as the printed page records it (Direct2DVectorPage: world-space strokes, hatches as lines, no geometry
/// realizations), seen through a screen viewport and drawn into pixels at one pixel per DIP on white paper.
/// </summary>
internal sealed class PrintPageRaster
{
    private readonly Direct2DRenderedFrame _frame;
    private readonly CadViewport _viewport;

    private PrintPageRaster(Direct2DRenderedFrame frame, CadViewport viewport) => (_frame, _viewport) = (frame, viewport);

    public static PrintPageRaster Render(CadDocument document, CadViewport viewport)
    {
        var options = new CadRenderOptions
        {
            DrawGrid = false,
            DrawOrigin = false,
            DrawGripHandles = false,
            DrawLayoutGuides = false,
            KeepStrokeWidthScreenConstant = false,
            MinimumScreenStrokeWidth = 0,
            EnableGeometryRealizations = false,
            IsLevelOfDetailEnabled = false
        };
        using var page = new Direct2DVectorPage(document, viewport, options);
        return new(page.Rasterize(1), viewport);
    }

    /// <summary>Whether anything but paper lies within <paramref name="radius"/> pixels of a world point.</summary>
    public bool HasInk(CadPointD world, int radius = 2)
    {
        var screen = _viewport.WorldToScreen(world);
        for (var y = Math.Max(0, (int)Math.Round(screen.Y) - radius); y <= Math.Min(_frame.PixelHeight - 1, (int)Math.Round(screen.Y) + radius); y++)
        for (var x = Math.Max(0, (int)Math.Round(screen.X) - radius); x <= Math.Min(_frame.PixelWidth - 1, (int)Math.Round(screen.X) + radius); x++)
        {
            var index = y * _frame.Stride + x * 4;
            if (_frame.Pixels[index] < 200 || _frame.Pixels[index + 1] < 200 || _frame.Pixels[index + 2] < 200)
                return true;
        }
        return false;
    }
}
