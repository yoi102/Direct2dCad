namespace Direct2dCad.Rendering.Direct2D.Entities;

/// <summary>
/// The linear part of the block references an entity is drawn inside, from the entity's own units to the units of
/// the space the outermost reference is placed in; identity outside blocks. A line weight is not block geometry:
/// a child's stroke must be as wide on screen (model space) or on paper (layouts) as the same line outside any
/// block, whatever the insertion scale and nesting, while its pen is given in the units it is drawn in and is
/// therefore scaled by the reference transform. Pens drawn under it are divided by the scale it applies across
/// them. A straight line is compensated exactly, by the scale across its direction; any other stroke, whose
/// direction varies along it, by the geometric mean sqrt(|sx * sy|). That is exact for uniform scales; under a
/// non-uniform one a curve's stroke is sqrt(sx/sy) too wide where it runs along the sy axis and as much too
/// thin where it runs along sx, since a Direct2D pen in world space is stretched by the transform. Line-type
/// dashes stay in the definition's units and scale with the reference, like its geometry and as vector print
/// does.
/// </summary>
internal readonly record struct Direct2DBlockStrokeTransform(double M11, double M12, double M21, double M22)
{
    public static Direct2DBlockStrokeTransform Identity { get; } = new(1, 0, 0, 1);

    /// <summary>Unrotated scales, as a block definition recording is replayed at.</summary>
    public static Direct2DBlockStrokeTransform FromScale(double scaleX, double scaleY) => new(scaleX, 0, 0, scaleY);

    /// <summary>This transform with a reference of these scales and rotation placed inside it.</summary>
    public Direct2DBlockStrokeTransform Append(double scaleX, double scaleY, double rotationRadians)
    {
        // Row vectors, as Direct2D and CreateWorldTransform compose them: local * scale * rotation * outer.
        var (sin, cos) = Math.SinCos(rotationRadians);
        var a11 = scaleX * cos;
        var a12 = scaleX * sin;
        var a21 = -scaleY * sin;
        var a22 = scaleY * cos;
        return new(a11 * M11 + a12 * M21, a11 * M12 + a12 * M22, a21 * M11 + a22 * M21, a21 * M12 + a22 * M22);
    }

    /// <summary>How many times the transform widens a stroke of no particular direction: sqrt(|det|).</summary>
    public double UniformScale => Valid(Math.Sqrt(Math.Abs(M11 * M22 - M12 * M21)));

    /// <summary>
    /// How many times the transform widens a straight stroke along (<paramref name="dx"/>, <paramref name="dy"/>):
    /// its area scale over its length scale, |det| / |d * A|.
    /// </summary>
    public double LineScale(double dx, double dy)
    {
        var length = Math.Sqrt(dx * dx + dy * dy);
        if (!(length > 0) || !double.IsFinite(length))
            return UniformScale;
        dx /= length;
        dy /= length;
        var x = dx * M11 + dy * M21;
        var y = dx * M12 + dy * M22;
        var along = Math.Sqrt(x * x + y * y);
        return along > 0 ? Valid(Math.Abs(M11 * M22 - M12 * M21) / along) : 1.0;
    }

    private static double Valid(double scale) => double.IsFinite(scale) && scale > 1e-12 ? scale : 1.0;
}
