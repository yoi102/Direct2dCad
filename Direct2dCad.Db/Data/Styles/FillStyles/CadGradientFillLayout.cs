using Direct2dCad.Db.Data.Entities;
using Direct2dCad.Db.Geometry;

namespace Direct2dCad.Db.Data.Styles.FillStyles;

/// <summary>
/// Where a gradient fill lies on the entity it fills, shared by the screen, print and every exporter. The stops run
/// across the unit square (0,0)-(1,1), y up: a linear gradient through its centre at <see
/// cref="CadGradientFillStyle.GradientAngle"/> (radians, counter-clockwise; angle 0 runs from the left edge to the
/// right), a radial one from the centre to the inscribed circle. The square is stretched over the entity's frame,
/// its bounds in its own coordinates (a rectangle or ellipse before its rotation), as WPF's RelativeToBoundingBox
/// and SVG's objectBoundingBox stretch a brush. The frame then follows the entity's rotation and whatever the entity
/// is drawn through (block references, layout viewports), so a gradient turns and mirrors with its block.
/// </summary>
public static class CadGradientFillLayout
{
    /// <summary>
    /// The frame, in the coordinates the entity's unrotated geometry is defined in. The screen lays hatch lines out
    /// in it too (a rotated rectangle's hatch turns with it), and so does WPF print.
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

    /// <summary>Maps the unit square onto the entity's frame in its owner's coordinates.</summary>
    public static CadMatrixD GetUnitSquareToOwner(CadEntity entity) =>
        GetUnitSquareTo(GetFrameBounds(entity)) * GetFrameToOwner(entity);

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
