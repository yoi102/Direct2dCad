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
        bool vectorOutput = false)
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
                    isLevelOfDetailEnabled);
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

        public void Draw(Vector2 start, Vector2 end, ID2D1Brush brush, float strokeWidth)
        {
            if (DeviceSpace)
            {
                _context.DrawLine(
                    Vector2.Transform(start, _toDevice),
                    Vector2.Transform(end, _toDevice),
                    brush,
                    strokeWidth * _widthScale);
                return;
            }

            _context.DrawLine(start, end, brush, strokeWidth);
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
        bool isLevelOfDetailEnabled)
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
        var indexStep = Math.Max(1.0, Math.Ceiling(lineSetCount / MaxLineSetsPerFamily));
        var dashPatternLength = line.IsSolidLine
            ? 0.0
            : ResolveDashPatternLength(line.DashPattern, hatchStyle.HatchScale);
        var drawAsSolidLine = line.IsSolidLine ||
                              isLevelOfDetailEnabled &&
                              dashPatternLength * Math.Max(zoom, double.Epsilon) <=
                              SolidLodPixelThreshold;
        var alongStep = offset.Dot(direction);
        if (!drawAsSolidLine)
        {
            var renderedLineSetCount = Math.Ceiling(lineSetCount / indexStep);
            var alongSpan = Math.Max(0.0, maxAlongOrigin - minAlongOrigin + margin * 2.0);
            var estimatedDashSubmissions = renderedLineSetCount *
                                           Math.Ceiling(alongSpan / Math.Max(dashPatternLength, 1e-6)) *
                                           Math.Max(1, line.DashPattern.Count);
            var submissionBudget = isLevelOfDetailEnabled
                ? MaximumLodDashSubmissionsPerFamily
                : MaximumDashSubmissionsPerFamily;
            drawAsSolidLine = estimatedDashSubmissions > submissionBudget;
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

        return new HatchLineSetResult(
            lineSubmissions,
            !line.IsSolidLine && drawAsSolidLine);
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
        if (endDistance <= startDistance || patternLength <= 1e-6)
            return 0;

        var lineSubmissions = 0;
        var absoluteScale = Math.Abs(scale);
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
            var dash = dashPattern[segmentIndex];
            var segmentLength = Math.Abs(dash) * absoluteScale;
            if (segmentLength <= 1e-6)
            {
                if (dash >= 0)
                {
                    var point = basePoint + direction * position;
                    lines.Draw(
                        ToVector2(point),
                        ToVector2(point + direction * Math.Max(strokeWidth, 0.01f)),
                        brush,
                        strokeWidth);
                    lineSubmissions++;
                }

                segmentIndex = (segmentIndex + 1) % dashPattern.Count;
                segmentOffset = 0.0;
                continue;
            }

            var next = Math.Min(endDistance, position + segmentLength - segmentOffset);
            if (dash > 0 && next > position)
            {
                lines.Draw(
                    ToVector2(basePoint + direction * position),
                    ToVector2(basePoint + direction * next),
                    brush,
                    strokeWidth);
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
