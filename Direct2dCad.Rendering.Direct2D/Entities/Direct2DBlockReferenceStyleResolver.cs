using Direct2dCad.Db;
using Direct2dCad.Db.Cad;
using Direct2dCad.Db.Data.Entities;
using Direct2dCad.Db.Data.Styles;
using Direct2dCad.Db.Geometry;
using Direct2dCad.Rendering.Direct2D.Resources;

namespace Direct2dCad.Rendering.Direct2D.Entities;

internal static class Direct2DBlockReferenceStyleResolver
{
    public static bool TryResolve(
        CadDocument document,
        Direct2DBlockReferenceRenderState reference,
        Direct2DBlockRenderStyle? parentStyle,
        out Direct2DBlockRenderStyle style)
    {
        if (!document.TryGetLayer(reference.LayerId, out var ownLayer) || ownLayer is null)
        {
            style = default;
            return false;
        }

        var effectiveLayer =
            reference.LayerId.Equals(LayerId.Default) && parentStyle is { } containingStyle
                ? containingStyle.EffectiveLayer
                : ownLayer;
        var layerStyle = ResolveGraphicStyle(document, effectiveLayer.DefaultGraphicStyleId);
        var layerColor = layerStyle?.StrokeColor ?? effectiveLayer.Color;
        var referenceColor = reference.ColorSource switch
        {
            CadColorSource.Explicit =>
                ResolveGraphicStrokeColor(document, reference.GraphicStyleId) ?? layerColor,
            CadColorSource.ByBlock when parentStyle is { } containingReferenceStyle =>
                containingReferenceStyle.ReferenceColor,
            _ => layerColor
        };
        var layerLineType = layerStyle is not null &&
                            document.LineTypes.TryGetValue(layerStyle.LineTypeId, out var lineType) &&
                            !lineType.IsContinuous
            ? lineType
            : null;

        style = new Direct2DBlockRenderStyle(effectiveLayer, referenceColor, layerColor, layerStyle, layerLineType);
        return true;
    }

    /// <summary>
    /// The colour a block gives a child in place of the one its resources were built with, or null to keep it. On
    /// layer 0 the block's effective layer stands in for layer 0: a ByLayer child, and an explicitly coloured one
    /// without a graphic style of its own (which falls back to its layer's colour, Direct2DResourceCache
    /// .ResolveStrokeColor), take that layer's colour, as in SVG/PDF export (CadExportGeometryHelper
    /// .TryResolveAppearance) and EXPLODE.
    /// </summary>
    public static CadColor? ResolveChildStrokeColor(
        CadDocument document,
        CadEntity child,
        Direct2DBlockRenderStyle referenceStyle)
    {
        return child.ColorSource switch
        {
            CadColorSource.ByBlock => referenceStyle.ReferenceColor,
            CadColorSource.ByLayer when child.LayerId.Equals(LayerId.Default) => referenceStyle.EffectiveLayerColor,
            CadColorSource.Explicit when child.LayerId.Equals(LayerId.Default) &&
                                         ResolveGraphicStyle(document, child.GetGraphicStyleId()) is null =>
                referenceStyle.EffectiveLayerColor,
            _ => null
        };
    }

    /// <summary>
    /// The line weight and line type a block gives a child on layer 0, whose resources were built with layer 0 as
    /// its layer. The block's effective layer stands in for layer 0, as it does for the colour: the child takes that
    /// layer's line weight and, without a graphic style of its own, the weight and line type of that layer's default
    /// style. This is AutoCAD's rule and what print, SVG/PDF export and EXPLODE do
    /// (CadExportGeometryHelper.TryResolveAppearance). That line type replaces the child's own dash style, whose caps
    /// and join still apply, and a continuous one leaves the child its own dash style, as in
    /// <see cref="Direct2DResourceCache"/>. Children on other layers keep what their resources hold.
    /// </summary>
    public static Direct2DBlockChildStroke ResolveChildStroke(
        CadDocument document,
        CadEntity child,
        Direct2DBlockRenderStyle referenceStyle)
    {
        var layer = referenceStyle.EffectiveLayer;
        // Under a layer-0 reference outside any block the resources are already right.
        if (!child.LayerId.Equals(LayerId.Default) || layer.Id.Equals(LayerId.Default))
            return default;

        var ownStyleId = child.GetGraphicStyleId();
        float? strokeWidth = null;
        if (child.UseLayerLineWeight)
        {
            strokeWidth = ResolveLayerStrokeWidth(layer);
        }
        else if (child.LineWeight is null)
        {
            // No weight of its own: its graphic style's, else its layer's.
            var graphic = ownStyleId is { } styleId
                ? ResolveGraphicStyle(document, styleId)
                : referenceStyle.EffectiveLayerStyle;
            strokeWidth = graphic?.LineWeight is { IsByLayer: false } styleWeight
                ? ResolveStrokeWidth(styleWeight)
                : ResolveLayerStrokeWidth(layer);
        }

        Direct2DLineTypeOverride? lineType =
            ownStyleId is null &&
            Direct2DResourceCache.UsesStrokeStyle(child)
                ? new Direct2DLineTypeOverride(referenceStyle.EffectiveLayerLineType)
                : null;
        return new Direct2DBlockChildStroke(strokeWidth, lineType);
    }

