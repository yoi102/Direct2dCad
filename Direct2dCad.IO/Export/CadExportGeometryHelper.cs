using System.Globalization;
using Direct2dCad.Db;
using Direct2dCad.Db.Cad;
using Direct2dCad.Db.Data.Entities;
using Direct2dCad.Db.Data.Styles;
using Direct2dCad.Db.Data.Styles.FillStyles;
using Direct2dCad.Db.Geometry;

namespace Direct2dCad.IO.Export;

internal readonly record struct CadExportCubic(CadPointD P0, CadPointD P1, CadPointD P2, CadPointD P3);

/// <summary>
/// What a block reference passes to the entities inside it: the layer that entities on layer "0" take, and the
/// colour ByBlock entities take. Same rules as the screen and the print page,
/// which both draw through Direct2DBlockReferenceStyleResolver.
/// </summary>
internal readonly record struct CadExportBlockStyle(CadLayer EffectiveLayer, CadColor ReferenceColor);

/// <summary>
/// How an entity is drawn, in output units (paper millimetres; model-space units are taken as millimetres).
/// </summary>
internal readonly record struct CadExportAppearance(
    CadLayer EffectiveLayer,
    CadColor StrokeColor,
    double StrokeWidthMm,
    double[] DashPatternMm,
    CadStrokeCap StrokeCap,
    CadStrokeLineJoin StrokeJoin,
    CadColor? SolidFillColor,
    CadHatchFillStyle? HatchFill,
    CadGradientFillStyle? GradientFill,
    double Opacity);

/// <summary>One family of parallel hatch lines; every segment starts at the beginning of the dash cycle.</summary>
internal sealed class CadExportHatchFamily(CadVectorD direction, double[] dashes, double phase, int capacity = 0)
{
    /// <summary>Unit direction of the lines, in the hatched entity's own coordinates.</summary>
    public CadVectorD Direction { get; } = direction;

    /// <summary>Dash, gap, dash, gap... lengths in entity units (even count, a dot is a zero dash); empty when solid.</summary>
    public double[] Dashes { get; } = dashes;

    /// <summary>How far into <see cref="Dashes"/> each segment starts, in entity units.</summary>
    public double Phase { get; } = phase;

    public List<(CadPointD Start, CadPointD End)> Segments { get; } = new(capacity);
}

/// <summary>One line of a text entity: its glyph space (x along the baseline, y up, one unit = one drawing unit).</summary>
internal readonly record struct CadExportTextLine(string Text, CadMatrixD GlyphToOwner);

internal sealed record CadExportTextLayout(
    string FontFamily,
    bool IsBold,
    bool IsItalic,
    double FontSize,
    IReadOnlyList<CadExportTextLine> Lines);

internal static class CadExportGeometryHelper
{
    public const int MaxBlockDepth = 32;

    /// <summary>Total hatch segments emitted per exported SVG document or PDF page (matches Direct2D print budget).</summary>
    public const int MaximumExportHatchLines = 524_288;

    /// <summary>Lines drawn per line family of one hatch; a denser family keeps every n-th line.</summary>
    public const int MaximumLinesPerHatchFamily = 400;

    /// <summary>Maximum expanded block references per exported SVG document or PDF page (matches DXF/native limits).</summary>
    public const long MaximumExpandedBlockInstances = 1_000_000;

    /// <summary>
    /// Hatch lines are one DIP wide (Direct2DHatchRenderer): one pixel on a 96 DPI screen, and 1/96 inch on paper on the
    /// print page, which the same Direct2D renderer records in DIPs (Direct2DVectorPage). Print is the reference.
    /// </summary>
    public const double HatchStrokeWidthMm = 25.4 / 96.0;

    /// <summary>The font the screen and print fall back to when a text has no style (Direct2DTextServices).</summary>
    public const string DefaultFontFamily = "Meiryo";

    // Baseline below the top of a text line, as a share of the line height. The screen measures the real font;
    // the exporters cannot, so this sits between Meiryo (0.71), MS Gothic (0.86) and Arial (0.79).
    private const double BaselineShareOfLineHeight = 0.76;

    // Line height of unmeasured text, in text heights: Meiryo's 1.5 em at CadText.FontSizeScale.
    private const double UnmeasuredLineHeightFactor = 1.5 * CadText.FontSizeScale;

    private const double MaximumObliqueRadians = 85.0 * Math.PI / 180.0;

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

    /// <summary>A layer whose content is drawn: visible and not frozen, as on screen and in print.</summary>
    public static bool IsShown(CadLayer layer) => layer is { IsVisible: true, IsFrozen: false };

