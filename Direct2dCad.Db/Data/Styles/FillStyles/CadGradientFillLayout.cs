using Direct2dCad.Db.Data.Entities;
using Direct2dCad.Db.Geometry;

namespace Direct2dCad.Db.Data.Styles.FillStyles;

/// <summary>
/// Where a gradient fill lies on the entity it fills, shared by the screen, print and every exporter. The stops are
/// laid out in gradient space, the unit square (0,0)-(1,1), y up: a linear gradient through its centre (0.5, 0.5) at
/// <see cref="CadGradientFillStyle.GradientAngle"/> (radians, counter-clockwise; angle 0 runs from the left edge to
/// the right), a radial one from the centre to the inscribed circle. Beyond the first and last stop the end colours
/// continue (pad). <see cref="GetGradientToFrame(CadRectD, CadGradientFillStyle)"/> places that square on the
/// entity's frame, its bounds in its own coordinates (a rectangle or ellipse before its rotation):
/// <list type="bullet">
/// <item>it is stretched over the frame, as WPF's RelativeToBoundingBox and SVG's objectBoundingBox stretch a
/// brush;</item>
/// <item><see cref="CadGradientFillStyle.GradientScale"/> then multiplies it about its centre: a linear gradient's
/// stops spread over scale times the axis, a radial gradient's last stop lies scale times as far out (1 changes
/// nothing);</item>
/// <item>with <see cref="CadGradientFillStyle.IsCentered"/> the centre is the frame's centre and <see
/// cref="CadGradientFillStyle.GradientOrigin"/> is ignored; otherwise the centre is moved from the frame's centre by
/// GradientOrigin, an offset in drawing units along the frame's own axes, as a hatch origin is an offset from the
/// shape rather than a point in the drawing.</item>
/// </list>
/// The frame then follows the entity's rotation and whatever the entity is drawn through (block references, layout
/// viewports), so a gradient, its centre offset included, turns, scales and mirrors with its shape and its block.
/// ROTATE, SCALE and MIRROR move the shape itself, and give it a style placed so the gradient moves with it
/// (CadGradientFillTransform in Direct2dCad.Commands).
/// <para>
/// A scale is drawn between <see cref="MinimumScale"/> and <see cref="MaximumScale"/> and a centre offset at most
/// <see cref="MaximumOriginOffset"/> along either axis; values stored beyond (files, imports) are drawn at the bound.
/// </para>
/// </summary>
public static class CadGradientFillLayout
{
    /// <summary>
    /// The smallest and largest <see cref="CadGradientFillStyle.GradientScale"/> drawn: the colour ramp spans a
    /// millionth of the frame (a hard edge until the shape is a million pixels across) up to a million frames (one
    /// flat colour from the middle of the ramp). Nothing beyond looks different, but it pushed the brush and page
    /// matrices out of single precision, which Direct2D and PDF viewers compute in: the screen drew the middle or last
    /// colour, PDF no fill, SVG a singular transform.
    /// </summary>
    public const double MinimumScale = 1e-6;

    /// <inheritdoc cref="MinimumScale"/>
    public const double MaximumScale = 1e6;

    /// <summary>
    /// The largest centre offset drawn, in drawing units (millimetres) along either frame axis: 1,000 km, far beyond any
    /// drawing, while it and the frame stay well inside single precision on screen and in PDF.
    /// </summary>
    public const double MaximumOriginOffset = 1e9;

    /// <summary>
    /// The scale a gradient is drawn at: a value that is not a positive number counts as 1, and one out of range as the
    /// nearest bound.
    /// </summary>
    public static double ClampScale(double gradientScale) =>
        gradientScale > 0 && double.IsFinite(gradientScale)
            ? Math.Clamp(gradientScale, MinimumScale, MaximumScale)
            : 1.0;

    /// <summary>
    /// The centre offset a gradient is drawn with: none when either part is not finite, else each part limited to
    /// <see cref="MaximumOriginOffset"/>.
    /// </summary>
    public static CadPointD ClampOrigin(CadPointD gradientOrigin) =>
        double.IsFinite(gradientOrigin.X) && double.IsFinite(gradientOrigin.Y)
            ? new CadPointD(
                Math.Clamp(gradientOrigin.X, -MaximumOriginOffset, MaximumOriginOffset),
                Math.Clamp(gradientOrigin.Y, -MaximumOriginOffset, MaximumOriginOffset))
            : CadPointD.Origin;

    /// <summary>
    /// The frame, in the coordinates the entity's unrotated geometry is defined in. Hatch lines are laid out in it too
    /// (a rotated rectangle's hatch turns with it), on screen and on the print page, which the same Direct2D renderer
    /// records (Direct2DVectorPage), and by the SVG and PDF exporters.
    /// </summary>
    public static CadRectD GetFrameBounds(CadEntity entity)
    {
        ArgumentNullException.ThrowIfNull(entity);
        return entity switch
        {
            CadRectangle rectangle => rectangle.FrameBounds,
            CadEllipse ellipse => CadRectD.FromCenter(ellipse.Center, ellipse.RadiusX * 2, ellipse.RadiusY * 2),
            CadCircle circle => CadRectD.FromCenter(circle.Center, circle.Radius * 2, circle.Radius * 2),
            CadArc { IsFullCircle: true } arc => CadRectD.FromCenter(arc.Center, arc.Radius * 2, arc.Radius * 2),
            _ => entity.Bounds
        };
    }

