using Direct2dCad.Db.Cad;
using Direct2dCad.Db.Cad.Settings;
using SkiaSharp;

namespace Direct2dCad.Rendering.Skia;

internal static class SkiaBackgroundRenderer
{
    private const int MaximumGridIterations = 4096;

    public static void DrawGrid(
        SKCanvas canvas,
        SKMatrix baseMatrix,
        CadDocument document,
        CadViewport viewport,
        CadRenderOptions options,
        double coordinateScale)
    {
        var grid = document.ViewSettings.Grid;
        if (grid.Type == CadGridType.None)
            return;

        var bounds = options.DirtyWorldBounds is { IsEmpty: false } dirty
            ? dirty
            : viewport.VisibleWorldBounds;
        if (bounds.IsEmpty)
            return;

        var zoom = Math.Max(viewport.Zoom, double.Epsilon);
        var spacingX = ResolveGridSpacing(grid.SpacingX, grid.GetMinorSpacingX(), grid.MinimumScreenSpacing, grid.GetSnapSpacingX(), zoom);
        var spacingY = ResolveGridSpacing(grid.SpacingY, grid.GetMinorSpacingY(), grid.MinimumScreenSpacing, grid.GetSnapSpacingY(), zoom);
        if (spacingX <= 0 || spacingY <= 0)
            return;

        var majorX = ResolveMajorSpacing(grid.SpacingX, grid.GetMinorSpacingX(), spacingX);
        var majorY = ResolveMajorSpacing(grid.SpacingY, grid.GetMinorSpacingY(), spacingY);
        var origin = document.ViewSettings.Origin.Position;
        var scale = Math.Max(coordinateScale, 1e-6);

        var minorStrokePx = (float)Math.Max(grid.MinorLineWidth, 0.35) * (float)scale;
        var majorStrokePx = (float)Math.Max(grid.MajorLineWidth, 0.65) * (float)scale;

        using var minorPaint = new SKPaint
        {
            Color = SkiaStyleResolver.ToSKColor(grid.MinorLineColor),
            Style = SKPaintStyle.Stroke,
            StrokeWidth = minorStrokePx,
            IsAntialias = options.IsAntialiasingEnabled
        };
        using var majorPaint = new SKPaint
        {
            Color = SkiaStyleResolver.ToSKColor(grid.MajorLineColor),
            Style = SKPaintStyle.Stroke,
            StrokeWidth = majorStrokePx,
            IsAntialias = options.IsAntialiasingEnabled
        };

        var startIdxX = (long)Math.Floor((bounds.MinX - origin.X) / spacingX);
        var endIdxX = (long)Math.Ceiling((bounds.MaxX - origin.X) / spacingX);
        var startIdxY = (long)Math.Floor((bounds.MinY - origin.Y) / spacingY);
        var endIdxY = (long)Math.Ceiling((bounds.MaxY - origin.Y) / spacingY);

        var stepX = ComputeStride(endIdxX - startIdxX, MaximumGridIterations);
        var stepY = ComputeStride(endIdxY - startIdxY, MaximumGridIterations);

        // Draw in canvas-local coordinates (preserving the host control's baseMatrix offset and DPI scale)
        // so grid lines remain crisp and never suffer float32 cancellation at far coordinates.
        canvas.Save();
        canvas.SetMatrix(baseMatrix);
        try
        {
            var viewWidthPx = (float)(viewport.ViewWidth * scale);
            var viewHeightPx = (float)(viewport.ViewHeight * scale);

            if (grid.Type == CadGridType.Lines)
            {
                for (var ix = startIdxX; ix <= endIdxX; ix += stepX)
                {
                    var wx = origin.X + ix * spacingX;
                    var sx = (float)((wx * zoom + viewport.Offset.X) * scale);
                    if (sx < -2 || sx > viewWidthPx + 2)
                        continue;
                    var isMajor = IsMajorLine(wx - origin.X, majorX, spacingX);
                    canvas.DrawLine(sx, 0, sx, viewHeightPx, isMajor ? majorPaint : minorPaint);
                }

                for (var iy = startIdxY; iy <= endIdxY; iy += stepY)
                {
                    var wy = origin.Y + iy * spacingY;
                    var sy = (float)((viewport.Offset.Y - wy * zoom) * scale);
                    if (sy < -2 || sy > viewHeightPx + 2)
                        continue;
                    var isMajor = IsMajorLine(wy - origin.Y, majorY, spacingY);
                    canvas.DrawLine(0, sy, viewWidthPx, sy, isMajor ? majorPaint : minorPaint);
                }
            }
            else
            {
                // Dots or Crosses
                var countX = Math.Max(1, (endIdxX - startIdxX) / stepX + 1);
                var countY = Math.Max(1, (endIdxY - startIdxY) / stepY + 1);
                if (countX * countY > 65_536)
                {
                    var factor = (long)Math.Ceiling(Math.Sqrt((double)(countX * countY) / 65_536.0));
                    stepX *= factor;
                    stepY *= factor;
                }

                var isDots = grid.Type == CadGridType.Dots;
                if (isDots)
                {
                    minorPaint.Style = SKPaintStyle.Fill;
                    majorPaint.Style = SKPaintStyle.Fill;
                }

                var minorHalf = isDots ? (float)(0.85 * scale) : (float)(2.5 * scale);
                var majorHalf = isDots ? (float)(1.35 * scale) : (float)(4.0 * scale);

                for (var ix = startIdxX; ix <= endIdxX; ix += stepX)
                {
                    var wx = origin.X + ix * spacingX;
                    var sx = (float)((wx * zoom + viewport.Offset.X) * scale);
                    if (sx < -6 || sx > viewWidthPx + 6)
                        continue;
                    var majorCol = IsMajorLine(wx - origin.X, majorX, spacingX);

                    for (var iy = startIdxY; iy <= endIdxY; iy += stepY)
                    {
                        var wy = origin.Y + iy * spacingY;
                        var sy = (float)((viewport.Offset.Y - wy * zoom) * scale);
                        if (sy < -6 || sy > viewHeightPx + 6)
                            continue;
                        var isMajor = majorCol && IsMajorLine(wy - origin.Y, majorY, spacingY);
                        var paint = isMajor ? majorPaint : minorPaint;
                        var half = isMajor ? majorHalf : minorHalf;
                        if (isDots)
                        {
                            canvas.DrawRect(sx - half, sy - half, half * 2f, half * 2f, paint);
                        }
                        else
                        {
                            canvas.DrawLine(sx - half, sy, sx + half, sy, paint);
                            canvas.DrawLine(sx, sy - half, sx, sy + half, paint);
                        }
                    }
                }
            }
        }
        finally
        {
            canvas.Restore();
        }
    }

