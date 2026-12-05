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
    /// turned by the angle, laid through the hatch origin and in drawing units, next to that scale and angle. A gradient
    /// is a SOLID hatch with its gradient groups.
    /// </summary>
    private sealed record DxfHatchFill(CadColor Color, string Name, double Scale, double AngleDegrees, IReadOnlyList<DxfHatchLine> Lines,
        DxfGradient? Gradient = null)
    {
        public bool IsSolid => Lines.Count == 0;
    }
    private sealed record DxfHatchLine(double AngleDegrees, CadPointD Base, CadVectorD Offset, IReadOnlyList<double> Dashes);

    /// <summary>
    /// The gradient groups of HATCH: the gradient name (470), its angle in radians (460), the shift (461; 0 is AutoCAD's
    /// "Centered", 1 its shifted definition) and its two colours (421), with the HATCH's 440 as their opacity.
    /// </summary>
    private sealed record DxfGradient(string Name, double Angle, double Shift, CadColor Color1, CadColor Color2);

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
        if (style is CadGradientFillStyle { Stops.Count: > 0 } gradient)
        {
            fill = GradientFill(gradient, CadGradientFillLayout.GetFrameBounds(region));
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
        static double Degrees(double value)
        {
            var normalized = Math.Round(value % 360.0, 9);
            if (normalized < 0)
                normalized += 360.0;
            return normalized >= 360.0 || normalized == 0 ? 0.0 : normalized;
        }
        var angle = Degrees(hatch.HatchAngle * 180 / Math.PI);
        fill = new(
            hatch.ForegroundColor,
            PatternName(pattern.Name),
            hatch.HatchScale,
            angle,
            pattern.Lines.Select(line => new DxfHatchLine(
                // From the hatch angle as written, so that a reader taking 53 - 52 gets the pattern's own angle
                // back (wrapping each on its own turned 45 into -315 for a hatch at 330).
                Math.Round(angle + line.Angle, 9),
                new CadPointD(origin.X * factor, origin.Y * factor) + Place(line.Origin - CadPointD.Origin),
                Place(line.Offset),
                line.DashPattern.Select(dash => dash * scale).ToArray())).ToArray());
        return true;
    }

    // How AutoCAD draws its gradients, measured on plots from AutoCAD 2026's core console. Every name is laid out over the
    // hatch's extents (its bounding box in the drawing's axes), turned by the angle (460, radians, counter-clockwise) about
    // their centre. LINEAR runs straight from colour 1 to colour 2 across the extents along the angle, with lines of equal
    // colour square to it; CYLINDER has colour 1 at both ends and colour 2 in the middle. The spheres are circles in a
    // square whose side is the larger width of the extents along the turned axes (AutoCadSquareSide): SPHERICAL has
    // colour 2 at the centre and colour 1 at the inscribed circle, HEMISPHERICAL is centred on the square's bottom edge
    // and reaches its top edge. CURVED runs from colour 2 at the bottom to colour 1 at the top along bent lines. The INV
    // names swap the two colours. Any shift (461 above 0; 0.25, 0.5 and 1 draw alike) moves SPHERICAL's centre up and
    // left by a quarter of the square, and bends the blend of the other names. All but LINEAR blend along a smoother curve
    // than ours, a straight blend between stops; that difference is accepted both ways. Our radial gradient is stretched
    // over the frame, so it holds an AutoCAD sphere exactly only on a square frame (SphereLayout).

    // An AutoCAD gradient the import draws differently: a bent blend, a shift other than SPHERICAL's, a sphere on a frame
    // that is not square, or an unknown name.
    private const string GradientApproximated = "Gradient approximated";

    /// <summary>Where a shifted SPHERICAL's centre lies in AutoCAD's square of side 1, before the angle turns it.</summary>
    private static CadVectorD SphereShift => new(-0.25, 0.25);

    /// <summary>Where HEMISPHERICAL's centre lies in AutoCAD's square of side 1, before the angle turns it.</summary>
    private static CadVectorD HemisphereCenter => new(0, -0.5);

    /// <summary>
    /// The HATCH gradient closest to <paramref name="gradient"/> on a region whose frame is <paramref name="frame"/>, the
    /// inverse of <see cref="ImportedGradient"/> (see the notes above). HATCH holds two colours: a linear gradient of two
    /// stops becomes LINEAR and one of three whose end stops match becomes CYLINDER, at the angle whose lines of equal
    /// colour lie as ours do. A radial gradient becomes the SPHERICAL, shifted SPHERICAL or HEMISPHERICAL whose layout it
    /// has, else an unturned SPHERICAL. Other stops, scales and centres have no AutoCAD equivalent and are dropped, and the
    /// stops' opacities share the HATCH's one transparency (440); <see cref="IsExactGradient"/> tells.
    /// </summary>
    private static DxfHatchFill GradientFill(CadGradientFillStyle gradient, CadRectD frame)
    {
        var dxf = ExportedGradient(gradient, frame).Gradient;
        var alpha = (byte)Math.Round((dxf.Color1.A + dxf.Color2.A) / 2.0);
        return new DxfHatchFill(CadColor.FromArgb(alpha, dxf.Color1.R, dxf.Color1.G, dxf.Color1.B), "SOLID", 1, 0, [], dxf);
    }

    /// <summary>Whether AutoCAD draws the HATCH gradient of <paramref name="gradient"/> as we draw it (up to its smoother blend).</summary>
    private static bool IsExactGradient(CadGradientFillStyle gradient, CadRectD frame) => ExportedGradient(gradient, frame).IsExact;

    private static (DxfGradient Gradient, bool IsExact) ExportedGradient(CadGradientFillStyle gradient, CadRectD frame)
    {
        var stops = gradient.Stops;
        var centered = gradient.IsCentered || gradient.GradientOrigin == CadPointD.Origin;
        // Rounded so that the angle read back and converted again writes the same digits.
        static double Written(double angle) => Math.Round(NormalizeRadians(angle), 12);
        if (gradient.GradientKind != CadGradientKind.Radial)
        {
            var cylinder = stops.Count == 3 && stops[0].Color == stops[2].Color && Math.Abs(stops[1].Offset - 0.5) <= 1e-9;
            var (color1, color2) = (stops[0].Color, cylinder ? stops[1].Color : stops[^1].Color);
            // AutoCAD runs it across the whole frame, as ours does at FrameExtentScale.
            var exact = (cylinder || stops.Count == 2) && color1.A == color2.A && centered &&
                        NearGradientValue(gradient.GradientScale, FrameExtentScale(gradient.GradientAngle), 1);
            return (new DxfGradient(cylinder ? "CYLINDER" : "LINEAR", Written(DrawingAngle(gradient.GradientAngle, frame)), 0, color1, color2), exact);
        }
        // AutoCAD's colour 2 is the sphere's centre.
        var (outer, inner) = (stops[^1].Color, stops[0].Color);
        var exactColors = stops.Count == 2 && outer.A == inner.A && IsSquare(frame);
        if (centered)
        {
            // The import's layout at the style's angle, else on a square frame the turn that gives this scale; any other
            // sphere is written unturned, which AutoCAD draws closest to ours (a turn only makes its square larger).
            var angle = gradient.GradientAngle;
            if (!IsSphereLayout(gradient, angle, CadVectorD.Zero, 0.5, frame) && !(IsSquare(frame) && TryTurnForScale(gradient.GradientScale, out angle)))
                angle = 0;
            return (new DxfGradient("SPHERICAL", Written(angle), 0, outer, inner),
                exactColors && IsSphereLayout(gradient, angle, CadVectorD.Zero, 0.5, frame));
        }
        // A radial gradient ignores its angle, which may have been left behind by an edit: the turn that puts the centre
        // where it lies is tried too.
        foreach (var (name, center, radius, shift) in new[] { ("SPHERICAL", SphereShift, 0.5, 1.0), ("HEMISPHERICAL", HemisphereCenter, 1.0, 0.0) })
        {
            foreach (var angle in new[] { gradient.GradientAngle, TurnOf(gradient.GradientOrigin, center, frame) })
            {
                if (IsSphereLayout(gradient, angle, center, radius, frame))
                    return (new DxfGradient(name, Written(angle), shift, outer, inner), exactColors);
            }
        }
        return (new DxfGradient("SPHERICAL", 0, 0, outer, inner), false);
    }

    /// <summary>
    /// The scale at which our linear gradient at <paramref name="angle"/> runs from one corner of its frame to the
    /// opposite one, as AutoCAD's LINEAR runs across the extents: 1 along an axis, the square root of 2 diagonally.
    /// </summary>
    private static double FrameExtentScale(double angle) => Math.Abs(Math.Cos(angle)) + Math.Abs(Math.Sin(angle));

    /// <summary>
    /// AutoCAD's angle, in the drawing's axes, of our linear gradient's angle in its frame: the stretch over a frame
    /// that is not square turns the lines of equal colour, and AutoCAD's lie square to its angle.
    /// </summary>
    private static double DrawingAngle(double frameAngle, CadRectD frame) =>
        HasArea(frame) ? Math.Atan2(frame.Width * Math.Sin(frameAngle), frame.Height * Math.Cos(frameAngle)) : frameAngle;

    /// <summary>The inverse of <see cref="DrawingAngle"/>.</summary>
    private static double FrameAngle(double drawingAngle, CadRectD frame) =>
        HasArea(frame) ? Math.Atan2(frame.Height * Math.Sin(drawingAngle), frame.Width * Math.Cos(drawingAngle)) : drawingAngle;

    /// <summary>
    /// The side of the square AutoCAD lays a sphere out in at <paramref name="angle"/>: the larger width of the frame
    /// along the turned axes. It is the frame's larger side at a multiple of 90 degrees, and grows in between.
    /// </summary>
    private static double AutoCadSquareSide(double angle, CadRectD frame)
    {
        var cos = Math.Abs(Math.Cos(angle));
        var sin = Math.Abs(Math.Sin(angle));
        return Math.Max(frame.Width * cos + frame.Height * sin, frame.Width * sin + frame.Height * cos);
    }

    /// <summary>
    /// An AutoCAD sphere as our radial gradient on <paramref name="frame"/>: the circle of radius <paramref name="radius"/>
    /// about <paramref name="center"/>, both in sides of AutoCAD's square and turned by <paramref name="angle"/>, squeezed
    /// from that square into the frame along the frame's axes. That changes nothing on a square frame; on another it is the
    /// closest our radial gradient, stretched over the frame, comes to AutoCAD's circle.
    /// </summary>
    private static (double Scale, CadPointD Origin) SphereLayout(double angle, CadVectorD center, double radius, CadRectD frame)
    {
        if (!HasArea(frame) || !double.IsFinite(angle) || !double.IsFinite(radius))
            return (2 * radius, CadPointD.Origin);
        var side = AutoCadSquareSide(angle, frame);
        var larger = Math.Max(frame.Width, frame.Height);
        if (!double.IsFinite(side) || !(side > 0) || !double.IsFinite(larger) || !(larger > 0))
            return (2 * radius, CadPointD.Origin);
        var cos = Math.Cos(angle);
        var sin = Math.Sin(angle);
        var x = (center.X * cos - center.Y * sin) * side;
        var y = (center.X * sin + center.Y * cos) * side;
        // Our last stop lies half the frame times the scale from the centre.
        var scale = 2 * radius * side / larger;
        var originX = x * frame.Width / larger;
        var originY = y * frame.Height / larger;
        if (!double.IsFinite(scale) || !double.IsFinite(originX) || !double.IsFinite(originY))
            return (2 * radius, CadPointD.Origin);
        return (scale, new CadPointD(originX, originY));
    }

    /// <summary>Whether <paramref name="gradient"/> is laid out as <see cref="SphereLayout"/> lays out that sphere.</summary>
    private static bool IsSphereLayout(CadGradientFillStyle gradient, double angle, CadVectorD center, double radius, CadRectD frame)
    {
        if (!HasArea(frame) || !double.IsFinite(angle))
            return false;
        var (scale, origin) = SphereLayout(angle, center, radius, frame);
        var offset = gradient.IsCentered ? CadPointD.Origin : gradient.GradientOrigin;
        var size = Math.Max(frame.Width, frame.Height);
        return NearGradientValue(gradient.GradientScale, scale, 1) && NearGradientValue(offset.X, origin.X, size) &&
               NearGradientValue(offset.Y, origin.Y, size);
    }

    /// <summary>The turn at which <see cref="SphereLayout"/> puts a sphere's <paramref name="center"/> at <paramref name="origin"/>.</summary>
    private static double TurnOf(CadPointD origin, CadVectorD center, CadRectD frame)
    {
        if (!HasArea(frame))
            return double.NaN;
        var larger = Math.Max(frame.Width, frame.Height);
        return Math.Atan2(origin.Y * larger / frame.Height, origin.X * larger / frame.Width) - Math.Atan2(center.Y, center.X);
    }

    /// <summary>
    /// The turn at which a centred SPHERICAL on a square frame has <paramref name="scale"/>: its square's side is the
    /// frame's times |cos a| + |sin a|, so scales from 1 (unturned) to the square root of 2 (45 degrees) have one.
    /// </summary>
    private static bool TryTurnForScale(double scale, out double angle)
    {
        var sine = scale * scale - 1;
        angle = Math.Asin(Math.Clamp(sine, 0, 1)) / 2;
        return sine is >= -1e-9 and <= 1 + 1e-9;
    }

    /// <summary>Whether the frame is square, where our radial gradient is a circle as AutoCAD's spheres always are.</summary>
    private static bool IsSquare(CadRectD frame) =>
        HasArea(frame) && NearGradientValue(frame.Width, frame.Height, Math.Max(frame.Width, frame.Height));

    private static bool NearGradientValue(double a, double b, double size) => Math.Abs(a - b) <= 1e-9 * Math.Max(size, 1);

    private static bool HasArea(CadRectD frame) =>
        !frame.IsEmpty && frame.Width > 1e-12 && frame.Height > 1e-12 && double.IsFinite(frame.Width) && double.IsFinite(frame.Height);

    private static double NormalizeRadians(double angle)
    {
        if (!double.IsFinite(angle))
            return 0;
        var normalized = angle % (2 * Math.PI);
        if (normalized < 0)
            normalized += 2 * Math.PI;
        // A full turn that rounding left just short of 2 pi is no turn.
        return 2 * Math.PI - normalized < 1e-12 ? 0 : normalized;
    }

    /// <summary>
    /// Our gradient closest to a HATCH gradient on a region whose frame is <paramref name="frame"/>, laid out as AutoCAD
    /// draws each name (see the notes above <see cref="GradientFill"/>), and whether it draws the same up to AutoCAD's
    /// smoother blend: LINEAR as a linear gradient across the frame; CYLINDER as a linear gradient with colour 2 at its
    /// middle stop; SPHERICAL and HEMISPHERICAL as a radial gradient from colour 2 at AutoCAD's centre
    /// (<see cref="SphereLayout"/>), the same only on a square frame; CURVED as a linear gradient from colour 2 at the
    /// bottom to colour 1 at the top, without its bend. The INV names swap the colours, and an unknown name reads as
    /// LINEAR. Only SPHERICAL keeps a shift: AutoCAD bends the other names' shifted blend, which our stops do not follow.
    /// </summary>
    private static (CadGradientKind Kind, CadGradientStop[] Stops, double Angle, double Scale, bool IsCentered, CadPointD Origin, bool IsExact)
        ImportedGradient(DxfGradient dxf, CadRectD frame)
    {
        var name = dxf.Name.Trim().ToUpperInvariant();
        var inverted = name.StartsWith("INV", StringComparison.Ordinal);
        var (c1, c2) = inverted ? (dxf.Color2, dxf.Color1) : (dxf.Color1, dxf.Color2);
        var a = NormalizeRadians(dxf.Angle);
        var shifted = dxf.Shift > 1e-9;
        switch (inverted ? name[3..] : name)
        {
            case "SPHERICAL":
                var moved = shifted && HasArea(frame);
                var (scale, origin) = SphereLayout(a, moved ? SphereShift : CadVectorD.Zero, 0.5, frame);
                return (CadGradientKind.Radial, [new(0, c2), new(1, c1)], a, scale, !moved, origin, IsSquare(frame));
            case "HEMISPHERICAL":
                var (hemisphereScale, hemisphereOrigin) = SphereLayout(a, HemisphereCenter, 1, frame);
                return (CadGradientKind.Radial, [new(0, c2), new(1, c1)], a, hemisphereScale, false, hemisphereOrigin,
                    IsSquare(frame) && !shifted);
            case "CYLINDER":
                return Linear([new(0, c1), new(0.5, c2), new(1, c1)], a, !shifted);
            case "CURVED":
                return Linear([new(0, c2), new(1, c1)], a + Math.PI / 2, false);
            case "LINEAR":
                return Linear([new(0, c1), new(1, c2)], a, !shifted);
            default:
                return Linear([new(0, c1), new(1, c2)], a, false);
        }

        (CadGradientKind, CadGradientStop[], double, double, bool, CadPointD, bool) Linear(CadGradientStop[] stops, double drawingAngle, bool exact)
        {
            var angle = NormalizeRadians(FrameAngle(drawingAngle, frame));
            return (CadGradientKind.Linear, stops, angle, FrameExtentScale(angle), true, CadPointD.Origin, exact);
        }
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
        if (fill.Gradient is { } gradient)
        {
            // In the order AutoCAD writes them (and ezdxf after it): gradient, reserved, angle, shift, two colours (not
            // one colour and a tint), tint, colour count, each colour's value and true colour, and the name last.
            pair(450, 1);
            pair(451, 0);
            pair(460, gradient.Angle);
            pair(461, gradient.Shift);
            pair(452, 0);
            pair(462, 1d);
            pair(453, 2);
            pair(463, 0d);
            pair(421, (gradient.Color1.R << 16) | (gradient.Color1.G << 8) | gradient.Color1.B);
            pair(463, 1d);
            pair(421, (gradient.Color2.R << 16) | (gradient.Color2.G << 8) | gradient.Color2.B);
            pair(470, gradient.Name);
        }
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