    public static bool IsVisible(
        CadDocument document,
        CadEntity entity,
        Direct2DBlockRenderStyle referenceStyle,
        CadRenderOptions options)
    {
        var layer = entity.LayerId.Equals(LayerId.Default)
            ? referenceStyle.EffectiveLayer
            : document.TryGetLayer(entity.LayerId, out var childLayer)
                ? childLayer
                : null;

        return !entity.IsErased &&
               entity.IsVisible &&
               !options.HiddenEntityIds.Contains(entity.Id) &&
               layer is { IsVisible: true, IsFrozen: false };
    }

    public static float ResolveLayerStrokeWidth(CadLayer layer) => ResolveStrokeWidth(layer.LineWeight);

    // As Direct2DResourceCache.ResolveStrokeWidth: a ByLayer or empty weight left over is the default weight.
    private static float ResolveStrokeWidth(CadLineWeight weight)
    {
        if (weight.IsByLayer || weight.Value <= 0)
            weight = CadLineWeight.Default;

        return (float)Math.Max(weight.Value, 0.01);
    }

    private static CadColor? ResolveGraphicStrokeColor(
        CadDocument document,
        StyleId? styleId)
    {
        return ResolveGraphicStyle(document, styleId)?.StrokeColor;
    }

    private static CadGraphicStyle? ResolveGraphicStyle(CadDocument document, StyleId? styleId)
    {
        return styleId is { } id &&
               document.TryGetStyle(id, out var style) &&
               style is CadGraphicStyle graphic
            ? graphic
            : null;
    }
}

/// <summary>
/// What <see cref="Direct2DBlockReferenceStyleResolver.ResolveChildStroke"/> gives a block child in place of its
/// resources' stroke: a line weight (model width) and a line type, each null to keep the resources' own.
/// </summary>
internal readonly record struct Direct2DBlockChildStroke(
    float? StrokeWidth,
    Direct2DLineTypeOverride? LineType);

/// <summary>
/// A graphic line type to draw an entity with in place of the one its resources were built with; a null
/// <see cref="LineType"/> draws it continuous.
/// </summary>
internal readonly record struct Direct2DLineTypeOverride(CadLineTypeDefinition? LineType)
{
    /// <summary>The graphic line type <paramref name="resources"/> are drawn with under <paramref name="lineTypeOverride"/>.</summary>
    public static CadLineTypeDefinition? Resolve(
        Direct2DLineTypeOverride? lineTypeOverride,
        Direct2DResourceCache.EntityResourceBucket resources) =>
        lineTypeOverride is { } replacement ? replacement.LineType : resources.GraphicLineType;

    /// <summary>
    /// True when <paramref name="resources"/> are drawn with a graphic line type, which geometry realizations and the
    /// visible-part polyline stroke do not support (their keys and clipping ignore dashes).
    /// </summary>
    public static bool HasLineType(
        Direct2DLineTypeOverride? lineTypeOverride,
        Direct2DResourceCache.EntityResourceBucket resources) =>
        lineTypeOverride is { } replacement
            ? replacement.LineType is not null
            : resources.GraphicLineTypeStrokeStyle is not null;
}

internal readonly record struct Direct2DBlockReferenceRenderState(
    BlockId DefinitionBlockId,
    CadPointD Position,
    double RotationRadians,
    double ScaleX,
    double ScaleY,
    LayerId LayerId,
    CadColorSource ColorSource,
    StyleId? GraphicStyleId)
{
    public static Direct2DBlockReferenceRenderState From(CadBlockReference reference) => new(
        reference.DefinitionBlockId,
        reference.Position,
        reference.RotationRadians,
        reference.ScaleX,
        reference.ScaleY,
        reference.LayerId,
        reference.ColorSource,
        reference.GraphicStyleId);
}
