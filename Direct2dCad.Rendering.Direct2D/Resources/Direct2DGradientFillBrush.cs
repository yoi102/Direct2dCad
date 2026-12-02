using System.Numerics;
using Direct2dCad.Db.Data.Entities;
using Direct2dCad.Db.Data.Styles.FillStyles;
using Direct2dCad.Db.Geometry;
using Vortice.Direct2D1;
using Vortice.Mathematics;

namespace Direct2dCad.Rendering.Direct2D.Resources;

/// <summary>
/// Gradient fill brushes, laid out as <see cref="CadGradientFillLayout"/> defines (as WPF print and the SVG and PDF
/// exporters lay them out). Each filled entity owns its brush: the brush transform maps the unit square onto the
/// entity's frame in the coordinates its geometry is drawn in, so it composes with whatever transform the geometry
/// is drawn or replayed under (block references, chunk and tile recordings, translated previews) and never has to
/// change after it is made. Command lists keep brushes by value, so a recording never sees a later brush.
/// </summary>
internal static class Direct2DGradientFillBrush
{
    /// <param name="drawnEntity">The entity as its geometry is drawn: the local copy of a rebased entity.</param>
    public static ID2D1Brush? Create(
        ID2D1DeviceContext context,
        CadGradientFillStyle gradient,
        CadEntity drawnEntity)
    {
        // Rectangles and ellipses are drawn in their unrotated frame under their rotation (see
        // Direct2DEntityRenderer.TryGetGeometryRotation), so the frame's own rotation is not part of the brush.
        return Create(context, gradient.GradientKind, gradient.Stops, gradient.GradientAngle,
            CadGradientFillLayout.GetFrameBounds(drawnEntity));
    }

    /// <param name="frame">
    /// The filled shape's frame in the coordinates its geometry is drawn in (a preview's shape drawn unrotated under
    /// its rotation, like an entity).
    /// </param>
    public static ID2D1Brush? Create(
        ID2D1DeviceContext context,
        CadGradientKind kind,
        IReadOnlyList<CadGradientStop> gradientStops,
        double gradientAngle,
        CadRectD frame)
    {
        if (gradientStops.Count == 0 || frame.IsEmpty)
            return null;

        var stops = new GradientStop[gradientStops.Count];
        for (var index = 0; index < stops.Length; index++)
        {
            var stop = gradientStops[index];
            stops[index] = new GradientStop(
                (float)stop.Offset,
                new Color4(stop.Color.R / 255.0f, stop.Color.G / 255.0f, stop.Color.B / 255.0f, stop.Color.A / 255.0f));
        }

        var properties = new BrushProperties(1.0f,
            Direct2DCoordinateSystem.ToNative(CadGradientFillLayout.GetUnitSquareTo(frame)));
        // Interpolated in gamma-encoded sRGB, as WPF (SRgbLinearInterpolation), SVG and PDF interpolate.
        using var collection = context.CreateGradientStopCollection(stops, Gamma.StandardRgb, ExtendMode.Clamp);
        if (kind == CadGradientKind.Radial)
        {
            var center = ToVector2(CadGradientFillLayout.RadialCenter);
            var radius = (float)CadGradientFillLayout.RadialRadius;
            return context.CreateRadialGradientBrush(
                new RadialGradientBrushProperties(center, Vector2.Zero, radius, radius),
                properties,
                collection);
        }

        var (start, end) = CadGradientFillLayout.GetLinearAxis(gradientAngle);
        return context.CreateLinearGradientBrush(
            new LinearGradientBrushProperties(ToVector2(start), ToVector2(end)),
            properties,
            collection);
    }

    private static Vector2 ToVector2(CadPointD point) => new((float)point.X, (float)point.Y);
}
