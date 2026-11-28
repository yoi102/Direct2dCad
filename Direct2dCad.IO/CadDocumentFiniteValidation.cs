using Direct2dCad.IO.FileFormat.Common;
using Direct2dCad.IO.FileFormat.Entities;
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
                foreach (var e in NonNull(s.Lines, "Line"))
                {
                    token.ThrowIfCancellationRequested();
                    var id = EntityId(e, e?.Entity, "Line");
                    P(e!.Start, "Line", id, "start point");
                    P(e.End, "Line", id, "end point");
                }
                break;
            case CadCirclesSection s:
                foreach (var e in NonNull(s.Circles, "Circle"))
                {
                    var id = EntityId(e, e?.Entity, "Circle");
                    P(e!.Center, "Circle", id, "center");
                    D(e.Radius, "Circle", id, "radius");
                }
                break;
            case CadArcsSection s:
                foreach (var e in NonNull(s.Arcs, "Arc"))
                {
                    var id = EntityId(e, e?.Entity, "Arc");
                    P(e!.Center, "Arc", id, "center");
                    D(e.Radius, "Arc", id, "radius");
                    D(e.StartAngleRadians, "Arc", id, "start angle");
                    D(e.SweepAngleRadians, "Arc", id, "sweep angle");
                }
                break;
            case CadEllipsesSection s:
                foreach (var e in NonNull(s.Ellipses, "Ellipse"))
                {
                    var id = EntityId(e, e?.Entity, "Ellipse");
                    P(e!.Center, "Ellipse", id, "center");
                    D(e.RadiusX, "Ellipse", id, "X radius");
                    D(e.RadiusY, "Ellipse", id, "Y radius");
                    D(e.RotationRadians, "Ellipse", id, "rotation");
                }
                foreach (var e in s.EllipseArcs ?? [])
                {
                    var id = EntityId(e, e?.Entity, "Elliptical arc");
                    P(e!.Center, "Elliptical arc", id, "center");
                    D(e.RadiusX, "Elliptical arc", id, "X radius");
                    D(e.RadiusY, "Elliptical arc", id, "Y radius");
                    D(e.RotationRadians, "Elliptical arc", id, "rotation");
                    D(e.StartAngleRadians, "Elliptical arc", id, "start angle");
                    D(e.SweepAngleRadians, "Elliptical arc", id, "sweep angle");
                }
                break;
            case CadRectanglesSection s:
                foreach (var e in NonNull(s.Rectangles, "Rectangle"))
                {
                    var id = EntityId(e, e?.Entity, "Rectangle");
                    Frame(e!.Min, e.Max, "Rectangle", id);
                    D(e.CornerRadiusX, "Rectangle", id, "X corner radius");
                    D(e.CornerRadiusY, "Rectangle", id, "Y corner radius");
                    D(e.RotationRadians, "Rectangle", id, "rotation");
                }
                break;
            case CadPolylinesSection s:
                foreach (var e in NonNull(s.Polylines, "Polyline"))
                {
                    token.ThrowIfCancellationRequested();
                    var id = EntityId(e, e?.Entity, "Polyline");
                    Points(NonNull(e!.Points, "Polyline points"), "Polyline", id, "point");
                }
                break;
            case CadSplinesSection s:
                foreach (var e in NonNull(s.Splines, "Spline"))
                {
                    token.ThrowIfCancellationRequested();
                    var id = EntityId(e, e?.Entity, "Spline");
                    Points(NonNull(e!.FitPoints, "Spline fit points"), "Spline", id, "fit point");
                    if (e.Nurbs is not { } nurbs)
                        continue;
                    Points(NonNull(nurbs.ControlPoints, "Spline control points"), "Spline", id, "control point");
                    Values(NonNull(nurbs.Knots, "Spline knots"), "Spline", id, "knot");
                    Values(NonNull(nurbs.Weights, "Spline weights"), "Spline", id, "weight");
                }
                break;
            case CadCompositePathsSection s:
                foreach (var e in NonNull(s.CompositePaths, "Composite path"))
                {
                    token.ThrowIfCancellationRequested();
                    var id = EntityId(e, e?.Entity, "Composite path");
                    P(e!.StartPoint, "Composite path", id, "start point");
                    var segments = NonNull(e.Segments, "Composite path segments");
                    for (var i = 0; i < segments.Count; i++)
                    {
                        var segment = segments[i] ?? throw MissingData("Composite path segment");
                        if (!Finite(segment.Point) || !double.IsFinite(segment.SweepAngleRadians))
                            throw NonFinite("Composite path", id, $"segment {i}");
                        foreach (var point in NonNull(segment.FitPoints, "Composite path segment fit points"))
                        {
                            if (!Finite(point))
                                throw NonFinite("Composite path", id, $"segment {i} fit point");
                        }
                    }
                }
                break;
            case CadTextsSection s:
                foreach (var e in NonNull(s.Texts, "Text"))
                {
                    var id = EntityId(e, e?.Entity, "Text");
                    P(e!.Position, "Text", id, "position");
                    D(e.Height, "Text", id, "height");
                    D(e.RotationRadians, "Text", id, "rotation");
                    if (e.InvertedMarginFactor is { } margin)
                        D(margin, "Text", id, "inverted margin factor");
                    if (e.LocalBoundsMin is { } localMin)
                        P(localMin, "Text", id, "local bounds min");
                    if (e.LocalBoundsMax is { } localMax)
                        P(localMax, "Text", id, "local bounds max");
                }
                break;
            case CadShapeTextsSection s:
                foreach (var e in NonNull(s.ShapeTexts, "Shape text"))
                {
                    var id = EntityId(e, e?.Entity, "Shape text");
                    P(e!.Position, "Shape text", id, "position");
                    D(e.Height, "Shape text", id, "height");
                    D(e.RotationRadians, "Shape text", id, "rotation");
                    D(e.WidthFactor, "Shape text", id, "width factor");
                    D(e.CharacterSpacingFactor, "Shape text", id, "character spacing");
                    D(e.ObliqueAngleRadians, "Shape text", id, "oblique angle");
                    if (e.InvertedMarginFactor is { } margin)
                        D(margin, "Shape text", id, "inverted margin factor");
                }
                break;
            case CadImagesSection s:
                foreach (var e in NonNull(s.Images, "Image"))
                {
                    var id = EntityId(e, e?.Entity, "Image");
                    Frame(e!.Min, e.Max, "Image", id);
                    D(e.Opacity, "Image", id, "opacity");
                    D(e.RotationRadians, "Image", id, "rotation");
                }
                break;
            case CadOleObjectsSection s:
                foreach (var e in NonNull(s.OleObjects, "OLE object"))
                {
                    var id = EntityId(e, e?.Entity, "OLE object");
                    Frame(e!.Min, e.Max, "OLE object", id);
                    D(e.Opacity, "OLE object", id, "opacity");
                }
                break;
            case CadBlockReferencesSection s:
                foreach (var e in NonNull(s.BlockReferences, "Block reference"))
                {
                    var id = EntityId(e, e?.Entity, "Block reference");
                    P(e!.Position, "Block reference", id, "position");
                    D(e.RotationRadians, "Block reference", id, "rotation");
                    D(e.ScaleX, "Block reference", id, "X scale");
                    D(e.ScaleY, "Block reference", id, "Y scale");
                }
                break;
            case CadRegionsSection s:
                foreach (var e in NonNull(s.Regions, "Region"))
                {
                    token.ThrowIfCancellationRequested();
                    var id = EntityId(e, e?.Entity, "Region");
                    foreach (var contour in NonNull(e!.Contours, "Region contours"))
                    {
                        foreach (var p in NonNull(contour, "Region contour"))
                        {
                            if (p is null)
                                throw MissingData("Region edge");
                            if (!(Finite(p.Start) && Finite(p.End) && Finite(p.Center) && double.IsFinite(p.Radius) && double.IsFinite(p.StartAngle) &&
                              double.IsFinite(p.Sweep) && double.IsFinite(p.EllipseRadiusY) && double.IsFinite(p.EllipseRotation)))
                                throw NonFinite("Region", id, "boundary edge");
                        }
                    }
                }
                break;
            case CadDimensionsSection s:
                foreach (var e in NonNull(s.Dimensions, "Dimension"))
                {
                    token.ThrowIfCancellationRequested();
                    _ = EntityId(e, e?.Entity, "Dimension");
                    if (e!.DefinitionJson is null)
                        throw MissingData("Dimension definition");
                }
                break;
        }
    }

    private static List<T> NonNull<T>(List<T>? items, string what) =>
        items ?? throw MissingData(what);

    private static long EntityId(object? entry, CadEntityData? entity, string kind)
    {
        if (entry is null || entity is null)
            throw MissingData(kind);
        return entity.Id;
    }

    private static InvalidDataException MissingData(string what) =>
        new($"The drawing contains incomplete {what} data.");

    private static bool Finite(CadPointData p) => double.IsFinite(p.X) && double.IsFinite(p.Y);

    private static void P(CadPointData point, string entity, long id, string field)
    {
        if (!Finite(point))
            throw NonFinite(entity, id, field);
    }

    private static void D(double value, string entity, long id, string field)
    {
        if (!double.IsFinite(value))
            throw NonFinite(entity, id, field);
    }

    private static void Frame(CadPointData min, CadPointData max, string entity, long id)
    {
        if (!Finite(min) || !Finite(max))
            throw NonFinite(entity, id, "frame");
    }

    private static void Points(List<CadPointData> points, string entity, long id, string field)
    {
        for (var i = 0; i < points.Count; i++)
        {
            if (!Finite(points[i]))
                throw NonFinite(entity, id, $"{field} {i}");
        }
    }

    private static void Values(List<double> values, string entity, long id, string field)
    {
        for (var i = 0; i < values.Count; i++)
        {
            if (!double.IsFinite(values[i]))
                throw NonFinite(entity, id, $"{field} {i}");
        }
    }

    private static InvalidDataException NonFinite(string entity, long id, string field) =>
        new($"{entity} {id} has a non-finite {field} (NaN or infinity).");
}
