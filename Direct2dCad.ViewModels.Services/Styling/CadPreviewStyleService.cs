using Direct2dCad.Client.Common.Settings;
using Direct2dCad.Db;
using Direct2dCad.Db.Cad;
using Direct2dCad.Db.Data.Entities;
using Direct2dCad.Db.Data.Styles;
using Direct2dCad.Db.Data.Styles.FillStyles;
using Direct2dCad.Rendering;
using Direct2dCad.Rendering.Handles;
using Direct2dCad.Rendering.Transient;

namespace Direct2dCad.ViewModels.Services.Styling;

internal readonly struct CadPreviewStyleService(
    CadDocument document,
    CadUserSettings userSettings,
    bool keepEntityStrokeWidthScreenConstant = true,
    double entityLineWeightWorldScale = 1.0)
{
    public CadHandleSceneBuildOptions CreateHandleSceneBuildOptions()
    {
        var interaction = userSettings.Interaction;
        return CadHandleSceneBuildOptions.Default with
        {
            SelectionOutlineStyle = CadHandleStyle.SelectionOutline with
            {
                StrokeColor = interaction.SelectedEntityStrokeColor,
                StrokeWidth = interaction.SelectedEntityStrokeWidth
            },
            GripStyle = CadHandleStyle.Grip with
            {
                StrokeColor = interaction.GripStrokeColor,
                FillColor = interaction.GripFillColor,
                Size = interaction.GripSize,
                StrokeWidth = interaction.GripStrokeWidth
            }
        };
    }

    public CadTransientStyle CreateSelectionWindowStyle()
    {
        var interaction = userSettings.Interaction;
        return CadTransientStyle.SelectionWindow with
        {
            StrokeColor = interaction.SelectionWindowStrokeColor,
            FillColor = interaction.SelectionWindowFillColor,
            StrokeWidth = interaction.SelectionWindowStrokeWidth
        };
    }

    public CadTransientStyle CreateSelectionCrossingStyle()
    {
        var interaction = userSettings.Interaction;
        return CadTransientStyle.SelectionCrossing with
        {
            StrokeColor = interaction.SelectionCrossingStrokeColor,
            FillColor = interaction.SelectionCrossingFillColor,
            StrokeWidth = interaction.SelectionCrossingStrokeWidth
        };
    }

    public CadTransientStyle CreateEntityPreviewStyle(
        CadColor strokeColor,
        CadLineWeight lineWeight,
        CadLineWeight layerLineWeight,
        StyleId? fillStyleId = null)
    {
        var fill = ResolveTransientFill(fillStyleId);
        return new CadTransientStyle(
            strokeColor,
            ResolvePreviewStrokeWidth(lineWeight, layerLineWeight),
            CadTransientLinePattern.Solid,
            fill.FillColor,
            KeepStrokeWidthScreenConstant: keepEntityStrokeWidthScreenConstant,
            HatchFill: fill.HatchFill,
            GradientFill: fill.GradientFill);
    }

    /// <summary>
    /// The preview of an entity about to be drawn with a fill default, whose style may not exist until the entity
    /// does; nothing is looked up or created for it.
    /// </summary>
    public CadTransientStyle CreateDrawingPreviewStyle(
        CadColor strokeColor,
        CadLineWeight lineWeight,
        CadLineWeight layerLineWeight,
        FillStyleChoice? fill)
    {
        var (fillColor, hatchFill, gradientFill) = ToTransientFill(FillStyleCatalog.DescribeFill(document, fill));
        return new CadTransientStyle(
            strokeColor,
            ResolvePreviewStrokeWidth(lineWeight, layerLineWeight),
            CadTransientLinePattern.Solid,
            fillColor,
            KeepStrokeWidthScreenConstant: keepEntityStrokeWidthScreenConstant,
            HatchFill: hatchFill,
            GradientFill: gradientFill);
    }

    public CadTransientStyle CreateEntityPreviewStyle(CadEntity entity)
    {
        var layer = document.TryGetLayer(entity.LayerId, out var resolvedLayer) && resolvedLayer is not null
            ? resolvedLayer
            : document.GetLayer(LayerId.Default);
        var graphic = ResolveEntityGraphicStyle(entity, layer);
        var strokeColor = entity.ColorSource == CadColorSource.Explicit
            ? graphic?.StrokeColor ?? ResolveLayerStrokeColor(layer)
            : ResolveLayerStrokeColor(layer);
        var lineWeight = ResolveEntityLineWeight(entity, graphic, layer);

        var fill = ResolveTransientFill(entity.GetEffectiveFillStyleId());
        CadStrokeStyle? strokeStyle = entity.StrokeStyle == CadStrokeStyle.Default
            ? null
            : entity.StrokeStyle;
        // A line type gives the dashes and the entity's own caps and join still apply, as the renderer draws it.
        CadLineTypeDefinition? lineType = null;
        if (graphic is not null &&
            graphic.LineTypeId != LineTypeId.Continuous &&
            document.LineTypes.TryGetValue(graphic.LineTypeId, out var resolvedLineType))
        {
            lineType = resolvedLineType;
        }

        return new CadTransientStyle(
            strokeColor,
            ResolvePreviewStrokeWidth(lineWeight, layer.LineWeight),
            CadTransientLinePattern.Solid,
            fill.FillColor,
            KeepStrokeWidthScreenConstant: keepEntityStrokeWidthScreenConstant,
            HatchFill: fill.HatchFill,
            StrokeStyle: strokeStyle,
            LineType: lineType,
            GradientFill: fill.GradientFill);
    }

    public CadTransientStyle CreateDrawingAuxiliaryStyle(CadColor strokeColor)
    {
        return CadTransientStyle.Construction with
        {
            StrokeColor = strokeColor,
            StrokeWidth = 1.0,
            LinePattern = CadTransientLinePattern.Dash,
            FillColor = null
        };
    }

    public CadTransientStyle CreateGripAuxiliaryStyle()
    {
        return CadTransientStyle.Construction with
        {
            StrokeColor = userSettings.Interaction.GripPreviewStrokeColor,
            StrokeWidth = userSettings.Interaction.GripPreviewStrokeWidth,
            LinePattern = CadTransientLinePattern.Dash,
            FillColor = null
        };
    }

    public CadColor ResolveLayerStrokeColor(CadLayer layer)
    {
        return layer.DefaultGraphicStyleId is { } styleId &&
               document.TryGetStyle(styleId, out var style) &&
               style is CadGraphicStyle graphic
            ? graphic.StrokeColor
            : layer.Color;
    }

    public static double ResolveLineWeightDisplayValue(CadLineWeight lineWeight)
    {
        return lineWeight.IsByLayer || lineWeight.Value <= 0
            ? CadLineWeight.Default.Value
            : lineWeight.Value;
    }

    private (CadColor? FillColor, CadTransientHatchFill? HatchFill, CadTransientGradientFill? GradientFill) ResolveTransientFill(
        StyleId? fillStyleId)
    {
        if (fillStyleId is not { } styleId ||
            !document.TryGetStyle(styleId, out var style))
        {
            return (null, null, null);
        }

        if (style is CadGradientFillStyle { IsSolid: true } fillStyle)
        {
            var color = fillStyle.Stops[0].Color;
            return (color.IsTransparent ? null : color, null, null);
        }

        // Several colours: the preview lays the gradient out over the shape as the committed entity does
        // (Direct2DGradientFillBrush); it showed no fill at all.
        if (style is CadGradientFillStyle { Stops.Count: > 0 } gradient)
            return (null, null, CadTransientGradientFill.From(gradient));

        if (style is CadHatchFillStyle hatchStyle &&
            document.TryGetHatchPattern(hatchStyle.PatternId, out var pattern) &&
            pattern is not null)
        {
            return (null, new CadTransientHatchFill(
                hatchStyle.ForegroundColor,
                hatchStyle.HatchScale,
                hatchStyle.HatchAngle,
                hatchStyle.HatchOrigin,
                pattern.Lines.ToArray()), null);
        }

        return (null, null, null);
    }

    // What ResolveTransientFill gives for the style the drawn entity will get.
    private static (CadColor? FillColor, CadTransientHatchFill? HatchFill, CadTransientGradientFill? GradientFill) ToTransientFill(
        FillStyleAppearance? appearance)
    {
        return appearance switch
        {
            FillStyleAppearance.Solid solid => (solid.Color.IsTransparent ? null : solid.Color, null, null),
            FillStyleAppearance.Gradient { Style.Stops.Count: > 0 } gradient =>
                (null, null, CadTransientGradientFill.From(gradient.Style)),
            FillStyleAppearance.Hatch hatch =>
                (null, new CadTransientHatchFill(hatch.Color, hatch.Scale, hatch.Angle, hatch.Origin, hatch.Lines.ToArray()), null),
            _ => (null, null, null)
        };
    }

    private CadGraphicStyle? ResolveEntityGraphicStyle(CadEntity entity, CadLayer layer)
    {
        var styleId = entity.GetGraphicStyleId() ?? layer.DefaultGraphicStyleId;
        return styleId is { } graphicStyleId &&
               document.TryGetStyle(graphicStyleId, out var style) &&
               style is CadGraphicStyle graphic
            ? graphic
            : null;
    }

    private static CadLineWeight ResolveEntityLineWeight(
        CadEntity entity,
        CadGraphicStyle? graphic,
        CadLayer layer)
    {
        if (entity.UseLayerLineWeight)
            return layer.LineWeight;

        return entity.LineWeight switch
        {
            { IsByLayer: false } explicitWeight => explicitWeight,
            { IsByLayer: true } => layer.LineWeight,
            _ => graphic?.LineWeight is { IsByLayer: false } styleWeight
                ? styleWeight
                : layer.LineWeight
        };
    }

    private double ResolvePreviewStrokeWidth(CadLineWeight lineWeight, CadLineWeight layerLineWeight)
    {
        var resolved = lineWeight.IsByLayer ? layerLineWeight : lineWeight;
        var millimeters = ResolveLineWeightDisplayValue(resolved);
        if (keepEntityStrokeWidthScreenConstant)
            return CadLineWeightDisplay.ToDips(millimeters);

        var worldScale = double.IsFinite(entityLineWeightWorldScale) &&
                         entityLineWeightWorldScale > double.Epsilon
            ? entityLineWeightWorldScale
            : 1.0;
        return millimeters * worldScale;
    }
}