    /// <summary>
    /// Bounds of what is drawn in a space: visible entities on visible, thawed layers. Block references count
    /// with their whole bounds.
    /// </summary>
    public static CadRectD ComputeContentBounds(CadDocument document, BlockId blockId)
    {
        var bounds = CadRectD.Empty;
        foreach (var entity in document.GetEntitiesInBlock(blockId))
        {
            if (entity.IsErased || !entity.IsVisible)
                continue;
            if (!document.TryGetLayer(entity.LayerId, out var layer) || layer is null || !IsShown(layer))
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

    /// <summary>
    /// The block's entities in paint order (bottom to top): layer priority, then ZIndex, then insertion order, as
    /// the screen and print draw them. Erased entities are left out; visibility depends on the block reference an
    /// entity is drawn through, so it is decided per draw by <see cref="TryResolveAppearance"/>.
    /// </summary>
    public static CadEntity[] OrderEntities(CadDocument document, BlockId blockId)
    {
        if (!document.TryGetBlock(blockId, out var block) || block is null)
            return [];
        var priority = document.DocumentSettings.LayerDrawingPriority;
        var keys = new List<(int Priority, int ZIndex, int Index)>(block.EntityIds.Count);
        var entities = new List<CadEntity>(block.EntityIds.Count);
        for (var index = 0; index < block.EntityIds.Count; index++)
        {
            if (!document.TryGetEntity(block.EntityIds[index], out var entity) || entity is null || entity.IsErased)
                continue;
            keys.Add((priority.GetPriority(entity.LayerId), entity.ZIndex, index));
            entities.Add(entity);
        }

        var keyArray = keys.ToArray();
        var entityArray = entities.ToArray();
        Array.Sort(keyArray, entityArray);
        return entityArray;
    }

    public static bool TryResolveBlockStyle(
        CadDocument document,
        CadBlockReference reference,
        CadExportBlockStyle? parentStyle,
        out CadExportBlockStyle style)
    {
        var effectiveLayer = ResolveEffectiveLayer(document, reference.LayerId, parentStyle);
        if (effectiveLayer is null || reference.IsErased || !reference.IsVisible || !IsShown(effectiveLayer))
        {
            style = default;
            return false;
        }

        var graphic = ResolveGraphicStyle(document, reference, effectiveLayer);
        var layerColor = ResolveLayerColor(document, effectiveLayer);
        var referenceColor = reference.ColorSource switch
        {
            CadColorSource.Explicit => graphic?.StrokeColor ?? layerColor,
            CadColorSource.ByBlock when parentStyle is { } parent => parent.ReferenceColor,
            _ => layerColor
        };
        style = new CadExportBlockStyle(effectiveLayer, referenceColor);
        return true;
    }

    /// <summary>
    /// Resolves how <paramref name="entity"/> is drawn through <paramref name="ownerToOutput"/>, or returns false
    /// when it is not drawn at all (hidden, or its effective layer is hidden or frozen). Mirrors the
    /// print page (Direct2DVectorPage): line weights stay constant on paper whatever the block or viewport scale, while
    /// line-type dashes are drawing lengths and scale with the transform.
    /// </summary>
    public static bool TryResolveAppearance(
        CadDocument document,
        CadEntity entity,
        CadExportBlockStyle? blockStyle,
        CadMatrixD ownerToOutput,
        out CadExportAppearance appearance)
    {
        var layer = ResolveEffectiveLayer(document, entity.LayerId, blockStyle);
        if (layer is null || entity.IsErased || !entity.IsVisible || !IsShown(layer))
        {
            appearance = default;
            return false;
        }

        var graphic = ResolveGraphicStyle(document, entity, layer);
        var strokeColor = entity.ColorSource switch
        {
            CadColorSource.ByBlock when blockStyle is { } block => block.ReferenceColor,
            CadColorSource.ByLayer => ResolveLayerColor(document, layer),
            _ => graphic?.StrokeColor ?? ResolveLayerColor(document, layer)
        };
        var strokeWidth = Math.Max(ResolveLineWeight(entity, layer, graphic), 0.01);
        var lineType = graphic is not null && document.LineTypes.TryGetValue(graphic.LineTypeId, out var resolvedLineType)
            ? resolvedLineType
            : null;
        // Only the kinds the screen and the print page dash (Direct2DResourceCache.UsesStrokeStyle): a dimension drawn
        // solid there was dashed here by its layer's line type, and EXPLODE cannot keep such dashes in step.
        var dashPattern = DrawsDashes(entity)
            ? ResolveDashPattern(entity.StrokeStyle, lineType, strokeWidth, ResolveMaximumScale(ownerToOutput))
            : Array.Empty<double>();

        CadColor? solidFill = null;
        CadHatchFillStyle? hatchFill = null;
        CadGradientFillStyle? gradientFill = null;
        if (entity.GetEffectiveFillStyleId() is { } fillId && document.TryGetStyle(fillId, out var fillObj))
        {
            if (fillObj is CadGradientFillStyle gradient)
            {
                if (gradient.IsSolid && gradient.Stops.Count > 0)
                    solidFill = gradient.Stops[0].Color;
                else if (gradient.Stops.Count > 0)
                    gradientFill = gradient;
            }
            else if (fillObj is CadHatchFillStyle hatch)
            {
                hatchFill = hatch;
            }
        }

        var opacity = entity is CadImage img ? img.Opacity : entity is CadOleObject ole ? ole.Opacity : 1.0;
        appearance = new CadExportAppearance(
            layer,
            strokeColor,
            strokeWidth,
            dashPattern,
            entity.StrokeStyle.StartCap,
            entity.StrokeStyle.LineJoin,
            solidFill,
            hatchFill,
            gradientFill,
            double.IsFinite(opacity) ? Math.Clamp(opacity, 0.0, 1.0) : 1.0);
        return true;
    }

    public static double ResolveMaximumScale(CadMatrixD matrix)
    {
        var scaleX = Math.Sqrt(matrix.M11 * matrix.M11 + matrix.M12 * matrix.M12);
        var scaleY = Math.Sqrt(matrix.M21 * matrix.M21 + matrix.M22 * matrix.M22);
        var scale = Math.Max(scaleX, scaleY);
        return double.IsFinite(scale) && scale > double.Epsilon ? scale : double.Epsilon;
    }

    private static CadLayer? ResolveEffectiveLayer(CadDocument document, LayerId layerId, CadExportBlockStyle? blockStyle)
    {
        if (layerId.Equals(LayerId.Default) && blockStyle is { } containingBlock)
            return containingBlock.EffectiveLayer;
        return document.TryGetLayer(layerId, out var layer) ? layer : null;
    }

    private static CadGraphicStyle? ResolveGraphicStyle(CadDocument document, CadEntity entity, CadLayer layer)
    {
        var styleId = entity.GetGraphicStyleId() ?? layer.DefaultGraphicStyleId;
        return styleId is { } id && document.TryGetStyle(id, out var style) && style is CadGraphicStyle graphic
            ? graphic
            : null;
    }

    private static CadColor ResolveLayerColor(CadDocument document, CadLayer layer)
    {
        return layer.DefaultGraphicStyleId is { } styleId &&
               document.TryGetStyle(styleId, out var style) &&
               style is CadGraphicStyle graphic
            ? graphic.StrokeColor
            : layer.Color;
    }

    private static double ResolveLineWeight(CadEntity entity, CadLayer layer, CadGraphicStyle? graphic)
    {
        var weight = entity.UseLayerLineWeight
            ? layer.LineWeight
            : entity.LineWeight is { IsByLayer: false } entityWeight
                ? entityWeight
                : graphic?.LineWeight is { IsByLayer: false } styleWeight
                    ? styleWeight
                    : layer.LineWeight;
        return weight.IsByLayer || weight.Value <= 0 ? CadLineWeight.Default.Value : weight.Value;
    }

    private static bool DrawsDashes(CadEntity entity) =>
        entity is CadLine or CadCircle or CadEllipse or CadEllipseArc or CadRectangle or CadArc or CadPolyline or
            CadSpline or CadCompositePath or CadRegion or CadShapeText;

    private static double[] ResolveDashPattern(
        CadStrokeStyle strokeStyle,
        CadLineTypeDefinition? lineType,
        double strokeWidth,
        double ownerScale)
    {
        // A line type is a drawing length, so it scales with blocks and viewports. Match Direct2D's
        // GetLineTypeStrokeStyle: under flat dash caps a dot or short dash expands to one pen width
        // taken from the following gap, and SVG/PDF's start-cap extension is compensated the same way
        // as built-in stroke dash styles below.
        if (lineType is { IsContinuous: false })
        {
            var raw = new double[lineType.DashPattern.Count];
            for (var i = 0; i < raw.Length; i++)
                raw[i] = Math.Max(Math.Abs(lineType.DashPattern[i]) * ownerScale, 0.001 * strokeWidth);
            var paired = EvenDashArray(raw);
            var customDashCapExtends = strokeStyle.DashCap != CadStrokeCap.Flat;
            var customExportCapExtends = strokeStyle.StartCap is CadStrokeCap.Round or CadStrokeCap.Square;
            var result = new double[paired.Length];
            var floor = 0.001 * strokeWidth;
            for (var i = 0; i < paired.Length; i += 2)
            {
                var dash = paired[i];
                var gap = paired[i + 1];
                var drawnDash = customDashCapExtends ? dash + strokeWidth : Math.Max(dash, strokeWidth);
                var drawnGap = Math.Max(dash + gap - drawnDash, floor);
                result[i] = Math.Max(customExportCapExtends ? drawnDash - strokeWidth : drawnDash, floor);
                result[i + 1] = Math.Max(customExportCapExtends ? drawnGap + strokeWidth : drawnGap, floor);
            }
            return result;
        }

        // Stroke dash styles are Direct2D's own (Direct2DStyleResourceCache.ToD2DDashStyle), in pen widths: dashes 2
        // long with gaps of 2, dots 0 long. As the screen and print page draw them, a flat dash cap draws a dot 1 long
        // out of the gap after it, and any other dash cap adds half a pen to both ends of every dash (measured on the
        // print page). SVG and PDF put their one cap, the start cap, on every dash, so the lengths written are the
        // ones that cap draws at the same length. The removed WPF print renderer drew dashes 4 on 2 off.
        double[] nominal = strokeStyle.DashStyle switch
        {
            CadStrokeDashStyle.Dash => [2, 2],
            CadStrokeDashStyle.Dot => [0, 2],
            CadStrokeDashStyle.DashDot => [2, 2, 0, 2],
            CadStrokeDashStyle.DashDotDot => [2, 2, 0, 2, 0, 2],
            _ => []
        };
        var dashCapExtends = strokeStyle.DashCap != CadStrokeCap.Flat;
        var exportCapExtends = strokeStyle.StartCap is CadStrokeCap.Round or CadStrokeCap.Square;
        var written = new double[nominal.Length];
        for (var i = 0; i < nominal.Length; i += 2)
        {
            var drawnDash = dashCapExtends ? nominal[i] + 1 : Math.Max(nominal[i], 1);
            var drawnGap = nominal[i] + nominal[i + 1] - drawnDash;
            // A dash the export's cap draws a pen long is written (almost) zero long: some viewers skip an empty dash.
            written[i] = Math.Max(exportCapExtends ? drawnDash - 1 : drawnDash, 0.001) * strokeWidth;
            written[i + 1] = (exportCapExtends ? drawnGap + 1 : drawnGap) * strokeWidth;
        }

        return written;
    }

    // SVG repeats an odd dash list to make it even (WPF and PDF do too), so odd lists are doubled here explicitly
    // to keep the same result in every viewer.
    private static double[] EvenDashArray(double[] dashes) =>
        dashes.Length % 2 == 0 ? dashes : [.. dashes, .. dashes];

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

    /// <summary>
    /// The hatch lines of <paramref name="style"/> over <paramref name="localBounds"/> (the entity's frame, <see
    /// cref="CadGradientFillLayout.GetFrameBounds"/>: a rotated rectangle or ellipse before its rotation, which the
    /// caller applies), laid out like the screen (Direct2DHatchRenderer) and print: anchored at the bounds' top-left
    /// corner plus HatchOrigin, HatchAngle in radians and pattern line angles in degrees, each line keeping its dash
    /// pattern. Lines are clipped by the caller. At most <paramref name="maxLinesPerFamily"/> lines are drawn per
    /// family; denser families keep every n-th line so the rest stay on the pattern grid.
    /// </summary>
    public static List<CadExportHatchFamily> BuildHatchFamilies(
        CadRectD localBounds,
        CadHatchPatternDefinition pattern,
        CadHatchFillStyle style,
        int maxLinesPerFamily = MaximumLinesPerHatchFamily) =>
        BuildHatchFamilies(localBounds, pattern, style.HatchScale, style.HatchAngle, style.HatchOrigin, maxLinesPerFamily);

    public static List<CadExportHatchFamily> BuildHatchFamilies(
        CadRectD localBounds,
        CadHatchPatternDefinition pattern,
        double scale,
        double angleRadians,
        CadPointD hatchOrigin,
        int maxLinesPerFamily = MaximumLinesPerHatchFamily)
    {
        var families = new List<CadExportHatchFamily>();
        if (localBounds.IsEmpty || !(scale > 0) || !double.IsFinite(scale) || !double.IsFinite(angleRadians) ||
            !double.IsFinite(localBounds.Width) || !double.IsFinite(localBounds.Height))
        {
            return families;
        }

        var cosA = Math.Cos(angleRadians);
        var sinA = Math.Sin(angleRadians);
        CadVectorD Rotate(CadVectorD v) => new(v.X * cosA - v.Y * sinA, v.X * sinA + v.Y * cosA);

        Span<CadPointD> corners =
        [
            new(localBounds.MinX, localBounds.MinY),
            new(localBounds.MaxX, localBounds.MinY),
            new(localBounds.MaxX, localBounds.MaxY),
            new(localBounds.MinX, localBounds.MaxY)
        ];
        var anchor = new CadPointD(localBounds.MinX + hatchOrigin.X, localBounds.MaxY + hatchOrigin.Y);

        foreach (var line in pattern.Lines)
        {
            var theta = line.Angle * Math.PI / 180.0 + angleRadians;
            var dir = new CadVectorD(Math.Cos(theta), Math.Sin(theta));
            if (!double.IsFinite(dir.X) || !double.IsFinite(dir.Y))
                continue;
            var normal = new CadVectorD(-dir.Y, dir.X);
            var offset = Rotate(line.Offset) * scale;
            var normalStep = offset.Dot(normal);
            if (Math.Abs(normalStep) <= 1e-9)
                normalStep = Math.Max(offset.Length, 1e-9);
            var alongStep = offset.Dot(dir);

            if (!TryNormalizeDashes(line.DashPattern, scale, out var dashes, out var phase))
                continue; // only gaps: the line is never drawn
            var cycle = 0.0;
            foreach (var d in dashes)
                cycle += d;

            var origin = anchor + Rotate(line.Origin - CadPointD.Origin) * scale;
            var minNormal = double.PositiveInfinity;
            var maxNormal = double.NegativeInfinity;
            var minAlong = double.PositiveInfinity;
            var maxAlong = double.NegativeInfinity;
            foreach (var corner in corners)
            {
                var relative = corner - origin;
                minNormal = Math.Min(minNormal, relative.Dot(normal));
                maxNormal = Math.Max(maxNormal, relative.Dot(normal));
                minAlong = Math.Min(minAlong, relative.Dot(dir));
                maxAlong = Math.Max(maxAlong, relative.Dot(dir));
            }

            // Line numbers stay doubles: far from the pattern origin they exceed int.
            var a = minNormal / normalStep;
            var b = maxNormal / normalStep;
            var first = Math.Floor(Math.Min(a, b)) - 1;
            var last = Math.Ceiling(Math.Max(a, b)) + 1;
            var span = last - first;
            if (!double.IsFinite(first) || !double.IsFinite(last) || !double.IsFinite(span) || span < 0)
                continue;
            var lineStep = Math.Max(1.0, Math.Ceiling((span + 1) / Math.Max(1, maxLinesPerFamily)));
            if (!double.IsFinite(lineStep) || lineStep <= 0)
                continue;
            var countDouble = Math.Floor(span / lineStep);
            if (!double.IsFinite(countDouble) || countDouble < 0 || countDouble > maxLinesPerFamily + 4)
                continue;
            var lineCount = (long)countDouble;
            var margin = Math.Abs(normalStep) * lineStep;

            var family = new CadExportHatchFamily(dir, dashes, phase, (int)Math.Min(lineCount + 1, 1 << 20));
            var previousIndex = double.NaN;
            for (long k = 0; k <= lineCount; k++)
            {
                var index = first + k * lineStep;
                if (k > 0 && index == previousIndex)
                    break;
                previousIndex = index;
                var basePoint = origin + offset * index;
                var alongOffset = alongStep * index;
                var startDistance = minAlong - alongOffset - margin;
                var endDistance = maxAlong - alongOffset + margin;
                // Start on a whole dash cycle from the line's own origin, so every segment shares phase 0.
                if (cycle > 1e-12 && double.IsFinite(startDistance / cycle))
                    startDistance = Math.Floor(startDistance / cycle) * cycle;
                family.Segments.Add((basePoint + dir * startDistance, basePoint + dir * endDistance));
            }
            if (family.Segments.Count > 0)
                families.Add(family);
        }
        return families;
    }

    /// <summary>Solid line segments of a pattern anchored at the bounds' top-left corner (dashes ignored).</summary>
    public static List<(CadPointD Start, CadPointD End)> BuildHatchPatternSegments(
        CadRectD localBounds,
        CadHatchPatternDefinition pattern,
        double scale,
        double angleRadians,
        int maxLinesPerFamily = MaximumLinesPerHatchFamily)
    {
        var segments = new List<(CadPointD, CadPointD)>();
        foreach (var family in BuildHatchFamilies(localBounds, pattern, scale, angleRadians, CadPointD.Origin, maxLinesPerFamily))
            segments.AddRange(family.Segments);
        return segments;
    }

    /// <summary>
    /// Turns a .pat dash list (positive dash, negative gap, zero dot) into the alternating dash, gap... form SVG and
    /// PDF stroke with, starting with a dash. <paramref name="phase"/> is where the original pattern's start lies in
    /// the result. Returns an empty list for a solid line and false for a line of gaps only.
    /// </summary>
    internal static bool TryNormalizeDashes(IReadOnlyList<double> pattern, double scale, out double[] dashes, out double phase)
    {
        phase = 0;
        dashes = [];
        if (pattern.Count == 0)
            return true;

        var kinds = new List<(bool IsDash, double Length)>(pattern.Count);
        foreach (var value in pattern)
        {
            if (!double.IsFinite(value))
                continue;
            kinds.Add((value >= 0, Math.Abs(value) * Math.Abs(scale)));
        }
        var hasDash = kinds.Exists(static k => k.IsDash);
        var hasGap = kinds.Exists(static k => !k.IsDash && k.Length > 0);
        if (!hasDash)
            return false;
        if (!hasGap)
            return true;

        // Start at a dash whose cyclic predecessor is a gap, then merge runs of the same kind.
        var start = 0;
        for (var i = 0; i < kinds.Count; i++)
        {
            var previous = kinds[(i - 1 + kinds.Count) % kinds.Count];
            if (kinds[i].IsDash && !previous.IsDash)
            {
                start = i;
                break;
            }
        }
        var before = 0.0;
        for (var i = 0; i < start; i++)
            before += kinds[i].Length;

        var merged = new List<double>(kinds.Count);
        var lastIsDash = false;
        for (var n = 0; n < kinds.Count; n++)
        {
            var item = kinds[(start + n) % kinds.Count];
            if (merged.Count > 0 && item.IsDash == lastIsDash)
                merged[^1] += item.Length;
            else
                merged.Add(item.Length);
            lastIsDash = item.IsDash;
        }

        var cycle = 0.0;
        foreach (var length in merged)
            cycle += length;
        if (!(cycle > 1e-12) || !double.IsFinite(cycle))
            return true;
        dashes = merged.ToArray();
        phase = PositiveModulo(cycle - before, cycle);
        return true;
    }

    /// <summary>
    /// Hatch dashes in output units: <paramref name="scaleAlong"/> output units per entity unit along the lines.
    /// A dot becomes a dash of <paramref name="dotLength"/> taken from the gap after it, as the screen draws a dot one
    /// pen width long.
    /// </summary>
    public static double[] ScaleHatchDashes(double[] dashes, double scaleAlong, double dotLength)
    {
        var result = new double[dashes.Length];
        for (var i = 0; i < dashes.Length; i++)
            result[i] = dashes[i] * scaleAlong;
        for (var i = 0; i < result.Length; i += 2)
        {
            if (result[i] >= dotLength)
                continue;
            var extra = dotLength - result[i];
            result[i] = dotLength;
            result[i + 1] = Math.Max(0, result[i + 1] - extra);
        }
        return result;
    }

    /// <summary>
    /// Lays out a text entity like the screen and print: font size Height * FontSizeScale, the text style's width
    /// factor and oblique angle, and Position at the bottom-left of the whole block with the first line on top.
    /// </summary>
    public static CadExportTextLayout LayoutText(CadDocument document, CadText text)
    {
        var style = text.TextStyleId is { } styleId && document.TryGetStyle(styleId, out var styleObj) &&
                    styleObj is CadTextStyle textStyle
            ? textStyle
            : null;
        var fontSize = text.Height * CadText.FontSizeScale;
        var lines = SplitLines(text.Text);

        // The measured bounds hold every line (Direct2DTextServices); the layout's top is drawn at
        // Position.Y + MinY + MaxY (Direct2DEntityRenderer.CreateTextLayoutTransform).
        double lineHeight;
        double top;
        var local = text.LocalBounds;
        if (!text.RequiresBoundsMeasurement && !local.IsEmpty && local.Height > 0)
        {
            lineHeight = local.Height / lines.Length;
            top = local.MinY + local.MaxY;
        }
        else
        {
            lineHeight = text.Height * UnmeasuredLineHeightFactor;
            top = lineHeight * lines.Length;
        }

        var widthFactor = style is { WidthFactor: var w } && double.IsFinite(w) && w > 0 ? w : 1.0;
        var shear = style is { ObliqueAngle: var o } && double.IsFinite(o)
            ? Math.Tan(Math.Clamp(o, -MaximumObliqueRadians, MaximumObliqueRadians))
            : 0.0;
        var textToOwner = new CadMatrixD(widthFactor, 0, shear, 1, 0, 0) *
                          CadMatrixD.CreateRotation(text.RotationRadians) *
                          CadMatrixD.CreateTranslation(text.Position.X, text.Position.Y);

        var result = new CadExportTextLine[lines.Length];
        for (var i = 0; i < lines.Length; i++)
        {
            var baseline = top - i * lineHeight - lineHeight * BaselineShareOfLineHeight;
            result[i] = new CadExportTextLine(lines[i], CadMatrixD.CreateTranslation(0, baseline) * textToOwner);
        }

        var family = string.IsNullOrWhiteSpace(style?.FontFamily) ? DefaultFontFamily : style.FontFamily.Trim();
        return new CadExportTextLayout(family, style?.IsBold == true, style?.IsItalic == true, fontSize, result);
    }

    /// <summary>The background of inverted text: its padded bounds turned with the text, as print draws it.</summary>
    public static CadMatrixD InvertedTextBackgroundToOwner(CadText text) =>
        CadMatrixD.CreateRotation(text.RotationRadians, text.Position);

    private static string[] SplitLines(string text) =>
        text.Replace("\r\n", "\n", StringComparison.Ordinal).Replace('\r', '\n').Split('\n');

    /// <summary>
    /// Maps the unit square (u right, v down from the top-left corner) onto an image's frame, turned by its rotation.
    /// </summary>
    public static CadMatrixD ImageUnitSquareToOwner(CadRectD frame, double rotationRadians) =>
        new CadMatrixD(frame.Width, 0, 0, -frame.Height, frame.MinX, frame.MaxY) *
        CadMatrixD.CreateRotation(rotationRadians, frame.Center);

    public static string FormatNumber(double value)
    {
        Span<char> buffer = stackalloc char[NumberBufferLength];
        return new string(buffer[..FormatNumber(value, buffer)]);
    }

    /// <summary>Longest text <see cref="FormatNumber(double, Span{char})"/> writes.</summary>
    public const int NumberBufferLength = 352;

    /// <summary>
    /// Writes <paramref name="value"/> rounded to 4 decimals without trailing zeros, invariant culture; non-finite
    /// values and values that round to zero write "0".
    /// </summary>
    public static int FormatNumber(double value, Span<char> destination)
    {
        var rounded = double.IsFinite(value) ? Math.Round(value, 4) : 0.0;
        if (Math.Abs(rounded) < 1e-9)
        {
            destination[0] = '0';
            return 1;
        }
        int written;
        if (Math.Abs(rounded) < 1e15 && rounded == Math.Floor(rounded))
        {
            ((long)rounded).TryFormat(destination, out written, default, CultureInfo.InvariantCulture);
            return written;
        }
        rounded.TryFormat(destination, out written, "F4", CultureInfo.InvariantCulture);
        while (written > 0 && destination[written - 1] == '0')
            written--;
        if (written > 0 && destination[written - 1] == '.')
            written--;
        return written;
    }

    /// <summary>ASCII form of <see cref="FormatNumber(double, Span{char})"/>.</summary>
    public static int FormatNumber(double value, Span<byte> destination)
    {
        Span<char> chars = stackalloc char[NumberBufferLength];
        var length = FormatNumber(value, chars);
        for (var i = 0; i < length; i++)
            destination[i] = (byte)chars[i];
        return length;
    }

    /// <summary>The most decimals <see cref="FormatNumber(double, int, Span{char})"/> writes.</summary>
    public const int MaximumDecimals = 30;

    /// <summary>
    /// Decimals that keep seven significant digits (the precision PDF viewers and SVG renderers compute in) of the
    /// largest of <paramref name="matrix"/>'s factors, and at least the 4 every other number gets. A gradient's
    /// placement matrix is as small as its scale times its shape: at 4 decimals a small or finely scaled gradient lost
    /// its precision and below about 5e-5 its matrix became singular, so PDF and SVG drew no gradient or another one.
    /// </summary>
    public static int MatrixDecimals(CadMatrixD matrix)
    {
        var axisX = Math.Sqrt(matrix.M11 * matrix.M11 + matrix.M12 * matrix.M12);
        var axisY = Math.Sqrt(matrix.M21 * matrix.M21 + matrix.M22 * matrix.M22);
        var scale = axisX > 0 && axisY > 0
            ? Math.Min(axisX, axisY)
            : Math.Max(axisX, axisY);
        return scale > 0 && double.IsFinite(scale)
            ? Math.Clamp(6 - (int)Math.Floor(Math.Log10(scale)), 4, MaximumDecimals)
            : 4;
    }

    /// <summary>
    /// True when <paramref name="matrix"/> is finite and can be inverted. A gradient placed by an overflowing matrix
    /// passed <see cref="CadMatrixD.TryInvert"/> (its determinant was not a number) and was written as zeros.
    /// </summary>
    public static bool IsFiniteAndInvertible(CadMatrixD matrix) =>
        double.IsFinite(matrix.M11) && double.IsFinite(matrix.M12) && double.IsFinite(matrix.M21) &&
        double.IsFinite(matrix.M22) && double.IsFinite(matrix.OffsetX) && double.IsFinite(matrix.OffsetY) &&
        matrix.TryInvert(out var inverse) && double.IsFinite(inverse.M11) && double.IsFinite(inverse.M22) &&
        double.IsFinite(inverse.M12) && double.IsFinite(inverse.M21);

    /// <summary>
    /// Writes <paramref name="value"/> rounded to <paramref name="decimals"/> (4 to <see cref="MaximumDecimals"/>), as
    /// <see cref="FormatNumber(double, Span{char})"/> writes 4: no exponent, which PDF does not allow, and no trailing
    /// zeros.
    /// </summary>
    public static int FormatNumber(double value, int decimals, Span<char> destination)
    {
        if (decimals <= 4)
            return FormatNumber(value, destination);
        if (!double.IsFinite(value))
        {
            destination[0] = '0';
            return 1;
        }

        Span<char> format = stackalloc char[3];
        format[0] = 'F';
        var digits = Math.Min(decimals, MaximumDecimals);
        _ = digits.TryFormat(format[1..], out var formatLength, default, CultureInfo.InvariantCulture);
        value.TryFormat(destination, out var written, format[..(1 + formatLength)], CultureInfo.InvariantCulture);
        while (written > 0 && destination[written - 1] == '0')
            written--;
        if (written > 0 && destination[written - 1] == '.')
            written--;
        if (written == 0 || written == 1 && destination[0] == '-' || written == 2 && destination[0] == '-' && destination[1] == '0')
        {
            destination[0] = '0';
            return 1;
        }
        return written;
    }

    /// <summary>ASCII form of <see cref="FormatNumber(double, int, Span{char})"/>.</summary>
    public static int FormatNumber(double value, int decimals, Span<byte> destination)
    {
        Span<char> chars = stackalloc char[NumberBufferLength];
        var length = FormatNumber(value, decimals, chars);
        for (var i = 0; i < length; i++)
            destination[i] = (byte)chars[i];
        return length;
    }

    /// <summary>
    /// <paramref name="text"/> with what XML 1.0 cannot hold removed: control characters other than tab, line feed
    /// and carriage return are dropped, and unpaired surrogates and U+FFFE/U+FFFF become U+FFFD. DXF import can carry
    /// them into text and layer names, and one of them made the whole SVG export fail.
    /// </summary>
    public static string SanitizeXml(string? text)
    {
        if (string.IsNullOrEmpty(text))
            return string.Empty;
        var firstInvalid = FindInvalidXmlChar(text);
        if (firstInvalid < 0)
            return text;

        var builder = new System.Text.StringBuilder(text.Length);
        builder.Append(text, 0, firstInvalid);
        for (var i = firstInvalid; i < text.Length; i++)
        {
            var c = text[i];
            if (char.IsHighSurrogate(c) && i + 1 < text.Length && char.IsLowSurrogate(text[i + 1]))
            {
                builder.Append(c).Append(text[i + 1]);
                i++;
            }
            else if (char.IsSurrogate(c) || IsNonCharacter(c))
            {
                builder.Append(ReplacementCharacter);
            }
            else if (c >= 0x20 || c is '\t' or '\n' or '\r')
            {
                builder.Append(c);
            }
        }
        return builder.ToString();
    }

    private static int FindInvalidXmlChar(string text)
    {
        for (var i = 0; i < text.Length; i++)
        {
            var c = text[i];
            if (c < 0x20)
            {
                if (c is not ('\t' or '\n' or '\r'))
                    return i;
            }
            else if (char.IsHighSurrogate(c))
            {
                if (i + 1 >= text.Length || !char.IsLowSurrogate(text[i + 1]))
                    return i;
                i++;
            }
            else if (char.IsLowSurrogate(c) || IsNonCharacter(c))
            {
                return i;
            }
        }
        return -1;
    }

    private const char ReplacementCharacter = (char)0xFFFD;

    private static bool IsNonCharacter(char c) => c >= (char)0xFFFE;

    private static double PositiveModulo(double value, double divisor)
    {
        var result = value % divisor;
        return result < 0 ? result + divisor : result;
    }
}
