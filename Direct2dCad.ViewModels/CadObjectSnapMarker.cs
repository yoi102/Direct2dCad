using Direct2dCad.Db.Cad;
using Direct2dCad.Db.Cad.Settings;
using Direct2dCad.Db.Geometry;
using Direct2dCad.Rendering.Transient;

namespace Direct2dCad.ViewModels;

/// <summary>
/// The marker drawn on an object snap point, 12 screen pixels across, using standard CAD glyphs:
/// square (Endpoint), triangle (Midpoint), circle (Center), cross (Intersection), diamond (Quadrant),
/// right angle (Perpendicular), circle with tangent bar (Tangent), and hourglass (Nearest).
/// </summary>
internal static class CadObjectSnapMarker
{
    public const double HalfSizePixels = 6;

    public static void Add(List<CadTransientItem> items, CadPointD point, CadObjectSnapModes kind, double zoom, CadColor color)
    {
        var half = HalfSizePixels / Math.Max(zoom, 1e-9);
        var style = CadTransientStyle.Construction with { StrokeColor = color, LinePattern = CadTransientLinePattern.Solid };
        switch (kind)
        {
            case CadObjectSnapModes.Center:
                items.Add(new CadTransientCircle(point, half, style));
                break;
            case CadObjectSnapModes.Midpoint:
                items.Add(new CadTransientPolyline(
                    [new(point.X - half, point.Y - half), new(point.X + half, point.Y - half), new(point.X, point.Y + half)],
                    true, style));
                break;
            case CadObjectSnapModes.Endpoint:
                items.Add(new CadTransientRectangle(CadRectD.FromCenter(point, half * 2, half * 2), style));
                break;
            case CadObjectSnapModes.Quadrant:
                items.Add(new CadTransientPolyline(
                    [new(point.X, point.Y + half), new(point.X + half, point.Y), new(point.X, point.Y - half), new(point.X - half, point.Y)],
                    true, style));
                break;
            case CadObjectSnapModes.Perpendicular:
                items.Add(new CadTransientPolyline(
                    [new(point.X - half, point.Y + half), new(point.X - half, point.Y - half), new(point.X + half, point.Y - half)],
                    false, style));
                items.Add(new CadTransientPolyline(
                    [new(point.X - half, point.Y), new(point.X, point.Y), new(point.X, point.Y - half)],
                    false, style));
                break;
            case CadObjectSnapModes.Tangent:
                var tangentRadius = half * 0.75;
                items.Add(new CadTransientCircle(point, tangentRadius, style));
                items.Add(new CadTransientLine(new(point.X - half, point.Y + tangentRadius), new(point.X + half, point.Y + tangentRadius), style));
                break;
            case CadObjectSnapModes.Nearest:
                items.Add(new CadTransientPolyline(
                    [new(point.X - half, point.Y + half), new(point.X + half, point.Y + half), new(point.X - half, point.Y - half), new(point.X + half, point.Y - half)],
                    true, style));
                break;
            default:
                items.Add(new CadTransientLine(new(point.X - half, point.Y - half), new(point.X + half, point.Y + half), style));
                items.Add(new CadTransientLine(new(point.X - half, point.Y + half), new(point.X + half, point.Y - half), style));
                break;
        }
    }
}
