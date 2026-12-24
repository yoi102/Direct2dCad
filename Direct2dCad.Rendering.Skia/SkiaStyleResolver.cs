using Direct2dCad.Db.Cad;
using Direct2dCad.Db.Data.Entities;
using Direct2dCad.Db.Data.Styles;
using Direct2dCad.Db.Data.Styles.FillStyles;
using Direct2dCad.Db.Geometry;
using Direct2dCad.Rendering.Transient;
using SkiaSharp;

namespace Direct2dCad.Rendering.Skia;

internal readonly record struct SkiaBlockStyle(
    CadLayer EffectiveLayer,
    CadColor ReferenceColor,
    float ReferenceStrokeWidth,
    CadLineTypeDefinition? ReferenceLineType);

internal readonly record struct SkiaEntityAppearance(
    CadLayer EffectiveLayer,
    CadColor StrokeColor,
    float ModelStrokeWidth,
    CadLineTypeDefinition? LineType,
    CadColor? SolidFillColor,
    CadGradientFillStyle? GradientFill,
    CadTransientHatchFill? HatchFill);

internal static class SkiaStyleResolver
{
    public static SKColor ToSKColor(CadColor color) => new(color.R, color.G, color.B, color.A);

    public static SKMatrix ToSKMatrix(CadMatrixD m) => new(
        (float)m.M11, (float)m.M21, (float)m.OffsetX,
        (float)m.M12, (float)m.M22, (float)m.OffsetY,
        0f, 0f, 1f);

    public static CadMatrixD ViewportTransform(CadViewport viewport, double pixelScale = 1.0)
    {
        var s = double.IsFinite(pixelScale) && pixelScale > 0 ? pixelScale : 1.0;
        return CadMatrixD.CreateScale(viewport.Zoom * s, -viewport.Zoom * s) *
               CadMatrixD.CreateTranslation(viewport.Offset.X * s, viewport.Offset.Y * s);
    }

    public static bool TryResolveEntityAppearance(
        CadDocument document,
        CadEntity entity,
        SkiaBlockStyle? blockStyle,
        out SkiaEntityAppearance appearance)
    {
        appearance = default;
        if (entity.IsErased || !entity.IsVisible)
            return false;

        if (!document.TryGetLayer(entity.LayerId, out var rawLayer) || rawLayer is null)
            return false;

        var isLayerZero = blockStyle.HasValue && string.Equals(rawLayer.Name, "0", StringComparison.OrdinalIgnoreCase);
        var effectiveLayer = isLayerZero ? blockStyle!.Value.EffectiveLayer : rawLayer;
        if (!effectiveLayer.IsVisible || effectiveLayer.IsFrozen)
            return false;

        CadGraphicStyle? graphicStyle = null;
        if (entity.GetGraphicStyleId() is { } gId &&
            document.TryGetStyle(gId, out var resolvedStyle) &&
            resolvedStyle is CadGraphicStyle gs)
        {
            graphicStyle = gs;
        }

        // Resolve stroke color (ByLayer / ByBlock / Explicit).
        var strokeColor = entity.ColorSource switch
        {
            CadColorSource.ByBlock when blockStyle is { } b => b.ReferenceColor,
            CadColorSource.ByBlock => effectiveLayer.Color,
            CadColorSource.Explicit when graphicStyle is not null => graphicStyle.StrokeColor,
            CadColorSource.Explicit => effectiveLayer.Color,
            _ => effectiveLayer.Color
        };

        // Resolve model stroke width (mm).
        float modelStrokeWidth;
        if (entity.UseLayerLineWeight)
        {
            modelStrokeWidth = (float)ResolveLayerLineWeight(effectiveLayer);
        }
        else if (entity.LineWeight is { IsByLayer: false } lw)
        {
            modelStrokeWidth = (float)lw.Value;
        }
        else if (graphicStyle is not null && !graphicStyle.LineWeight.IsByLayer)
        {
            modelStrokeWidth = (float)graphicStyle.LineWeight.Value;
        }
        else
        {
            modelStrokeWidth = (float)ResolveLayerLineWeight(effectiveLayer);
        }

        // Resolve custom line type.
        CadLineTypeDefinition? lineType = null;
        if (graphicStyle is not null &&
            document.LineTypes.TryGetValue(graphicStyle.LineTypeId, out var lt) &&
            lt is { IsContinuous: false })
        {
            lineType = lt;
        }
        else if (blockStyle is { ReferenceLineType: { IsContinuous: false } blockLt } && isLayerZero)
        {
            lineType = blockLt;
        }

        // Resolve fill (solid / gradient / hatch).
        CadColor? solidFill = null;
        CadGradientFillStyle? gradientFill = null;
        CadTransientHatchFill? hatchFill = null;
        if (entity.GetEffectiveFillStyleId() is { } fillId &&
            document.TryGetStyle(fillId, out var fStyle) &&
            fStyle is CadFillStyle fillStyle)
        {
            switch (fillStyle)
            {
                case CadGradientFillStyle grad when grad.IsSolid:
                    solidFill = grad.Stops[0].Color;
                    break;
                case CadGradientFillStyle grad:
                    gradientFill = grad;
                    break;
                case CadHatchFillStyle hatch when document.TryGetHatchPattern(hatch.PatternId, out var pattern) && pattern is not null:
                    hatchFill = new CadTransientHatchFill(
                        hatch.ForegroundColor,
                        hatch.GetEffectiveScale(1.0),
                        hatch.HatchAngle,
                        hatch.HatchOrigin,
                        pattern.Lines);
                    break;
            }
        }

        appearance = new SkiaEntityAppearance(
            effectiveLayer,
            strokeColor,
            modelStrokeWidth,
            lineType,
            solidFill,
            gradientFill,
            hatchFill);
        return true;
    }