    public static void DrawOrigin(
        SKCanvas canvas,
        SKMatrix baseMatrix,
        CadDocument document,
        CadViewport viewport,
        CadRenderOptions options,
        double coordinateScale)
    {
        var origin = document.ViewSettings.Origin;
        if (origin.DisplayType == CadOriginDisplayType.None)
            return;

        var scale = Math.Max(coordinateScale, 1e-6);
        var screen = viewport.WorldToScreen(origin.Position);
        var sx = (float)(screen.X * scale);
        var sy = (float)(screen.Y * scale);
        var viewW = (float)(viewport.ViewWidth * scale);
        var viewH = (float)(viewport.ViewHeight * scale);
        var strokePx = (float)(Math.Max(origin.StrokeWidth, 0.5) * scale);

        using var paint = new SKPaint
        {
            Color = SkiaStyleResolver.ToSKColor(origin.Color),
            Style = SKPaintStyle.Stroke,
            StrokeWidth = strokePx,
            IsAntialias = options.IsAntialiasingEnabled
        };

        using var dash = CreateOriginDashEffect(origin.LinePattern, strokePx);
        paint.PathEffect = dash;

        canvas.Save();
        canvas.SetMatrix(baseMatrix);
        try
        {
            if (origin.DisplayType is CadOriginDisplayType.Axes or CadOriginDisplayType.AxesAndMarker)
            {
                if (sy >= -16 && sy <= viewH + 16)
                    canvas.DrawLine(0, sy, viewW, sy, paint);
                if (sx >= -16 && sx <= viewW + 16)
                    canvas.DrawLine(sx, 0, sx, viewH, paint);
            }

            if (origin.DisplayType is CadOriginDisplayType.Marker or CadOriginDisplayType.AxesAndMarker)
            {
                paint.PathEffect = null;
                var half = (float)(Math.Max(origin.Size, 4.0) * 0.5 * scale);
                if (sx >= -half - 4 && sx <= viewW + half + 4 && sy >= -half - 4 && sy <= viewH + half + 4)
                {
                    switch (origin.MarkerType)
                    {
                        case CadOriginMarkerType.Cross:
                            canvas.DrawLine(sx - half, sy, sx + half, sy, paint);
                            canvas.DrawLine(sx, sy - half, sx, sy + half, paint);
                            break;
                        case CadOriginMarkerType.X:
                            canvas.DrawLine(sx - half, sy - half, sx + half, sy + half, paint);
                            canvas.DrawLine(sx - half, sy + half, sx + half, sy - half, paint);
                            break;
                        case CadOriginMarkerType.Square:
                            canvas.DrawRect(sx - half, sy - half, half * 2f, half * 2f, paint);
                            break;
                        default:
                            canvas.DrawCircle(sx, sy, half, paint);
                            break;
                    }
                }
            }
        }
        finally
        {
            canvas.Restore();
        }
    }

