using System.Numerics;
using Direct2dCad.Db.Data.Styles.FillStyles;
using Direct2dCad.Db.Geometry;
using Direct2dCad.Rendering.Direct2D.Resources;
using Direct2dCad.Rendering.Direct2D.Scene;
using Direct2dCad.Rendering.Transient;
using Vortice;
using Vortice.Direct2D1;

namespace Direct2dCad.Rendering.Direct2D.Entities;

internal static class Direct2DHatchRenderer
{
    private const double SolidLodPixelThreshold = 1.0;
    private const int MaxLineSetsPerFamily = 4096;
    private const int MaximumLodDashSubmissionsPerFamily = 16_384;
    private const int MaximumDashSubmissionsPerFamily = 65_536;
    // A vector page goes to paper, which shows lines the screen budget above drops: it keeps every line of a family
    // its stroke can separate (continuous lines closer than that are the solid ink of one fill). This cap only bounds
    // the page's memory and spool size, as Direct2DVectorHatchBudget bounds the whole page's. A dashed family draws
    // each line as one dashed stroke, so it needs no dash budget.
    internal const int MaxVectorOutputLineSetsPerFamily = 65_536;
    // Shortest dash or gap (in stroke widths) of a vector page's dash array, as Direct2DStyleResourceCache uses.
    private const float MinimumVectorDashStrokeWidths = 0.001f;
    // Ink or gaps along a line shorter than this (in local units) are nothing, as in DrawDashedLine.
    private const double DashLengthTolerance = 1e-6;

    public static void Draw(
        ID2D1DeviceContext deviceContext,
        ID2D1Geometry geometry,
        CadRectD geometryBounds,
        CadTransientHatchFill hatchFill,
        ID2D1Brush hatchBrush,
        CadViewport viewport,
        bool isLevelOfDetailEnabled,
        double transformScaleMultiplier = 1.0,
        Direct2DHatchTileCache? tileCache = null,
        Direct2DRenderStatisticsCollector? statistics = null,
        bool allowDeviceSpaceLines = true,
        double viewMarginPixels = 0,
        bool vectorOutput = false,
        Direct2DVectorHatchBudget? vectorHatchBudget = null)
    {
        if (hatchFill.Lines.Count == 0 || geometryBounds.IsEmpty)
            return;

        // Pixels per local unit where this hatch finally lands: the current transform, times the scale a
        // recording is replayed at. The tile path sizes its lines the same way, so both agree in scaled blocks.
        var screenScale = Math.Max(
            Direct2DEntityLevelOfDetail.ResolveMaximumScreenScale(deviceContext.Transform) *
            (double.IsFinite(transformScaleMultiplier) && transformScaleMultiplier > double.Epsilon
                ? transformScaleMultiplier
                : 1.0),
            double.Epsilon);
        if (isLevelOfDetailEnabled && ShouldRenderAsSolidFill(hatchFill, screenScale))
        {
            deviceContext.FillGeometry(geometry, hatchBrush);
            return;
        }

        if (tileCache?.TryFill(
                deviceContext,
                geometry,
                geometryBounds,
                hatchFill,
                transformScaleMultiplier,
                isLevelOfDetailEnabled) == true)
        {
            return;
        }

        var hatchBounds = ResolveRenderBounds(deviceContext, geometryBounds, viewport, hatchFill, viewMarginPixels);
        if (hatchBounds.IsEmpty)
            return;

        var hatchOrigin = ResolveOrigin(geometryBounds, hatchFill);
        var layerParameters = new LayerParameters1
        {
            ContentBounds = ToRawRect(hatchBounds),
            GeometricMask = geometry,
            MaskAntialiasMode = AntialiasMode.PerPrimitive,
            MaskTransform = Matrix3x2.Identity,
            Opacity = 1.0f,
            OpacityBrush = null,
            LayerOptions = LayerOptions1.None
        };

        var previousPrimitiveBlend = deviceContext.PrimitiveBlend;
        var worldTransform = deviceContext.Transform;
        var lines = new HatchLineSink(deviceContext, worldTransform, allowDeviceSpaceLines);
        using var dashStyles = vectorOutput ? new VectorDashStrokeStyles(deviceContext) : null;
        var layerPushed = false;
        try
        {
            // ID2D1DeviceContext manages an implicit layer when this optional argument is null.
            deviceContext.PushLayer(ref layerParameters, null!);
            layerPushed = true;
            // The Direct2D print control has no XPS form for the Copy blend and rasterizes the page instead, so
            // vector output keeps the default blend; its mask layer then prints as a vector clip, as in WPF print.
            if (!vectorOutput)
                deviceContext.PrimitiveBlend = PrimitiveBlend.Copy;
            // The layer keeps the mask it was pushed with, so lines may switch to device space here.
            if (lines.DeviceSpace)
                deviceContext.Transform = Matrix3x2.Identity;

            var strokeWidth = (float)(1.0 / screenScale);
            foreach (var line in hatchFill.Lines)
            {
                var result = DrawLineSet(
                    lines,
                    hatchBounds,
                    hatchFill,
                    hatchOrigin,
                    line,
                    hatchBrush,
                    strokeWidth,
                    screenScale,
                    isLevelOfDetailEnabled,
                    dashStyles,
                    vectorHatchBudget);
                statistics?.RecordHatchLineSubmissions(result.LineSubmissions);
                if (result.WasSimplified)
                    statistics?.RecordHatchSimplifiedLineFamily();
            }
        }
        finally
        {
            if (lines.DeviceSpace)
                deviceContext.Transform = worldTransform;
            deviceContext.PrimitiveBlend = previousPrimitiveBlend;
            if (layerPushed)
            {
                deviceContext.PrimitiveBlend = PrimitiveBlend.SourceOver;
                deviceContext.PopLayer();
            }

            deviceContext.PrimitiveBlend = previousPrimitiveBlend;
        }
    }