    public static double ResolveLayerLineWeight(CadLayer layer) =>
        layer.LineWeight is { IsByLayer: false } lw && lw.Value > 0
            ? lw.Value
            : CadLineWeight.DefaultMillimeters;

    public static float ResolveStrokeWidth(
        float modelWidth,
        CadViewport viewport,
        CadRenderOptions options,
        double blockStrokeScale = 1.0)
    {
        var zoom = Math.Max((float)viewport.Zoom, float.Epsilon);
        var worldScale = double.IsFinite(options.EntityLineWeightWorldScale) && options.EntityLineWeightWorldScale > double.Epsilon
            ? (float)options.EntityLineWeightWorldScale
            : 1.0f;
        var width = options.KeepStrokeWidthScreenConstant
            ? CadLineWeightDisplay.ToDipsSingle(modelWidth) / zoom
            : modelWidth * worldScale;
        width = Math.Max(width, (float)Math.Max(options.MinimumScreenStrokeWidth, 0.0) / zoom);
        return blockStrokeScale > 1e-9 ? (float)(width / blockStrokeScale) : width;
    }

    public static float ResolveTransientStrokeWidth(CadTransientStyle style, CadViewport viewport)
    {
        var zoom = Math.Max((float)viewport.Zoom, float.Epsilon);
        var width = style.KeepStrokeWidthScreenConstant
            ? (float)Math.Max(style.StrokeWidth, 0.0) / zoom
            : (float)Math.Max(style.StrokeWidth, 0.0);
        return Math.Max(width, (float)Math.Max(style.MinimumScreenStrokeWidth, 0.0) / zoom);
    }

    public static SKStrokeCap ToStrokeCap(CadStrokeCap cap) => cap switch
    {
        CadStrokeCap.Round => SKStrokeCap.Round,
        CadStrokeCap.Square => SKStrokeCap.Square,
        _ => SKStrokeCap.Butt
    };

    public static SKStrokeJoin ToStrokeJoin(CadStrokeLineJoin join) => join switch
    {
        CadStrokeLineJoin.Bevel => SKStrokeJoin.Bevel,
        CadStrokeLineJoin.Round => SKStrokeJoin.Round,
        _ => SKStrokeJoin.Miter
    };

