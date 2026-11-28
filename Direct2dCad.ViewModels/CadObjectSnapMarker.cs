using Direct2dCad.Db.Cad;
using Direct2dCad.Db.Cad.Settings;
using Direct2dCad.Db.Geometry;
using Direct2dCad.Rendering.Transient;

namespace Direct2dCad.ViewModels;

/// <summary>
/// The marker drawn on an object snap point, 12 screen pixels across: a circle on a centre, a triangle on a
/// midpoint, a square on an endpoint and a cross on any other snap.
/// </summary>
internal static class CadObjectSnapMarker
{
    public const double HalfSizePixels = 6;

    public static void Add(List<CadTransientItem> items, CadPointD point, CadObjectSnapModes kind, double zoom, CadColor color)
    {
        var half = HalfSizePixels / Math.Max(zoom, 1e-9);
        var style = CadTransientStyle.Construction with { StrokeColor = color, LinePattern = CadTransientLinePattern.Solid };
        if (kind == CadObjectSnapModes.Center)
        {
            items.Add(new CadTransientCircle(point, half, style));
        }
        else if (kind == CadObjectSnapModes.Midpoint)
        {
            items.Add(new CadTransientPolyline(
                [new(point.X - half, point.Y - half), new(point.X + half, point.Y - half), new(point.X, point.Y + half)],
                true, style));
        }
        else if (kind == CadObjectSnapModes.Endpoint)
        {
            items.Add(new CadTransientRectangle(CadRectD.FromCenter(point, half * 2, half * 2), style));
        }
        else
        {
            items.Add(new CadTransientLine(new(point.X - half, point.Y - half), new(point.X + half, point.Y + half), style));
            items.Add(new CadTransientLine(new(point.X - half, point.Y + half), new(point.X + half, point.Y - half), style));
        }
    }
}