    /// <summary>
    /// Submits hatch lines either in world space or, under the mirrored CAD view, pre-transformed to device
    /// space where Direct2D strokes them several times faster. See Direct2DLineSubmission.
    /// </summary>
    private readonly struct HatchLineSink
    {
        private readonly ID2D1DeviceContext _context;
        private readonly Matrix3x2 _toDevice;
        private readonly float _widthScale;

        public HatchLineSink(ID2D1DeviceContext context, Matrix3x2 worldTransform, bool allowDeviceSpace)
        {
            _context = context;
            _toDevice = worldTransform;
            DeviceSpace = allowDeviceSpace &&
                Direct2DLineSubmission.TryGetMirroredSimilarityScale(worldTransform, out _widthScale);
            if (!DeviceSpace)
                _widthScale = 1;
        }

        public bool DeviceSpace { get; }

        public void Draw(Vector2 start, Vector2 end, ID2D1Brush brush, float strokeWidth, ID2D1StrokeStyle? strokeStyle = null)
        {
            // Dash lengths are in stroke widths, so a dashed line keeps them in device space too.
            if (DeviceSpace)
            {
                _context.DrawLine(
                    Vector2.Transform(start, _toDevice),
                    Vector2.Transform(end, _toDevice),
                    brush,
                    strokeWidth * _widthScale,
                    strokeStyle);
                return;
            }

            _context.DrawLine(start, end, brush, strokeWidth, strokeStyle);
        }

        public void Fill(CadRectD bounds, ID2D1Brush brush)
        {
            if (!DeviceSpace)
            {
                _context.FillRectangle(ToRawRect(bounds), brush);
                return;
            }

            _context.Transform = _toDevice;
            _context.FillRectangle(ToRawRect(bounds), brush);
            _context.Transform = Matrix3x2.Identity;
        }
    }

    /// <summary>
    /// The dash stroke styles a vector page draws this hatch's dashed families with. The recording keeps its own
    /// reference to each, so they are released once the hatch is drawn.
    /// </summary>
    private sealed class VectorDashStrokeStyles(ID2D1DeviceContext context) : IDisposable
    {
        private ID2D1Factory? _factory;
        private List<ID2D1StrokeStyle>? _styles;

        public ID2D1StrokeStyle Create(float[] dashes)
        {
            _factory ??= context.Factory;
            var style = _factory.CreateStrokeStyle(new StrokeStyleProperties
            {
                StartCap = CapStyle.Flat,
                EndCap = CapStyle.Flat,
                DashCap = CapStyle.Flat,
                LineJoin = LineJoin.Miter,
                MiterLimit = 10,
                DashStyle = DashStyle.Custom,
                DashOffset = 0
            }, dashes);
            (_styles ??= []).Add(style);
            return style;
        }