    public static SKPathEffect? CreateDashEffect(
        CadStrokeStyle strokeStyle,
        CadLineTypeDefinition? lineType,
        float strokeWidth)
    {
        if (strokeWidth <= 0 || !float.IsFinite(strokeWidth))
            strokeWidth = 1f;

        if (lineType is { IsContinuous: false } custom && custom.DashPattern.Count > 0)
        {
            var raw = custom.DashPattern;
            var intervals = new List<float>(raw.Count * 2);
            foreach (var v in raw)
            {
                var abs = (float)Math.Abs(v);
                if (abs < strokeWidth * 0.1f)
                    abs = strokeWidth;
                intervals.Add(abs);
            }

            if (intervals.Count % 2 != 0)
                intervals.Add(strokeWidth * 2f);
            return intervals.Count >= 2 ? SKPathEffect.CreateDash(intervals.ToArray(), 0f) : null;
        }

        var dash = strokeStyle.DashStyle;
        if (dash == CadStrokeDashStyle.Solid)
            return null;

        var w = Math.Max(strokeWidth, 1e-6f);
        float[] pattern = dash switch
        {
            CadStrokeDashStyle.Dash => [4f * w, 2f * w],
            CadStrokeDashStyle.Dot => [w, 2f * w],
            CadStrokeDashStyle.DashDot => [4f * w, 2f * w, w, 2f * w],
            CadStrokeDashStyle.DashDotDot => [4f * w, 2f * w, w, 2f * w, w, 2f * w],
            _ => []
        };
        return pattern.Length >= 2 ? SKPathEffect.CreateDash(pattern, 0f) : null;
    }

    public static SKPathEffect? CreateTransientDashEffect(CadTransientStyle style, float strokeWidth)
    {
        if (style.LineType is { IsContinuous: false } lt)
            return CreateDashEffect(style.StrokeStyle ?? CadStrokeStyle.Default, lt, strokeWidth);
        if (style.StrokeStyle is { DashStyle: not CadStrokeDashStyle.Solid } ss)
            return CreateDashEffect(ss, null, strokeWidth);

        var w = Math.Max(strokeWidth, 1e-6f);
        return style.LinePattern switch
        {
            CadTransientLinePattern.Dash => SKPathEffect.CreateDash([4f * w, 2f * w], 0f),
            CadTransientLinePattern.Dot => SKPathEffect.CreateDash([w, 2f * w], 0f),
            CadTransientLinePattern.DashDot => SKPathEffect.CreateDash([4f * w, 2f * w, w, 2f * w], 0f),
            _ => null
        };
    }

    public static SKShader? CreateGradientShader(
        CadRectD frameBounds,
        CadGradientKind kind,
        IReadOnlyList<CadGradientStop> stops,
        double gradientAngle,
        double gradientScale,
        bool isCentered,
        CadPointD gradientOrigin,
        CadPointD localOrigin = default)
    {
        if (frameBounds.IsEmpty || stops.Count < 2)
            return null;

        var localFrame = localOrigin == default
            ? frameBounds
            : frameBounds.Translate(new CadVectorD(-localOrigin.X, -localOrigin.Y));

        var colors = new SKColor[stops.Count];
        var positions = new float[stops.Count];
        for (var i = 0; i < stops.Count; i++)
        {
            colors[i] = ToSKColor(stops[i].Color);
            positions[i] = (float)stops[i].Offset;
        }

        var gradToFrame = CadGradientFillLayout.GetGradientToFrame(localFrame, gradientScale, isCentered, gradientOrigin);
        var localMatrix = ToSKMatrix(gradToFrame);

        if (kind == CadGradientKind.Radial)
        {
            return SKShader.CreateRadialGradient(
                new SKPoint((float)CadGradientFillLayout.RadialCenter.X, (float)CadGradientFillLayout.RadialCenter.Y),
                (float)CadGradientFillLayout.RadialRadius,
                colors,
                positions,
                SKShaderTileMode.Clamp,
                localMatrix);
        }

        var (start, end) = CadGradientFillLayout.GetLinearAxis(gradientAngle);
        return SKShader.CreateLinearGradient(
            new SKPoint((float)start.X, (float)start.Y),
            new SKPoint((float)end.X, (float)end.Y),
            colors,
            positions,
            SKShaderTileMode.Clamp,
            localMatrix);
    }
}
