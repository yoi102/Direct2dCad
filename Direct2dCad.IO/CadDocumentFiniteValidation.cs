using Direct2dCad.IO.FileFormat.Common;
using Direct2dCad.IO.FileFormat.Sections;

namespace Direct2dCad.IO;

/// <summary>
/// Rejects NaN and infinite geometry. A corrupt file must not load it into bounds, indexes and rendering, and
/// saving runs the same rule so it never writes a file that this check would refuse to open.
/// </summary>
internal static class CadDocumentFiniteValidation
{
    internal static void Validate(object section, CancellationToken token)
    {
        switch (section)
        {
            case CadLinesSection s:
                foreach (var e in s.Lines) { token.ThrowIfCancellationRequested(); P(e.Start, "Line", e.Entity.Id, "start point"); P(e.End, "Line", e.Entity.Id, "end point"); }
                break;
            case CadCirclesSection s:
                foreach (var e in s.Circles) { P(e.Center, "Circle", e.Entity.Id, "center"); D(e.Radius, "Circle", e.Entity.Id, "radius"); }
                break;
            case CadArcsSection s:
                foreach (var e in s.Arcs)
                {
                    P(e.Center, "Arc", e.Entity.Id, "center"); D(e.Radius, "Arc", e.Entity.Id, "radius");
                    D(e.StartAngleRadians, "Arc", e.Entity.Id, "start angle"); D(e.SweepAngleRadians, "Arc", e.Entity.Id, "sweep angle");
                }
                break;
            case CadEllipsesSection s:
                foreach (var e in s.Ellipses)
                {
                    P(e.Center, "Ellipse", e.Entity.Id, "center"); D(e.RadiusX, "Ellipse", e.Entity.Id, "X radius");
                    D(e.RadiusY, "Ellipse", e.Entity.Id, "Y radius"); D(e.RotationRadians, "Ellipse", e.Entity.Id, "rotation");
                }
                foreach (var e in s.EllipseArcs ?? [])
                {
                    P(e.Center, "Elliptical arc", e.Entity.Id, "center"); D(e.RadiusX, "Elliptical arc", e.Entity.Id, "X radius");
                    D(e.RadiusY, "Elliptical arc", e.Entity.Id, "Y radius"); D(e.RotationRadians, "Elliptical arc", e.Entity.Id, "rotation");
                    D(e.StartAngleRadians, "Elliptical arc", e.Entity.Id, "start angle"); D(e.SweepAngleRadians, "Elliptical arc", e.Entity.Id, "sweep angle");
                }
                break;
            case CadRectanglesSection s:
                foreach (var e in s.Rectangles)
                {
                    Frame(e.Min, e.Max, "Rectangle", e.Entity.Id); D(e.CornerRadiusX, "Rectangle", e.Entity.Id, "X corner radius");
                    D(e.CornerRadiusY, "Rectangle", e.Entity.Id, "Y corner radius"); D(e.RotationRadians, "Rectangle", e.Entity.Id, "rotation");
                }
                break;
            case CadPolylinesSection s:
                foreach (var e in s.Polylines) { token.ThrowIfCancellationRequested(); Points(e.Points, "Polyline", e.Entity.Id, "point"); }
                break;
            case CadSplinesSection s:
                foreach (var e in s.Splines)
                {
                    token.ThrowIfCancellationRequested();
                    Points(e.FitPoints, "Spline", e.Entity.Id, "fit point");
                    if (e.Nurbs is not { } nurbs) continue;
                    Points(nurbs.ControlPoints, "Spline", e.Entity.Id, "control point");
                    Values(nurbs.Knots, "Spline", e.Entity.Id, "knot"); Values(nurbs.Weights, "Spline", e.Entity.Id, "weight");
                }
                break;
            case CadCompositePathsSection s:
                foreach (var e in s.CompositePaths)
                {
                    token.ThrowIfCancellationRequested();
                    P(e.StartPoint, "Composite path", e.Entity.Id, "start point");
                    for (var i = 0; i < e.Segments.Count; i++)
                    {
                        var segment = e.Segments[i];
                        if (!Finite(segment.Point) || !double.IsFinite(segment.SweepAngleRadians)) throw NonFinite("Composite path", e.Entity.Id, $"segment {i}");
                        foreach (var point in segment.FitPoints) if (!Finite(point)) throw NonFinite("Composite path", e.Entity.Id, $"segment {i} fit point");
                    }
                }
                break;
            case CadTextsSection s:
                foreach (var e in s.Texts)
                {
                    P(e.Position, "Text", e.Entity.Id, "position"); D(e.Height, "Text", e.Entity.Id, "height");
                    D(e.RotationRadians, "Text", e.Entity.Id, "rotation");
                }
                break;
            case CadShapeTextsSection s:
                foreach (var e in s.ShapeTexts)
                {
                    P(e.Position, "Shape text", e.Entity.Id, "position"); D(e.Height, "Shape text", e.Entity.Id, "height");
                    D(e.RotationRadians, "Shape text", e.Entity.Id, "rotation"); D(e.WidthFactor, "Shape text", e.Entity.Id, "width factor");
                    D(e.CharacterSpacingFactor, "Shape text", e.Entity.Id, "character spacing"); D(e.ObliqueAngleRadians, "Shape text", e.Entity.Id, "oblique angle");
                }
                break;
            case CadImagesSection s:
                foreach (var e in s.Images)
                {
                    Frame(e.Min, e.Max, "Image", e.Entity.Id); D(e.Opacity, "Image", e.Entity.Id, "opacity");
                    D(e.RotationRadians, "Image", e.Entity.Id, "rotation");
                }
                break;
            case CadOleObjectsSection s:
                foreach (var e in s.OleObjects) { Frame(e.Min, e.Max, "OLE object", e.Entity.Id); D(e.Opacity, "OLE object", e.Entity.Id, "opacity"); }
                break;
            case CadBlockReferencesSection s:
                foreach (var e in s.BlockReferences)
                {
                    P(e.Position, "Block reference", e.Entity.Id, "position"); D(e.RotationRadians, "Block reference", e.Entity.Id, "rotation");
                    D(e.ScaleX, "Block reference", e.Entity.Id, "X scale"); D(e.ScaleY, "Block reference", e.Entity.Id, "Y scale");
                }
                break;
            case CadRegionsSection s:
                foreach (var e in s.Regions)
                {
                    token.ThrowIfCancellationRequested();
                    foreach (var contour in e.Contours) foreach (var p in contour)
                        if (!(Finite(p.Start) && Finite(p.End) && Finite(p.Center) && double.IsFinite(p.Radius) && double.IsFinite(p.StartAngle) &&
                              double.IsFinite(p.Sweep) && double.IsFinite(p.EllipseRadiusY) && double.IsFinite(p.EllipseRotation)))
                            throw NonFinite("Region", e.Entity.Id, "boundary edge");
                }
                break;
        }
    }

    private static bool Finite(CadPointData p) => double.IsFinite(p.X) && double.IsFinite(p.Y);

    private static void P(CadPointData point, string entity, long id, string field)
    {
        if (!Finite(point)) throw NonFinite(entity, id, field);
    }

    private static void D(double value, string entity, long id, string field)
    {
        if (!double.IsFinite(value)) throw NonFinite(entity, id, field);
    }

    private static void Frame(CadPointData min, CadPointData max, string entity, long id)
    {
        if (!Finite(min) || !Finite(max)) throw NonFinite(entity, id, "frame");
    }

    private static void Points(List<CadPointData> points, string entity, long id, string field)
    {
        for (var i = 0; i < points.Count; i++)
            if (!Finite(points[i])) throw NonFinite(entity, id, $"{field} {i}");
    }

    private static void Values(List<double> values, string entity, long id, string field)
    {
        for (var i = 0; i < values.Count; i++)
            if (!double.IsFinite(values[i])) throw NonFinite(entity, id, $"{field} {i}");
    }

    private static InvalidDataException NonFinite(string entity, long id, string field) =>
        new($"{entity} {id} has a non-finite {field} (NaN or infinity).");
}