        public void Dispose()
        {
            if (_styles is not null)
            {
                foreach (var style in _styles)
                    style.Dispose();
                _styles = null;
            }

            _factory?.Dispose();
            _factory = null;
        }
    }

    private static HatchLineSetResult DrawLineSet(
        HatchLineSink lines,
        CadRectD bounds,
        CadTransientHatchFill hatchStyle,
        CadPointD hatchOrigin,
        CadHatchLineDefinition line,
        ID2D1Brush brush,
        float strokeWidth,
        double zoom,
        bool isLevelOfDetailEnabled,
        VectorDashStrokeStyles? vectorDashStyles,
        Direct2DVectorHatchBudget? vectorHatchBudget)
    {
        var hatchRotation = hatchStyle.HatchAngle; // radians, as every writer stores it; line angles are degrees
        var angleRadians = DegreesToRadians(line.Angle) + hatchRotation;
        var direction = new CadVectorD(Math.Cos(angleRadians), Math.Sin(angleRadians)).Normalize();
        if (direction.LengthSquared <= double.Epsilon)
            return default;

        var normal = new CadVectorD(-direction.Y, direction.X);
        var offset = Rotate(line.Offset, hatchRotation) * hatchStyle.HatchScale;
        var normalStep = offset.Dot(normal);
        var spacing = Math.Abs(normalStep);
        if (spacing <= 1e-6)
        {
            spacing = Math.Max(offset.Length, 1e-6);
            normalStep = spacing;
        }

        var signedNormalStep = Math.Abs(normalStep) > 1e-6
            ? normalStep
            : Math.Max(offset.Length, 1e-6);
        var origin = hatchOrigin +
                     Rotate(line.Origin - CadPointD.Origin, hatchRotation) * hatchStyle.HatchScale;
        Span<CadPointD> corners =
        [
            new CadPointD(bounds.MinX, bounds.MinY),
            new CadPointD(bounds.MaxX, bounds.MinY),
            new CadPointD(bounds.MaxX, bounds.MaxY),
            new CadPointD(bounds.MinX, bounds.MaxY)
        ];
        var minNormal = double.PositiveInfinity;
        var maxNormal = double.NegativeInfinity;
        var minAlongOrigin = double.PositiveInfinity;
        var maxAlongOrigin = double.NegativeInfinity;
        foreach (var corner in corners)
        {
            var relative = corner - origin;
            var normalDistance = relative.Dot(normal);
            var alongDistance = relative.Dot(direction);
            minNormal = Math.Min(minNormal, normalDistance);
            maxNormal = Math.Max(maxNormal, normalDistance);
            minAlongOrigin = Math.Min(minAlongOrigin, alongDistance);
            maxAlongOrigin = Math.Max(maxAlongOrigin, alongDistance);
        }

        var margin = Math.Max(spacing * 2.0, hatchStyle.HatchScale * 2.0);
        var firstIndex = (minNormal - margin) / signedNormalStep;
        var lastIndex = (maxNormal + margin) / signedNormalStep;
        var startIndex = Math.Floor(Math.Min(firstIndex, lastIndex)) - 1.0;
        var endIndex = Math.Ceiling(Math.Max(firstIndex, lastIndex)) + 1.0;
        var lineSetCount = Math.Max(1.0, endIndex - startIndex + 1.0);
        var dashPatternLength = line.IsSolidLine
            ? 0.0
            : ResolveDashPatternLength(line.DashPattern, hatchStyle.HatchScale);
        var drawAsSolidLine = line.IsSolidLine ||
                              isLevelOfDetailEnabled &&
                              dashPatternLength * Math.Max(zoom, double.Epsilon) <=
                              SolidLodPixelThreshold;
        var simplified = !line.IsSolidLine && drawAsSolidLine;
        var alongStep = offset.Dot(direction);
        var vectorDashes = default(VectorDashPattern);
        ID2D1StrokeStyle? vectorDashStyle = null;
        double indexStep;
        if (vectorDashStyles is not null)
        {
            if (!drawAsSolidLine)
            {
                vectorDashes = ResolveVectorDashPattern(line.DashPattern, hatchStyle.HatchScale, dashPatternLength, strokeWidth);
                if (vectorDashes.Kind == VectorDashKind.Empty)
                    return default;
                drawAsSolidLine = vectorDashes.Kind == VectorDashKind.Solid;
            }

            var spacingStrokeWidths = spacing / strokeWidth;
            if (drawAsSolidLine && !(spacingStrokeWidths > 1) && Math.Abs(offset.Dot(normal)) > 1e-6)
            {
                // Continuous lines closer than their own stroke overlap into solid ink, which one fill draws exactly.
                // Thinned to a stroke width apart they still came to thousands of lines, whose abutting antialiased
                // edges left faint stripes where a preview has less than a pixel a DIP.
                lines.Fill(bounds, brush);
                return new HatchLineSetResult(0, simplified);
            }

            var minimumSpacing = vectorHatchBudget?.MinimumSpacingStrokeWidths ?? 1.0;
            indexStep = ResolveLineSetStep(lineSetCount, spacingStrokeWidths, vectorOutput: true, !drawAsSolidLine, minimumSpacing);
            simplified |= indexStep > ResolveLineSetStep(lineSetCount, spacingStrokeWidths, vectorOutput: true, !drawAsSolidLine);
            if (!drawAsSolidLine)
                vectorDashStyle = vectorDashStyles.Create(vectorDashes.Dashes);
        }
        else
        {
            indexStep = ResolveLineSetStep(lineSetCount, spacing / strokeWidth, vectorOutput: false);
        }

        if (!drawAsSolidLine && vectorDashStyle is null)
        {
            var renderedLineSetCount = Math.Ceiling(lineSetCount / indexStep);
            var alongSpan = Math.Max(0.0, maxAlongOrigin - minAlongOrigin + margin * 2.0);
            var estimatedDashSubmissions = renderedLineSetCount *
                                           Math.Ceiling(alongSpan / Math.Max(dashPatternLength, 1e-6)) *
                                           Math.Max(1, line.DashPattern.Count);
            var submissionBudget = isLevelOfDetailEnabled
                ? MaximumLodDashSubmissionsPerFamily
                : MaximumDashSubmissionsPerFamily;
            drawAsSolidLine = simplified = estimatedDashSubmissions > submissionBudget;
        }

        var lineSubmissions = 0;

        for (var index = startIndex; index <= endIndex;)
        {
            var basePoint = origin + offset * index;
            var alongOffset = alongStep * index;
            var startDistance = minAlongOrigin - alongOffset - margin;
            var endDistance = maxAlongOrigin - alongOffset + margin;
            if (drawAsSolidLine)
            {
                lines.Draw(
                    ToVector2(basePoint + direction * startDistance),
                    ToVector2(basePoint + direction * endDistance),
                    brush,
                    strokeWidth);
                lineSubmissions++;
            }
            else if (vectorDashStyle is not null)
            {
                // One dashed stroke, begun at a cycle's first dash at or before the start: dashes stay where
                // DrawDashedLine lays them, a whole number of cycles from the family's origin.
                var dashedStart = startDistance -
                                  PositiveModulo(startDistance - vectorDashes.Phase, dashPatternLength);
                lines.Draw(
                    ToVector2(basePoint + direction * dashedStart),
                    ToVector2(basePoint + direction * endDistance),
                    brush,
                    strokeWidth,
                    vectorDashStyle);
                lineSubmissions++;
            }
            else
            {
                lineSubmissions += DrawDashedLine(
                    lines,
                    basePoint,
                    direction,
                    startDistance,
                    endDistance,
                    line.DashPattern,
                    hatchStyle.HatchScale,
                    dashPatternLength,
                    brush,
                    strokeWidth);
            }

            var nextIndex = index + indexStep;
            if (nextIndex <= index)
                break;

            index = nextIndex;
        }

        vectorHatchBudget?.Record(lineSetCount, spacing / strokeWidth, vectorDashStyle is not null, lineSubmissions);
        return new HatchLineSetResult(lineSubmissions, simplified);
    }