    /// <summary>Places the frame in the entity's owner: the rotation of a rectangle or ellipse, else identity.</summary>
    public static CadMatrixD GetFrameToOwner(CadEntity entity) => entity switch
    {
        CadRectangle { RotationRadians: not 0.0 } rectangle => rectangle.GeometryTransform,
        CadEllipse { RotationRadians: not 0.0 } ellipse => ellipse.GeometryTransform,
        _ => CadMatrixD.Identity
    };

    /// <summary>
    /// Maps the unit square onto the entity's frame in its owner's coordinates, without a style's scale and centre:
    /// the gradient space of a gradient at scale 1, centred. Gradients are placed by <see cref="GetGradientToOwner"/>.
    /// </summary>
    public static CadMatrixD GetUnitSquareToOwner(CadEntity entity) =>
        GetUnitSquareTo(GetFrameBounds(entity)) * GetFrameToOwner(entity);

    /// <summary>Maps <paramref name="gradient"/>'s gradient space onto the entity's frame in its owner's coordinates.</summary>
    public static CadMatrixD GetGradientToOwner(CadEntity entity, CadGradientFillStyle gradient) =>
        GetGradientToFrame(GetFrameBounds(entity), gradient) * GetFrameToOwner(entity);

    /// <summary>Maps <paramref name="gradient"/>'s gradient space onto <paramref name="frame"/>.</summary>
    public static CadMatrixD GetGradientToFrame(CadRectD frame, CadGradientFillStyle gradient)
    {
        ArgumentNullException.ThrowIfNull(gradient);
        return GetGradientToFrame(frame, gradient.GradientScale, gradient.IsCentered, gradient.GradientOrigin);
    }

    /// <summary>
    /// The same mapping for the values a preview carries without its style: the unit square stretched over
    /// <paramref name="frame"/>, multiplied by <paramref name="gradientScale"/> about its centre, and, unless
    /// <paramref name="isCentered"/>, moved by <paramref name="gradientOrigin"/> (drawing units, along the frame's
    /// axes). Both are limited as <see cref="ClampScale"/> and <see cref="ClampOrigin"/> say.
    /// </summary>
    public static CadMatrixD GetGradientToFrame(CadRectD frame, double gradientScale, bool isCentered, CadPointD gradientOrigin)
    {
        var unitSquare = GetUnitSquareTo(frame);
        if (frame.IsEmpty)
            return unitSquare;
        var scale = ClampScale(gradientScale);
        var center = GetCenter(frame, isCentered, gradientOrigin);
        var width = unitSquare.M11 * scale;
        var height = unitSquare.M22 * scale;
        return new CadMatrixD(width, 0, 0, height, center.X - width * 0.5, center.Y - height * 0.5);
    }

    /// <summary>
    /// The gradient's centre in the frame's coordinates: the frame's centre (the unit square's, for a side of no
    /// length), moved by <paramref name="gradientOrigin"/> (limited by <see cref="ClampOrigin"/>) unless
    /// <paramref name="isCentered"/>.
    /// </summary>
    public static CadPointD GetCenter(CadRectD frame, bool isCentered, CadPointD gradientOrigin)
    {
        var center = GetUnitSquareTo(frame).TransformPoint(RadialCenter);
        if (isCentered)
            return center;
        var offset = ClampOrigin(gradientOrigin);
        return new CadPointD(center.X + offset.X, center.Y + offset.Y);
    }

    /// <summary>
    /// Maps the unit square onto <paramref name="frame"/>. A side of no length (a fill with no area) stays one unit
    /// long, so the mapping can always be inverted.
    /// </summary>
    public static CadMatrixD GetUnitSquareTo(CadRectD frame)
    {
        if (frame.IsEmpty)
            return CadMatrixD.Identity;
        var width = frame.Width > 1e-12 && double.IsFinite(frame.Width) ? frame.Width : 1.0;
        var height = frame.Height > 1e-12 && double.IsFinite(frame.Height) ? frame.Height : 1.0;
        return new CadMatrixD(width, 0, 0, height, frame.MinX, frame.MinY);
    }

    /// <summary>Where a linear gradient's first and last stops lie in the unit square.</summary>
    public static (CadPointD Start, CadPointD End) GetLinearAxis(CadGradientFillStyle gradient)
    {
        ArgumentNullException.ThrowIfNull(gradient);
        return GetLinearAxis(gradient.GradientAngle);
    }

    /// <summary>The same axis for a gradient angle (radians) a preview carries without its style.</summary>
    public static (CadPointD Start, CadPointD End) GetLinearAxis(double gradientAngle)
    {
        var angle = double.IsFinite(gradientAngle) ? gradientAngle : 0.0;
        var dx = Math.Cos(angle) * 0.5;
        var dy = Math.Sin(angle) * 0.5;
        return (new CadPointD(0.5 - dx, 0.5 - dy), new CadPointD(0.5 + dx, 0.5 + dy));
    }

    /// <summary>A radial gradient's centre in the unit square; its last stop lies <see cref="RadialRadius"/> away.</summary>
    public static CadPointD RadialCenter { get; } = new(0.5, 0.5);

    public const double RadialRadius = 0.5;
}
