using Direct2dCad.Db.Data.Styles.FillStyles;
using Direct2dCad.Db.Geometry;
using Direct2dCad.Rendering.Transient;
using SkiaSharp;

namespace Direct2dCad.Rendering.Skia;

internal static class SkiaHatchRenderer
{
    private const double SolidLodPixelThreshold = 1.0;
    private const int MaxLinesPerFamily = 2048;

    public static void Draw(
        SKCanvas canvas,
        SKPath clipPath,
        CadRectD localBounds,
        CadTransientHatchFill hatch,
        CadViewport viewport,
        bool isLevelOfDetailEnabled,
        bool antialias,
        CadPointD localOrigin = default)
    {
        if (hatch.Lines.Count == 0 || localBounds.IsEmpty)
            return;

        var scale = double.IsFinite(hatch.HatchScale) && hatch.HatchScale > 0 ? hatch.HatchScale : 1.0;
        var screenScale = Math.Max(viewport.Zoom, double.Epsilon);

        if (isLevelOfDetailEnabled && ShouldRenderSolid(hatch, scale, screenScale))
        {
            using var solidPaint = new SKPaint
            {
                Color = SkiaStyleResolver.ToSKColor(hatch.ForegroundColor),
                Style = SKPaintStyle.Fill,
                IsAntialias = antialias
            };
            canvas.DrawPath(clipPath, solidPaint);
            return;
        }

        var origin = new CadPointD(
            hatch.HatchOrigin.X - localOrigin.X,
            hatch.HatchOrigin.Y - localOrigin.Y);
        var hatchAngleRad = double.IsFinite(hatch.HatchAngle) ? hatch.HatchAngle : 0.0;
        var strokeWidth = (float)(1.0 / screenScale);

        using var paint = new SKPaint
        {
            Color = SkiaStyleResolver.ToSKColor(hatch.ForegroundColor),
            Style = SKPaintStyle.Stroke,
            StrokeWidth = strokeWidth,
            IsAntialias = antialias
        };

        canvas.Save();
        canvas.ClipPath(clipPath, SKClipOperation.Intersect, antialias);
        try
        {
            foreach (var lineDef in hatch.Lines)
            {
                DrawLineFamily(canvas, localBounds, origin, hatchAngleRad, scale, lineDef, paint, strokeWidth);
            }
        }
        finally
        {
            canvas.Restore();
        }
    }