    /// <summary>
    /// How many line sets a family advances per drawn line. The screen draws at most
    /// <see cref="MaxLineSetsPerFamily"/> lines of a family. A vector page keeps every line its stroke can separate,
    /// within <see cref="MaxVectorOutputLineSetsPerFamily"/>: only continuous lines closer than their own stroke width
    /// (<paramref name="spacingStrokeWidths"/> below 1), which overlap into solid ink at any resolution, are kept at
    /// most a stroke width apart (and drawn as one fill where they can be, see DrawLineSet). It thinned by printer
    /// pixels instead, which kept up to dpi / 96 times the lines for the same ink, and a preview below a pixel a DIP
    /// spaced 1-DIP lines into grey stripes where the page printed solid. Dashed lines that close fill each other's
    /// gaps, so dropping some would lighten the fill: they are thinned, like continuous lines up to
    /// <paramref name="minimumSpacingStrokeWidths"/> apart, only on a page over its hatch budget
    /// (<see cref="Direct2DVectorHatchBudget"/>).
    /// </summary>
    internal static double ResolveLineSetStep(
        double lineSetCount,
        double spacingStrokeWidths,
        bool vectorOutput,
        bool dashed = false,
        double minimumSpacingStrokeWidths = 1)
    {
        if (!vectorOutput)
            return Math.Max(1.0, Math.Ceiling(lineSetCount / MaxLineSetsPerFamily));

        var minimumSpacing = dashed && !(minimumSpacingStrokeWidths > 1)
            ? 0.0
            : Math.Max(1.0, minimumSpacingStrokeWidths);
        var spacingStep = double.IsFinite(spacingStrokeWidths) &&
                          spacingStrokeWidths > 0 &&
                          spacingStrokeWidths < minimumSpacing
            ? Math.Floor(minimumSpacing / spacingStrokeWidths)
            : 1.0;
        return Math.Max(
            Math.Max(1.0, spacingStep),
            Math.Ceiling(lineSetCount / MaxVectorOutputLineSetsPerFamily));
    }

