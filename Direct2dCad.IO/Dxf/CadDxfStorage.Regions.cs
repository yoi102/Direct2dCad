using System.Text;
using Direct2dCad.Db.Cad;
using Direct2dCad.Db.Data.Entities;
using Direct2dCad.Db.Data.Styles.FillStyles;
using Direct2dCad.Db.Geometry;

namespace Direct2dCad.IO.Dxf;

public sealed partial class CadDxfStorage
{
    /// <summary>
    /// A region fill as HATCH holds it: SOLID without lines, or pattern lines as drawn, already multiplied by the scale,
    /// turned by the angle, laid through the hatch origin and in drawing units, next to that scale and angle.
    /// </summary>
    private sealed record DxfHatchFill(CadColor Color, string Name, double Scale, double AngleDegrees, IReadOnlyList<DxfHatchLine> Lines)
    {
        public bool IsSolid => Lines.Count == 0;
    }
    private sealed record DxfHatchLine(double AngleDegrees, CadPointD Base, CadVectorD Offset, IReadOnlyList<double> Dashes);

    /// <summary>The fill of <paramref name="region"/> in drawing units (<paramref name="factor"/> per millimetre), unless DXF cannot hold it.</summary>
    private static bool TryRegionFill(CadDocument document, CadRegion region, double factor, out DxfHatchFill fill)
    {
        fill = null!;
        if (region.FillStyleId is not { } id || !document.TryGetStyle(id, out var style))
            return false;
        if (style is CadGradientFillStyle { IsSolid: true } solid)
        {
            fill = new(solid.Stops[0].Color, "SOLID", 1, 0, []);
            return true;
        }
        if (style is not CadHatchFillStyle hatch || !document.TryGetHatchPattern(hatch.PatternId, out var pattern) || pattern is not { Lines.Count: > 0 })
            return false;
        // The renderer applies the style's scale and angle (radians) to the pattern's lines and lays them from the top left
        // of the bounds plus HatchOrigin (Direct2DHatchRenderer); HATCH stores the lines with all of that applied.
        var origin = new CadPointD(region.Bounds.MinX + hatch.HatchOrigin.X, region.Bounds.MaxY + hatch.HatchOrigin.Y);
        var cos = Math.Cos(hatch.HatchAngle);
        var sin = Math.Sin(hatch.HatchAngle);
        var scale = hatch.HatchScale * factor;
        CadVectorD Place(CadVectorD v) => new((v.X * cos - v.Y * sin) * scale, (v.X * sin + v.Y * cos) * scale);
        // Degrees from radians carry noise (30 becomes 29.999999999999996) that would otherwise be written as is.
        static double Degrees(double value) => Math.Round(value, 9);
        var angle = hatch.HatchAngle * 180 / Math.PI;
        fill = new(
            hatch.ForegroundColor,
            PatternName(pattern.Name),
            hatch.HatchScale,
            Degrees(angle),
            pattern.Lines.Select(line => new DxfHatchLine(
                Degrees(line.Angle + angle),
                new CadPointD(origin.X * factor, origin.Y * factor) + Place(line.Origin - CadPointD.Origin),
                Place(line.Offset),
                line.DashPattern.Select(dash => dash * scale).ToArray())).ToArray());
        return true;
    }

    /// <summary>
    /// The pattern name written to HATCH. Imported patterns get their name back without the "DXF-" the import put in
    /// front; characters AutoCAD does not take in a pattern name become underscores, and SOLID, which means a solid fill, is
    /// avoided.
    /// </summary>
    private static string PatternName(string name)
    {
        if (name.StartsWith("DXF-", StringComparison.OrdinalIgnoreCase) && name.Length > 4)
            name = name[4..];
        var builder = new StringBuilder(name.Length);
        foreach (var c in name.Trim())
            builder.Append(char.IsLetterOrDigit(c) || c is '_' or '-' or '$' ? c : '_');
        var clean = builder.Length == 0 ? "PATTERN" : builder.ToString();
        return Encode(clean.Equals("SOLID", StringComparison.OrdinalIgnoreCase) ? clean + "_" : clean);
    }

    /// <summary>The HATCH groups between the common entity groups and the boundary count.</summary>
    private static void WriteHatchStart(DxfHatchFill fill, Action<int, object> pair)
    {
        pair(10, 0d);
        pair(20, 0d);
        pair(30, 0d);
        pair(210, 0d);
        pair(220, 0d);
        pair(230, 1d);
        pair(2, fill.Name);
        pair(70, fill.IsSolid ? 1 : 0);
        pair(71, 0);
    }