    private static SKPathEffect? CreateOriginDashEffect(CadOriginLinePattern pattern, float strokePx)
    {
        var w = Math.Max(strokePx, 1f);
        return pattern switch
        {
            CadOriginLinePattern.Dash => SKPathEffect.CreateDash([6f * w, 3f * w], 0f),
            CadOriginLinePattern.Dot => SKPathEffect.CreateDash([1.5f * w, 3f * w], 0f),
            CadOriginLinePattern.DashDot => SKPathEffect.CreateDash([6f * w, 3f * w, 1.5f * w, 3f * w], 0f),
            _ => null
        };
    }

    private static double ResolveGridSpacing(double major, double minor, double minScreenSpacing, double snapSpacing, double zoom)
    {
        var baseSpacing = minor > 0 && double.IsFinite(minor) ? minor : (snapSpacing > 0 ? snapSpacing : major);
        if (!(baseSpacing > 0) || !double.IsFinite(baseSpacing))
            return 0;

        var minPixels = Math.Max(minScreenSpacing, 6.0);
        var spacing = baseSpacing;
        var guard = 0;
        while (spacing * zoom < minPixels && guard++ < 32)
        {
            if (major > spacing && spacing * 2.0 >= major)
                spacing = major;
            else
                spacing *= 2.0;
        }
        return spacing;
    }

    private static double ResolveMajorSpacing(double major, double minor, double activeSpacing)
    {
        if (major > activeSpacing && double.IsFinite(major))
            return major;
        var ratio = minor > 0 && major > minor ? Math.Max(2.0, Math.Round(major / minor)) : 10.0;
        return activeSpacing * ratio;
    }

    private static bool IsMajorLine(double deltaFromOrigin, double majorSpacing, double activeSpacing)
    {
        if (!(majorSpacing > 0))
            return false;
        var remainder = Math.Abs(deltaFromOrigin % majorSpacing);
        var tolerance = activeSpacing * 0.05;
        return remainder <= tolerance || Math.Abs(majorSpacing - remainder) <= tolerance;
    }

    private static long ComputeStride(long span, int maxIterations) =>
        span <= maxIterations ? 1 : (span / maxIterations) + 1;
}
