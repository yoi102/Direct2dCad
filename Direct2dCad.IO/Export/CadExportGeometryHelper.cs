using System.Globalization;
using Direct2dCad.Db;
using Direct2dCad.Db.Cad;
using Direct2dCad.Db.Data.Entities;
using Direct2dCad.Db.Data.Styles;
using Direct2dCad.Db.Data.Styles.FillStyles;
using Direct2dCad.Db.Geometry;

namespace Direct2dCad.IO.Export;

internal readonly record struct CadExportCubic(CadPointD P0, CadPointD P1, CadPointD P2, CadPointD P3);

internal readonly record struct CadExportAppearance(
    CadColor StrokeColor,
    double StrokeWidthMm,
    double[] DashPatternMm,
    CadStrokeCap StrokeCap,
    CadStrokeLineJoin StrokeJoin,
    CadColor? SolidFillColor,
    CadHatchFillStyle? HatchFill,
    CadGradientFillStyle? GradientFill,
    double Opacity);

internal static class CadExportGeometryHelper
{
    public const int MaxBlockDepth = 32;

    public static async Task WriteAtomicallyAsync(
        string destinationPath,
        Action<Stream> write,
        CadFileRevision? expectedDestination,
        CancellationToken token)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(destinationPath);
        ArgumentNullException.ThrowIfNull(write);
        var fullPath = Path.GetFullPath(destinationPath);
        var directory = Path.GetDirectoryName(fullPath);
        if (!string.IsNullOrEmpty(directory))
            Directory.CreateDirectory(directory);
        var tempPath = Path.Combine(directory ?? ".", $".{Path.GetFileName(fullPath)}.{Guid.NewGuid():N}.tmp");
        try
        {
            await Task.Run(() =>
            {
                token.ThrowIfCancellationRequested();
                using (var stream = new FileStream(tempPath, FileMode.CreateNew, FileAccess.Write, FileShare.None, 64 * 1024))
                {
                    write(stream);
                    stream.Flush(flushToDisk: true);
                }
                token.ThrowIfCancellationRequested();
                expectedDestination?.Verify();
                File.Move(tempPath, fullPath, overwrite: true);
            }, token).ConfigureAwait(false);
        }
        finally
        {
            try
            {
                if (File.Exists(tempPath))
                    File.Delete(tempPath);
            }
            catch
            {
                // Best-effort cleanup of temp file.
            }
        }
    }

    public static CadMatrixD CreateLayoutViewportTransform(CadLayoutViewport viewport)
    {
        var center = viewport.Bounds.Center;
        return CadMatrixD.CreateTranslation(-viewport.ModelCenter.X, -viewport.ModelCenter.Y) *
               CadMatrixD.CreateRotation(viewport.RotationRadians) *
               CadMatrixD.CreateScale(viewport.Scale, viewport.Scale) *
               CadMatrixD.CreateTranslation(center.X, center.Y);
    }

    public static CadRectD ComputeContentBounds(CadDocument document, BlockId blockId)
    {
        var bounds = CadRectD.Empty;
        foreach (var entity in document.GetEntitiesInBlock(blockId))
        {
            if (entity.IsErased || !entity.IsVisible)
                continue;
            if (document.TryGetLayer(entity.LayerId, out var layer) && layer is { IsVisible: false })
                continue;
            var entityBounds = entity.Bounds;
            if (!entityBounds.IsEmpty &&
                double.IsFinite(entityBounds.MinX) && double.IsFinite(entityBounds.MinY) &&
                double.IsFinite(entityBounds.MaxX) && double.IsFinite(entityBounds.MaxY))
            {
                bounds = bounds.Union(entityBounds);
            }
        }
        return bounds;
    }

    public static List<CadEntity> OrderEntities(CadDocument document, BlockId blockId)
    {
        var priority = document.DocumentSettings.LayerDrawingPriority;
        var list = new List<CadEntity>();
        foreach (var entity in document.GetEntitiesInBlock(blockId))
        {
            if (entity.IsErased || !entity.IsVisible)
                continue;
            if (document.TryGetLayer(entity.LayerId, out var layer) && layer is { IsVisible: false })
                continue;
            list.Add(entity);
        }
        // Bottom-to-top paint order: lower layer priority first, then lower ZIndex, then insertion order.
        list.Sort((a, b) =>
        {
            var p = priority.GetPriority(a.LayerId).CompareTo(priority.GetPriority(b.LayerId));
            if (p != 0)
                return p;
            var z = a.ZIndex.CompareTo(b.ZIndex);
            if (z != 0)
                return z;
            return document.GetEntityInsertionIndex(a.Id).CompareTo(document.GetEntityInsertionIndex(b.Id));
        });
        return list;
    }

    public static CadExportAppearance ResolveAppearance(
        CadDocument document,
        CadEntity entity,
        CadColor? byBlockColor,
        double scaleHint)
    {
        var layer = document.TryGetLayer(entity.LayerId, out var foundLayer) && foundLayer is not null
            ? foundLayer
            : document.GetLayer(LayerId.Default);

        CadGraphicStyle? graphicStyle = null;
        if (entity is ICadGraphicStyledEntity styled && styled.GraphicStyleId is { } gsId &&
            document.TryGetStyle(gsId, out var styleObj) && styleObj is CadGraphicStyle gs)
        {
            graphicStyle = gs;
        }

        var strokeColor = entity.ColorSource switch
        {
            CadColorSource.ByBlock => byBlockColor ?? layer.Color,
            CadColorSource.Explicit when graphicStyle is not null => graphicStyle.StrokeColor,
            _ => layer.Color
        };

        var rawWeight = entity.UseLayerLineWeight
            ? layer.LineWeight.Value
            : entity.LineWeight?.Value ?? graphicStyle?.LineWeight.Value ?? layer.LineWeight.Value;
        var strokeWidth = Math.Max(0.05, rawWeight * Math.Max(0.01, scaleHint));

        var dashPattern = ResolveDashPattern(document, entity, graphicStyle, layer, strokeWidth);

        CadColor? solidFill = null;
        CadHatchFillStyle? hatchFill = null;
        CadGradientFillStyle? gradientFill = null;
        if (entity is ICadFillStyledEntity fillable && fillable.FillStyleId is { } fillId &&
            document.TryGetStyle(fillId, out var fillObj))
        {
            if (fillObj is CadGradientFillStyle gradient)
            {
                if (gradient.IsSolid && gradient.Stops.Count > 0)
                    solidFill = gradient.Stops[0].Color;
                else
                    gradientFill = gradient;
            }
            else if (fillObj is CadHatchFillStyle hatch)
            {
                hatchFill = hatch;
            }
        }

        var opacity = entity is CadImage img ? img.Opacity : entity is CadOleObject ole ? ole.Opacity : 1.0;
        return new CadExportAppearance(
            strokeColor,
            strokeWidth,
            dashPattern,
            entity.StrokeStyle.StartCap,
            entity.StrokeStyle.LineJoin,
            solidFill,
            hatchFill,
            gradientFill,
            Math.Clamp(opacity, 0.0, 1.0));
    }

    private static double[] ResolveDashPattern(
        CadDocument document,
        CadEntity entity,
        CadGraphicStyle? graphicStyle,
        CadLayer layer,
        double strokeWidth)
    {
        var strokeStyle = entity.StrokeStyle;
        if (strokeStyle.DashStyle != CadStrokeDashStyle.Solid)
        {
            var unit = Math.Max(0.4, strokeWidth * 2.5);
            return strokeStyle.DashStyle switch
            {
                CadStrokeDashStyle.Dash => [4 * unit, 2 * unit],
                CadStrokeDashStyle.Dot => [unit, 2 * unit],
                CadStrokeDashStyle.DashDot => [4 * unit, 2 * unit, unit, 2 * unit],
                CadStrokeDashStyle.DashDotDot => [4 * unit, 2 * unit, unit, 2 * unit, unit, 2 * unit],
                _ => []
            };
        }

        var lineTypeId = graphicStyle?.LineTypeId ??
            (layer.DefaultGraphicStyleId is { } layerGsId &&
             document.TryGetStyle(layerGsId, out var layerStyleObj) &&
             layerStyleObj is CadGraphicStyle layerGs
                ? layerGs.LineTypeId
                : LineTypeId.Continuous);
        if (!lineTypeId.Equals(LineTypeId.Continuous) &&
            document.LineTypes.TryGetValue(lineTypeId, out var lt) &&
            !lt.IsContinuous)
        {
            var result = new List<double>(lt.DashPattern.Count);
            foreach (var v in lt.DashPattern)
                result.Add(Math.Max(0.1, Math.Abs(v)));
            return result.ToArray();
        }
        return [];
    }

    public static List<CadExportCubic> ApproximatePrimitiveAsCubics(CadPlanarPrimitive primitive, CadMatrixD transform)
    {
        var result = new List<CadExportCubic>();
        if (primitive.IsLine)
        {
            var p0 = transform.TransformPoint(primitive.Start);
            var p3 = transform.TransformPoint(primitive.End);
            var p1 = new CadPointD(p0.X + (p3.X - p0.X) / 3.0, p0.Y + (p3.Y - p0.Y) / 3.0);
            var p2 = new CadPointD(p0.X + 2.0 * (p3.X - p0.X) / 3.0, p0.Y + 2.0 * (p3.Y - p0.Y) / 3.0);
            result.Add(new CadExportCubic(p0, p1, p2, p3));
            return result;
        }

        var rx = primitive.IsEllipse ? primitive.RadiusX : primitive.Radius;
        var ry = primitive.IsEllipse ? primitive.RadiusY : primitive.Radius;
        var rot = primitive.IsEllipse ? primitive.Rotation : 0.0;
        var sweep = primitive.Sweep;
        var segments = Math.Max(1, (int)Math.Ceiling(Math.Abs(sweep) / (Math.PI * 0.5)));
        var step = sweep / segments;
        var cosR = Math.Cos(rot);
        var sinR = Math.Sin(rot);

        CadPointD EvalLocal(double t)
        {
            var lx = rx * Math.Cos(t);
            var ly = ry * Math.Sin(t);
            return new CadPointD(
                primitive.Center.X + lx * cosR - ly * sinR,
                primitive.Center.Y + lx * sinR + ly * cosR);
        }

        CadVectorD DerivLocal(double t)
        {
            var dx = -rx * Math.Sin(t);
            var dy = ry * Math.Cos(t);
            return new CadVectorD(
                dx * cosR - dy * sinR,
                dx * sinR + dy * cosR);
        }

        var alpha = (4.0 / 3.0) * Math.Tan(step * 0.25);
        for (var i = 0; i < segments; i++)
        {
            var t0 = primitive.StartAngle + i * step;
            var t1 = t0 + step;
            var q0 = EvalLocal(t0);
            var q3 = EvalLocal(t1);
            var d0 = DerivLocal(t0);
            var d1 = DerivLocal(t1);
            var q1 = new CadPointD(q0.X + alpha * d0.X, q0.Y + alpha * d0.Y);
            var q2 = new CadPointD(q3.X - alpha * d1.X, q3.Y - alpha * d1.Y);
            result.Add(new CadExportCubic(
                transform.TransformPoint(q0),
                transform.TransformPoint(q1),
                transform.TransformPoint(q2),
                transform.TransformPoint(q3)));
        }
        return result;
    }

    public static List<(CadPointD Start, CadPointD End)> BuildHatchPatternSegments(
        CadRectD localBounds,
        CadHatchPatternDefinition pattern,
        double scale,
        double angleRadians,
        int maxLinesPerFamily = 400)
    {
        var segments = new List<(CadPointD, CadPointD)>();
        if (localBounds.IsEmpty || scale <= 0)
            return segments;

        var diag = Math.Sqrt(localBounds.Width * localBounds.Width + localBounds.Height * localBounds.Height);
        if (diag <= 1e-6)
            return segments;
        var center = localBounds.Center;
        var halfExtent = diag * 0.75;

        foreach (var line in pattern.Lines)
        {
            var theta = line.Angle * Math.PI / 180.0 + angleRadians;
            var dir = new CadVectorD(Math.Cos(theta), Math.Sin(theta));
            var normal = new CadVectorD(-dir.Y, dir.X);

            var cosA = Math.Cos(angleRadians);
            var sinA = Math.Sin(angleRadians);
            var offX = line.Offset.X * scale;
            var offY = line.Offset.Y * scale;
            var rotOff = new CadVectorD(offX * cosA - offY * sinA, offX * sinA + offY * cosA);
            var spacing = Math.Abs(rotOff.X * normal.X + rotOff.Y * normal.Y);
            if (spacing <= 1e-5)
                continue;

            var minSpacing = diag / maxLinesPerFamily;
            if (spacing < minSpacing)
                spacing = minSpacing;

            var origX = line.Origin.X * scale;
            var origY = line.Origin.Y * scale;
            var baseOrigin = new CadPointD(origX * cosA - origY * sinA, origX * sinA + origY * cosA);

            var relCenter = new CadVectorD(center.X - baseOrigin.X, center.Y - baseOrigin.Y);
            var centerProj = relCenter.X * normal.X + relCenter.Y * normal.Y;
            // Line numbers stay doubles. Far from the pattern origin they exceed int: the cast saturated, the first and
            // last line became the same int, and the loop counter then wrapped around instead of ending.
            var first = Math.Floor((centerProj - halfExtent) / spacing);
            var last = Math.Ceiling((centerProj + halfExtent) / spacing);
            if (!double.IsFinite(first) || !double.IsFinite(last))
                continue;
            if (last - first > maxLinesPerFamily)
            {
                var mid = Math.Truncate((first + last) / 2);
                first = mid - maxLinesPerFamily / 2;
                last = mid + maxLinesPerFamily / 2;
            }

            var lineCount = (int)(last - first);
            for (var k = 0; k <= lineCount; k++)
            {
                var offset = (first + k) * spacing;
                var lineOrigin = new CadPointD(
                    baseOrigin.X + normal.X * offset,
                    baseOrigin.Y + normal.Y * offset);
                var alongCenter = (center.X - lineOrigin.X) * dir.X + (center.Y - lineOrigin.Y) * dir.Y;
                var p0 = new CadPointD(
                    lineOrigin.X + dir.X * (alongCenter - halfExtent),
                    lineOrigin.Y + dir.Y * (alongCenter - halfExtent));
                var p1 = new CadPointD(
                    lineOrigin.X + dir.X * (alongCenter + halfExtent),
                    lineOrigin.Y + dir.Y * (alongCenter + halfExtent));
                segments.Add((p0, p1));
            }
        }
        return segments;
    }

    public static string FormatNumber(double value)
    {
        if (!double.IsFinite(value) || Math.Abs(value) < 1e-9)
            return "0";
        return Math.Round(value, 4).ToString("0.####", CultureInfo.InvariantCulture);
    }

    public static string ToHexRgb(CadColor color) => $"#{color.R:X2}{color.G:X2}{color.B:X2}";

    public static double EstimateMatrixScale(CadMatrixD matrix)
    {
        var sx = Math.Sqrt(matrix.M11 * matrix.M11 + matrix.M12 * matrix.M12);
        var sy = Math.Sqrt(matrix.M21 * matrix.M21 + matrix.M22 * matrix.M22);
        return (sx + sy) * 0.5;
    }
}