    /// <summary>
    /// The HATCH groups after the boundary loops. Style 0 evaluates the loops by even-odd nesting. A pattern is written as
    /// custom (76 = 2): its lines are this drawing's, which may differ from a predefined pattern of the same name.
    /// </summary>
    private static void WriteHatchEnd(DxfHatchFill fill, Action<int, object> pair)
    {
        pair(75, 0);
        pair(76, fill.IsSolid ? 1 : 2);
        if (!fill.IsSolid)
        {
            pair(52, fill.AngleDegrees);
            pair(41, fill.Scale);
            pair(77, 0);
            pair(78, fill.Lines.Count);
            foreach (var line in fill.Lines)
            {
                pair(53, line.AngleDegrees);
                pair(43, line.Base.X);
                pair(44, line.Base.Y);
                pair(45, line.Offset.X);
                pair(46, line.Offset.Y);
                pair(79, line.Dashes.Count);
                foreach (var dash in line.Dashes)
                    pair(49, dash);
            }
        }
        pair(98, 0);
    }

    private static IReadOnlyList<(CadPointD Point, double Bulge)> RegionVertices(CadRegionContour contour, CancellationToken token)
    {
        var vertices = new List<(CadPointD, double)>(contour.Edges.Count);
        foreach (var edge in contour.Edges)
        {
            token.ThrowIfCancellationRequested();
            if (edge.IsEllipse)
                throw new InvalidOperationException("An ellipse boundary cannot be encoded as a polyline bulge.");
            if (edge.IsLine)
                vertices.Add((edge.Start, 0));
            else
            {
                // A full circle has coincident endpoints and tan(2*pi/4) is unbounded.
                // Splitting at <= pi preserves exact arcs, orientation and finite bulges.
                var count = (int)Math.Ceiling(Math.Abs(edge.Sweep) / Math.PI);
                var bulge = Math.Tan(edge.Sweep / count / 4);
                for (var i = 0; i < count; i++)
                    vertices.Add((i == 0 ? edge.Start : edge.At((double)i / count), bulge));
            }
        }
        return vertices;
    }

    private static (CadVectorD Major, double Ratio, double Start, double Sweep) EllipseParameters(CadPlanarPrimitive edge)
    {
        // DXF requires the first axis to be the major axis. Swapping axes rotates
        // the frame by pi/2 and subtracts pi/2 from the parameter, preserving points.
        var swap = edge.RadiusY > edge.RadiusX;
        var radius = swap ? edge.RadiusY : edge.RadiusX;
        var rotation = edge.Rotation + (swap ? Math.PI / 2 : 0);
        return (new CadVectorD(radius * Math.Cos(rotation), radius * Math.Sin(rotation)),
            Math.Min(edge.RadiusX, edge.RadiusY) / radius,
            edge.StartAngle - (swap ? Math.PI / 2 : 0), edge.Sweep);
    }

    /// <summary>Writes the AcDbEllipse geometry groups; ELLIPSE parameters always run counter-clockwise.</summary>
    private static void WriteEllipseCurve(CadPlanarPrimitive edge, double factor, Action<int, object> pair)
    {
        var e = EllipseParameters(edge);
        var start = CadPlanarPrimitive.PositiveAngle(e.Sweep < 0 ? e.Start + e.Sweep : e.Start);
        pair(10, edge.Center.X * factor);
        pair(20, edge.Center.Y * factor);
        pair(30, 0d);
        pair(11, e.Major.X * factor);
        pair(21, e.Major.Y * factor);
        pair(31, 0d);
        pair(210, 0d);
        pair(220, 0d);
        pair(230, 1d);
        pair(40, e.Ratio);
        pair(41, start);
        pair(42, start + Math.Abs(e.Sweep));
    }

