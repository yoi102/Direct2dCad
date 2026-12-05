using Direct2dCad.Db.Geometry;

namespace Direct2dCad.Rendering;

public sealed class CadViewport
{
    public const double DefaultZoom = 1;
    private const double MinZoom = 1e-6;
    private const double MaxZoom = 1e6;

    public double Zoom { get; private set; } = DefaultZoom;

    public CadPointD Offset { get; private set; } = CadPointD.Origin;

    public double ViewWidth { get; private set; }

    public double ViewHeight { get; private set; }

    public CadRectD VisibleWorldBounds { get; private set; }

    public void SetSize(double width, double height)
    {
        var checkedWidth = GuardNonNegative(width, nameof(width));
        var checkedHeight = GuardNonNegative(height, nameof(height));
        var bounds = ComputeVisibleWorldBounds(Zoom, Offset, checkedWidth, checkedHeight);
        ViewWidth = checkedWidth;
        ViewHeight = checkedHeight;
        VisibleWorldBounds = bounds;
    }

    public void SetView(double zoom, CadPointD offset)
    {
        var checkedZoom = GuardZoom(zoom);
        var checkedOffset = GuardFinitePoint(offset, nameof(offset));
        var bounds = ComputeVisibleWorldBounds(checkedZoom, checkedOffset, ViewWidth, ViewHeight);
        Zoom = checkedZoom;
        Offset = checkedOffset;
        VisibleWorldBounds = bounds;
    }

    public void PanScreen(CadVectorD screenDelta)
    {
        var nextOffset = GuardFinitePoint(Offset + screenDelta, nameof(screenDelta));
        var bounds = ComputeVisibleWorldBounds(Zoom, nextOffset, ViewWidth, ViewHeight);
        Offset = nextOffset;
        VisibleWorldBounds = bounds;
    }

    public void PanWorld(CadVectorD worldDelta)
    {
        var nextOffset = GuardFinitePoint(
            Offset + new CadVectorD(worldDelta.X * Zoom, -worldDelta.Y * Zoom),
            nameof(worldDelta));
        var bounds = ComputeVisibleWorldBounds(Zoom, nextOffset, ViewWidth, ViewHeight);
        Offset = nextOffset;
        VisibleWorldBounds = bounds;
    }

    public void ZoomAt(CadPointD screenAnchor, double factor)
    {
        if (factor <= 0 || double.IsNaN(factor) || double.IsInfinity(factor))
            throw new ArgumentOutOfRangeException(nameof(factor));
        GuardFinitePoint(screenAnchor, nameof(screenAnchor));

        var worldAnchor = ScreenToWorld(screenAnchor);
        var nextZoom = GuardZoom(Zoom * factor);
        var nextOffset = GuardFinitePoint(
            new CadPointD(
                screenAnchor.X - worldAnchor.X * nextZoom,
                screenAnchor.Y + worldAnchor.Y * nextZoom),
            nameof(factor));
        var bounds = ComputeVisibleWorldBounds(nextZoom, nextOffset, ViewWidth, ViewHeight);
        Zoom = nextZoom;
        Offset = nextOffset;
        VisibleWorldBounds = bounds;
    }

    public CadPointD ScreenToWorld(CadPointD screen)
    {
        return new CadPointD(
            (screen.X - Offset.X) / Zoom,
            (Offset.Y - screen.Y) / Zoom);
    }

    public CadPointD WorldToScreen(CadPointD world)
    {
        return new CadPointD(
            world.X * Zoom + Offset.X,
            Offset.Y - world.Y * Zoom);
    }

    private static CadRectD ComputeVisibleWorldBounds(double zoom, CadPointD offset, double viewWidth, double viewHeight)
    {
        var topLeft = new CadPointD((0.0 - offset.X) / zoom, (offset.Y - 0.0) / zoom);
        var bottomRight = new CadPointD((viewWidth - offset.X) / zoom, (offset.Y - viewHeight) / zoom);
        if (!double.IsFinite(topLeft.X) || !double.IsFinite(topLeft.Y) ||
            !double.IsFinite(bottomRight.X) || !double.IsFinite(bottomRight.Y))
        {
            throw new ArgumentOutOfRangeException(nameof(offset), "Viewport transform exceeds finite world coordinates.");
        }

        return CadRectD.Empty
            .ExpandToInclude(topLeft)
            .ExpandToInclude(bottomRight);
    }

    private static CadPointD GuardFinitePoint(CadPointD point, string paramName)
    {
        if (!double.IsFinite(point.X) || !double.IsFinite(point.Y))
            throw new ArgumentOutOfRangeException(paramName);

        return point;
    }

    private static double GuardZoom(double zoom)
    {
        if (zoom <= 0 || double.IsNaN(zoom) || double.IsInfinity(zoom))
            throw new ArgumentOutOfRangeException(nameof(zoom));

        return Math.Clamp(zoom, MinZoom, MaxZoom);
    }

    private static double GuardNonNegative(double value, string paramName)
    {
        if (value < 0 || double.IsNaN(value) || double.IsInfinity(value))
            throw new ArgumentOutOfRangeException(paramName);

        return value;
    }
}