    /// <summary>
    /// One cycle of a dashed family as a vector page draws it: the ink <see cref="DrawDashedLine"/> lays along a
    /// cycle (a dash from where it starts, a dot <c>max(stroke width, 0.01)</c> long from where it sits, as Direct2D
    /// draws nothing for a zero-length dash under flat caps), merged where it touches or wraps into the next cycle,
    /// as dash and gap lengths in stroke widths that begin with a dash <see cref="VectorDashPattern.Phase"/> into
    /// the cycle. A cycle that is all ink draws solid and one without ink draws nothing.
    /// </summary>
    internal static VectorDashPattern ResolveVectorDashPattern(
        IReadOnlyList<double> dashPattern,
        double scale,
        double cycleLength,
        float strokeWidth)
    {
        // The line path draws nothing for so short a cycle; its dash budget then drew the family solid.
        if (!double.IsFinite(cycleLength) || cycleLength <= DashLengthTolerance)
            return new VectorDashPattern(VectorDashKind.Solid, [], 0);

        var absoluteScale = Math.Abs(scale);
        var dotLength = (double)Math.Max(strokeWidth, 1e-6f);
        var ink = new List<(double Start, double End)>(dashPattern.Count + 1);
        var position = 0.0;
        var full = false;
        foreach (var dash in dashPattern)
        {
            var length = Math.Abs(dash) * absoluteScale;
            if (length <= DashLengthTolerance)
            {
                if (dash >= 0)
                    AddInk(position, position + dotLength);
                continue;
            }

            if (dash > 0)
                AddInk(position, position + length);
            position += length;
        }

        if (full)
            return new VectorDashPattern(VectorDashKind.Solid, [], 0);
        ink.Sort(static (first, second) => first.Start.CompareTo(second.Start));
        var merged = new List<(double Start, double End)>(ink.Count);
        foreach (var (start, end) in ink)
        {
            if (end - start <= 0)
                continue;
            if (merged.Count > 0 && start <= merged[^1].End + DashLengthTolerance)
                merged[^1] = (merged[^1].Start, Math.Max(merged[^1].End, end));
            else
                merged.Add((start, end));
        }

        if (merged.Count == 0)
            return new VectorDashPattern(VectorDashKind.Empty, [], 0);
        // Ink that ends a cycle runs on into the ink that starts the next.
        if (merged.Count > 1 &&
            merged[0].Start <= DashLengthTolerance &&
            merged[^1].End >= cycleLength - DashLengthTolerance)
        {
            merged[0] = (merged[^1].Start - cycleLength, merged[0].End);
            merged.RemoveAt(merged.Count - 1);
        }

        if (merged[0].End - merged[0].Start >= cycleLength - DashLengthTolerance)
            return new VectorDashPattern(VectorDashKind.Solid, [], 0);

        var dashes = new float[merged.Count * 2];
        for (var index = 0; index < merged.Count; index++)
        {
            var nextStart = index + 1 < merged.Count ? merged[index + 1].Start : merged[0].Start + cycleLength;
            dashes[index * 2] = StrokeWidths(merged[index].End - merged[index].Start);
            dashes[index * 2 + 1] = StrokeWidths(nextStart - merged[index].End);
        }

        return new VectorDashPattern(VectorDashKind.Dashed, dashes, merged[0].Start);

        void AddInk(double start, double end)
        {
            if (end - start >= cycleLength)
            {
                full = true;
                return;
            }

            if (start >= cycleLength)
            {
                start -= cycleLength;
                end -= cycleLength;
            }

            if (end <= cycleLength)
            {
                ink.Add((start, end));
                return;
            }

            ink.Add((start, cycleLength));
            ink.Add((0, end - cycleLength));
        }

        float StrokeWidths(double length) =>
            (float)Math.Max(length / strokeWidth, MinimumVectorDashStrokeWidths);
    }