    private static void DrawLineFamily(
        SKCanvas canvas,
        CadRectD bounds,
        CadPointD hatchOrigin,
        double hatchAngleRad,
        double hatchScale,
        CadHatchLineDefinition lineDef,
        SKPaint paint,
        float strokeWidth)
    {
        var angleRad = hatchAngleRad + lineDef.Angle * Math.PI / 180.0;
        var dir = new CadVectorD(Math.Cos(angleRad), Math.Sin(angleRad));
        var normal = new CadVectorD(-dir.Y, dir.X);

        var rotatedOffset = Rotate(lineDef.Offset * hatchScale, hatchAngleRad);
        var spacing = Math.Abs(rotatedOffset.X * normal.X + rotatedOffset.Y * normal.Y);
        if (!(spacing > 1e-9) || !double.IsFinite(spacing))
            return;

        var rotatedOrigin = Rotate(new CadVectorD(lineDef.Origin.X * hatchScale, lineDef.Origin.Y * hatchScale), hatchAngleRad);
        var basePoint = new CadPointD(hatchOrigin.X + rotatedOrigin.X, hatchOrigin.Y + rotatedOrigin.Y);

        // Project all 4 corners of bounds onto normal and dir axes.
        Span<CadPointD> corners =
        [
            new(bounds.MinX, bounds.MinY),
            new(bounds.MaxX, bounds.MinY),
            new(bounds.MaxX, bounds.MaxY),
            new(bounds.MinX, bounds.MaxY)
        ];

        var minN = double.PositiveInfinity;
        var maxN = double.NegativeInfinity;
        var minT = double.PositiveInfinity;
        var maxT = double.NegativeInfinity;
        foreach (var c in corners)
        {
            var dx = c.X - basePoint.X;
            var dy = c.Y - basePoint.Y;
            var n = dx * normal.X + dy * normal.Y;
            var t = dx * dir.X + dy * dir.Y;
            if (n < minN) minN = n;
            if (n > maxN) maxN = n;
            if (t < minT) minT = t;
            if (t > maxT) maxT = t;
        }

        var stepSign = (rotatedOffset.X * normal.X + rotatedOffset.Y * normal.Y) >= 0 ? 1.0 : -1.0;
        var firstIdx = (long)Math.Floor(minN / spacing);
        var lastIdx = (long)Math.Ceiling(maxN / spacing);
        var lineCount = lastIdx - firstIdx + 1;
        if (lineCount <= 0)
            return;

        var stride = lineCount > MaxLinesPerFamily ? (lineCount / MaxLinesPerFamily) + 1 : 1;
        var shiftAlongDir = rotatedOffset.X * dir.X + rotatedOffset.Y * dir.Y;

        using var dashEffect = CreateHatchDashEffect(lineDef.DashPattern, hatchScale, strokeWidth);
        paint.PathEffect = dashEffect;

        for (var idx = firstIdx; idx <= lastIdx; idx += stride)
        {
            var k = idx * stepSign;
            var lineOriginX = basePoint.X + rotatedOffset.X * k;
            var lineOriginY = basePoint.Y + rotatedOffset.Y * k;
            var baseT = (lineOriginX - basePoint.X) * dir.X + (lineOriginY - basePoint.Y) * dir.Y;
            var t0 = minT - baseT;
            var t1 = maxT - baseT;
            if (dashEffect is not null && lineDef.DashPattern.Count > 0)
            {
                var cycle = ComputeCycleLength(lineDef.DashPattern, hatchScale, strokeWidth);
                if (cycle > 1e-6)
                {
                    var phaseShift = (shiftAlongDir * k) % cycle;
                    t0 -= phaseShift;
                }
            }

            var p0 = new SKPoint((float)(lineOriginX + dir.X * t0), (float)(lineOriginY + dir.Y * t0));
            var p1 = new SKPoint((float)(lineOriginX + dir.X * t1), (float)(lineOriginY + dir.Y * t1));
            canvas.DrawLine(p0, p1, paint);
        }

        paint.PathEffect = null;
    }

    private static SKPathEffect? CreateHatchDashEffect(IReadOnlyList<double> dashPattern, double hatchScale, float strokeWidth)
    {
        if (dashPattern.Count == 0)
            return null;

        var intervals = new List<float>(dashPattern.Count * 2);
        foreach (var raw in dashPattern)
        {
            var len = (float)(Math.Abs(raw) * hatchScale);
            if (len < strokeWidth)
                len = strokeWidth;
            intervals.Add(len);
        }
        if (intervals.Count % 2 != 0)
            intervals.Add(strokeWidth * 2f);
        return intervals.Count >= 2 ? SKPathEffect.CreateDash(intervals.ToArray(), 0f) : null;
    }

    private static double ComputeCycleLength(IReadOnlyList<double> dashPattern, double hatchScale, float strokeWidth)
    {
        double total = 0;
        foreach (var raw in dashPattern)
            total += Math.Max(Math.Abs(raw) * hatchScale, strokeWidth);
        return total;
    }

    private static bool ShouldRenderSolid(CadTransientHatchFill hatch, double scale, double screenScale)
    {
        foreach (var line in hatch.Lines)
        {
            var angleRad = line.Angle * Math.PI / 180.0;
            var normalX = -Math.Sin(angleRad);
            var normalY = Math.Cos(angleRad);
            var spacing = Math.Abs(line.Offset.X * normalX + line.Offset.Y * normalY) * scale;
            if (spacing * screenScale < SolidLodPixelThreshold)
                return true;
        }
        return false;
    }

    private static CadVectorD Rotate(CadVectorD v, double radians)
    {
        if (Math.Abs(radians) <= 1e-12)
            return v;
        var cos = Math.Cos(radians);
        var sin = Math.Sin(radians);
        return new CadVectorD(v.X * cos - v.Y * sin, v.X * sin + v.Y * cos);
    }
}