    private static void WriteEllipticalRegion(CadRegion region, double factor,
        DxfHatchFill? fill, Action<int, object> pair, Action<CadEntity, string, CadColor?> common,
        CancellationToken token)
    {
        void Point(CadPointD point, int code = 10)
        {
            pair(code, point.X * factor);
            pair(code + 10, point.Y * factor);
        }
        void Ellipse(CadPlanarPrimitive edge, bool hatch)
        {
            if (!hatch)
            {
                WriteEllipseCurve(edge, factor, pair);
                return;
            }
            var e = EllipseParameters(edge);
            var start = CadPlanarPrimitive.PositiveAngle(e.Sweep < 0 ? e.Start + e.Sweep : e.Start);
            var end = start + Math.Abs(e.Sweep);
            Point(edge.Center);
            Point(new(e.Major.X, e.Major.Y), 11);
            pair(40, e.Ratio);
            // Unlike ELLIPSE (parameters), HATCH ellipse edges use polar angles
            // in the local major-axis frame. Clockwise DXF angles are complementary.
            var a = CadPlanarPrimitive.PositiveAngle(Math.Atan2(e.Ratio * Math.Sin(start), Math.Cos(start)));
            var b = Math.Abs(e.Sweep) >= Math.PI * 2 - 1e-10 ? a + Math.PI * 2
                : a + CadPlanarPrimitive.PositiveAngle(Math.Atan2(e.Ratio * Math.Sin(end), Math.Cos(end)) - a);
            HatchAngles(a, b, edge.Sweep > 0);
        }
        void HatchAngles(double start, double end, bool counterclockwise)
        {
            var a = start * 180 / Math.PI;
            var b = end * 180 / Math.PI;
            pair(50, counterclockwise ? a : 360 - b);
            pair(51, counterclockwise ? b : 360 - a);
            pair(73, counterclockwise ? 1 : 0);
        }
        if (fill is not null)
        {
            common(region, "HATCH", fill.Color);
            WriteHatchStart(fill, pair);
            pair(91, region.Contours.Count);
            foreach (var contour in region.Contours)
            {
                token.ThrowIfCancellationRequested();
                // Polar-angle conversion normalizes a full ellipse's two endpoints
                // to the same parameter in DXF readers. Two exact half-ellipse edges
                // retain the original seam and direction without that ambiguity.
                var edgeCount = contour.Edges.Sum(edge => edge.IsEllipse && Math.Abs(edge.Sweep) >= Math.PI * 2 - 1e-10 ? 2 : 1);
                pair(92, 0);
                pair(93, edgeCount);
                foreach (var edge in contour.Edges)
                {
                    token.ThrowIfCancellationRequested();
                    if (edge.IsLine)
                    {
                        pair(72, 1);
                        Point(edge.Start);
                        Point(edge.End, 11);
                    }
                    else if (edge.IsEllipse)
                    {
                        if (Math.Abs(edge.Sweep) >= Math.PI * 2 - 1e-10)
                        {
                            pair(72, 3);
                            Ellipse(edge.Slice(0, .5), true);
                            pair(72, 3);
                            Ellipse(edge.Slice(.5, 1), true);
                        }
                        else
                        {
                            pair(72, 3);
                            Ellipse(edge, true);
                        }
                    }
                    else
                    {
                        pair(72, 2);
                        Point(edge.Center);
                        pair(40, edge.Radius * factor);
                        var start = CadPlanarPrimitive.PositiveAngle(edge.Sweep < 0 ? edge.StartAngle + edge.Sweep : edge.StartAngle);
                        HatchAngles(start, start + Math.Abs(edge.Sweep), edge.Sweep > 0);
                    }
                }
                pair(97, 0);
            }
            WriteHatchEnd(fill, pair);
        }
        foreach (var edge in region.Contours.SelectMany(c => c.Edges))
        {
            token.ThrowIfCancellationRequested();
            if (edge.IsLine)
            {
                common(region, "LINE", null);
                Point(edge.Start);
                Point(edge.End, 11);
            }
            else if (edge.IsEllipse)
            {
                common(region, "ELLIPSE", null);
                Ellipse(edge, false);
            }
            else
            {
                var full = Math.Abs(edge.Sweep) >= Math.PI * 2 - 1e-10;
                common(region, full ? "CIRCLE" : "ARC", null);
                Point(edge.Center);
                pair(40, edge.Radius * factor);
                if (full)
                    continue;
                var start = edge.Sweep < 0 ? edge.StartAngle + edge.Sweep : edge.StartAngle;
                pair(100, "AcDbArc");
                pair(50, CadPlanarPrimitive.PositiveAngle(start) * 180 / Math.PI);
                pair(51, CadPlanarPrimitive.PositiveAngle(start + Math.Abs(edge.Sweep)) * 180 / Math.PI);
            }
        }
    }
}