    private static int DrawDashedLine(
        HatchLineSink lines,
        CadPointD basePoint,
        CadVectorD direction,
        double startDistance,
        double endDistance,
        IReadOnlyList<double> dashPattern,
        double scale,
        double patternLength,
        ID2D1Brush brush,
        float strokeWidth)
    {
        var sink = new DashLineDrawer(lines, basePoint, direction, brush, strokeWidth);
        return WalkDashes(ref sink, startDistance, endDistance, dashPattern, scale, patternLength, strokeWidth);
    }

    /// <summary>Receives the drawn pieces of one dashed line as distances along it.</summary>
    internal interface IDashSink
    {
        void Draw(double from, double to);
    }

    private readonly struct DashLineDrawer(
        HatchLineSink lines, CadPointD basePoint, CadVectorD direction, ID2D1Brush brush, float strokeWidth) : IDashSink
    {
        public void Draw(double from, double to) => lines.Draw(
            ToVector2(basePoint + direction * from), ToVector2(basePoint + direction * to), brush, strokeWidth);
    }

    /// <summary>
    /// Walks the dash pattern from <paramref name="startDistance"/> to <paramref name="endDistance"/> along a line
    /// and reports each dash and dot. Returns the number of pieces drawn. A pattern that cannot advance (no segment
    /// long enough, or one too short to change the position at this distance) ends in one solid piece.
    /// </summary>
    internal static int WalkDashes<TSink>(
        ref TSink sink,
        double startDistance,
        double endDistance,
        IReadOnlyList<double> dashPattern,
        double scale,
        double patternLength,
        float strokeWidth)
        where TSink : struct, IDashSink
    {
        if (endDistance <= startDistance || patternLength <= 1e-6)
            return 0;

        var absoluteScale = Math.Abs(scale);
        if (!double.IsFinite(absoluteScale) || absoluteScale <= 0.0 ||
            !double.IsFinite(startDistance) || !double.IsFinite(endDistance) ||
            !double.IsFinite(patternLength))
        {
            return 0;
        }

        var hasAdvancingSegment = false;
        var hasDrawableSegment = false;
        for (var index = 0; index < dashPattern.Count; index++)
        {
            var dash = dashPattern[index];
            if (!double.IsFinite(dash))
                return 0;
            if (Math.Abs(dash) * absoluteScale > 1e-6)
                hasAdvancingSegment = true;
            if (dash >= 0)
                hasDrawableSegment = true;
        }

        if (!hasAdvancingSegment)
        {
            if (!hasDrawableSegment)
                return 0;

            sink.Draw(startDistance, endDistance);
            return 1;
        }

        const int maxSubmissionsPerLine = 262_144;
        var lineSubmissions = 0;
        var position = startDistance;
        var cyclePosition = PositiveModulo(position, patternLength);
        var segmentIndex = 0;
        var segmentOffset = 0.0;
        var consumed = 0.0;
        for (var index = 0; index < dashPattern.Count; index++)
        {
            var segmentLength = Math.Abs(dashPattern[index]) * absoluteScale;
            if (segmentLength <= 1e-6)
            {
                if (Math.Abs(cyclePosition - consumed) <= 1e-9)
                {
                    segmentIndex = index;
                    segmentOffset = 0.0;
                    break;
                }

                continue;
            }

            if (cyclePosition < consumed + segmentLength || index == dashPattern.Count - 1)
            {
                segmentIndex = index;
                segmentOffset = Math.Max(0.0, cyclePosition - consumed);
                break;
            }

            consumed += segmentLength;
        }

        while (position < endDistance)
        {
            if (lineSubmissions >= maxSubmissionsPerLine)
            {
                if (hasDrawableSegment)
                {
                    sink.Draw(position, endDistance);
                    lineSubmissions++;
                }

                break;
            }

            var dash = dashPattern[segmentIndex];
            var segmentLength = Math.Abs(dash) * absoluteScale;
            if (segmentLength <= 1e-6)
            {
                if (dash >= 0)
                {
                    sink.Draw(position, position + Math.Max(strokeWidth, 1e-6f));
                    lineSubmissions++;
                }

                segmentIndex = (segmentIndex + 1) % dashPattern.Count;
                segmentOffset = 0.0;
                continue;
            }

            var next = Math.Min(endDistance, position + segmentLength - segmentOffset);
            if (!(next > position))
            {
                // The line starts at the very end of this segment: its offset into the segment equals the
                // segment's length to within rounding, as every other line of a staggered pattern does. Nothing
                // of the segment is left, and the next one starts here. Taking this for a pattern that cannot
                // advance drew those lines solid from end to end.
                if (segmentOffset > 0)
                {
                    segmentIndex = (segmentIndex + 1) % dashPattern.Count;
                    segmentOffset = 0.0;
                    continue;
                }

                // A whole segment that does not move the position: it is too short for this distance.
                if (hasDrawableSegment)
                {
                    sink.Draw(position, endDistance);
                    lineSubmissions++;
                }

                break;
            }

            if (dash > 0)
            {
                sink.Draw(position, next);
                lineSubmissions++;
            }

            position = next;
            segmentIndex = (segmentIndex + 1) % dashPattern.Count;
            segmentOffset = 0.0;
        }

        return lineSubmissions;
    }

    private static bool ShouldRenderAsSolidFill(CadTransientHatchFill hatchFill, double screenScale)
    {
        var zoom = Math.Max(screenScale, double.Epsilon);
        var scale = Math.Abs(hatchFill.HatchScale);
        if (!double.IsFinite(zoom) || !double.IsFinite(scale) || scale <= double.Epsilon)
            return false;

        var hatchRotation = hatchFill.HatchAngle;
        foreach (var line in hatchFill.Lines)
        {
            var angleRadians = DegreesToRadians(line.Angle) + hatchRotation;
            var direction = new CadVectorD(Math.Cos(angleRadians), Math.Sin(angleRadians)).Normalize();
            if (direction.LengthSquared <= double.Epsilon)
                continue;

            var normal = new CadVectorD(-direction.Y, direction.X);
            var offset = Rotate(line.Offset, hatchRotation) * scale;
            var normalSpacing = Math.Abs(offset.Dot(normal));
            if (normalSpacing <= 1e-6)
                normalSpacing = Math.Max(offset.Length, 1e-6);

            if (normalSpacing * zoom > SolidLodPixelThreshold)
                continue;

            if (line.IsSolidLine)
                return true;

            if (IsDashCycleSubpixel(line, scale, zoom))
                return true;
        }

        return false;
    }

    private static bool IsDashCycleSubpixel(
        CadHatchLineDefinition line,
        double scale,
        double zoom)
    {
        if (line.IsSolidLine)
            return false;

        var dashCycleScreenLength = ResolveDashPatternLength(line.DashPattern, scale) *
                                    Math.Max(zoom, double.Epsilon);
        return dashCycleScreenLength <= SolidLodPixelThreshold;
    }

    private static double ResolveDashPatternLength(
        IReadOnlyList<double> dashPattern,
        double scale)
    {
        var length = 0.0;
        var absoluteScale = Math.Abs(scale);
        foreach (var value in dashPattern)
            length += Math.Abs(value) * absoluteScale;
        return length;
    }

    private static CadRectD ResolveRenderBounds(
        ID2D1DeviceContext deviceContext,
        CadRectD geometryBounds,
        CadViewport viewport,
        CadTransientHatchFill hatchFill,
        double viewMarginPixels)
    {
        // Only the part of the hatch in the view (widened by viewMarginPixels on every side) is drawn. A
        // recording replayed under a transform the current one does not include (chunks, block definitions)
        // passes infinity and keeps the whole hatch; one replayed after a pan passes the pan it allows.
        var visibleLocalBounds = double.IsPositiveInfinity(viewMarginPixels)
            ? CadRectD.Empty
            : ResolveVisibleLocalBounds(deviceContext, viewport, Math.Max(0, viewMarginPixels));
        var renderBounds = visibleLocalBounds.IsEmpty
            ? geometryBounds
            : geometryBounds.Intersection(visibleLocalBounds);
        if (renderBounds.IsEmpty)
            return CadRectD.Empty;

        return renderBounds.Inflate(Math.Max(4.0, hatchFill.HatchScale * 4.0));
    }

    private static CadRectD ResolveVisibleLocalBounds(
        ID2D1DeviceContext deviceContext,
        CadViewport viewport,
        double marginPixels)
    {
        if (viewport.ViewWidth <= 0.0 ||
            viewport.ViewHeight <= 0.0 ||
            !Matrix3x2.Invert(deviceContext.Transform, out var screenToLocal))
        {
            return CadRectD.Empty;
        }

        Span<Vector2> screenCorners =
        [
            new Vector2((float)-marginPixels, (float)-marginPixels),
            new Vector2((float)(viewport.ViewWidth + marginPixels), (float)-marginPixels),
            new Vector2((float)(viewport.ViewWidth + marginPixels), (float)(viewport.ViewHeight + marginPixels)),
            new Vector2((float)-marginPixels, (float)(viewport.ViewHeight + marginPixels))
        ];

        var bounds = CadRectD.Empty;
        foreach (var screenCorner in screenCorners)
        {
            var localPoint = Vector2.Transform(screenCorner, screenToLocal);
            if (!float.IsFinite(localPoint.X) || !float.IsFinite(localPoint.Y))
                return CadRectD.Empty;

            bounds = bounds.ExpandToInclude(new CadPointD(localPoint.X, localPoint.Y));
        }

        return bounds;
    }

    private static CadPointD ResolveOrigin(CadRectD entityBounds, CadTransientHatchFill hatchFill)
    {
        return new CadPointD(
            entityBounds.MinX + hatchFill.HatchOrigin.X,
            entityBounds.MaxY + hatchFill.HatchOrigin.Y);
    }

    private static CadVectorD Rotate(CadVectorD vector, double angleRadians)
    {
        var cos = Math.Cos(angleRadians);
        var sin = Math.Sin(angleRadians);
        return new CadVectorD(
            vector.X * cos - vector.Y * sin,
            vector.X * sin + vector.Y * cos);
    }

    private static double DegreesToRadians(double degrees) => degrees * Math.PI / 180.0;

    private static double PositiveModulo(double value, double divisor)
    {
        var result = value % divisor;
        return result < 0 ? result + divisor : result;
    }

    private static RawRectF ToRawRect(CadRectD bounds)
    {
        return new RawRectF(
            (float)bounds.MinX,
            (float)bounds.MinY,
            (float)bounds.MaxX,
            (float)bounds.MaxY);
    }

    private static Vector2 ToVector2(CadPointD point) => new((float)point.X, (float)point.Y);

    private readonly record struct HatchLineSetResult(
        int LineSubmissions,
        bool WasSimplified);
}

internal enum VectorDashKind
{
    Dashed,
    Solid,
    Empty
}

/// <summary>See <see cref="Direct2DHatchRenderer.ResolveVectorDashPattern"/>.</summary>
internal readonly record struct VectorDashPattern(VectorDashKind Kind, float[] Dashes, double Phase);
