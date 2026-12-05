using Direct2dCad.Db;
using Direct2dCad.Db.Cad;
using Direct2dCad.Db.Data.Entities;
using Direct2dCad.Db.Data.Styles;
using Direct2dCad.Db.Geometry;

namespace Direct2dCad.HitTesting;

internal static class CadHitTestStyleResolver
{
    public static double ResolveStrokeHitPadding(
        CadDocument document,
        CadEntity entity,
        CadHitTestOptions options,
        LayerId? inheritedLayerId = null)
    {
        if (!HasStrokeEdge(entity))
            return 0.0;

        return ResolveWorldStrokeWidth(document, entity, options, inheritedLayerId) * 0.5;
    }

    /// <summary>The entity's line weight before the view converts it to a world width; false for entities without a stroked edge.</summary>
    public static bool TryResolveModelStrokeWidth(
        CadDocument document,
        CadEntity entity,
        out double modelStrokeWidth,
        LayerId? inheritedLayerId = null)
    {
        var effectiveLayerId = ResolveEffectiveLayerId(entity, inheritedLayerId);
        if (!HasStrokeEdge(entity) || !document.TryGetLayer(effectiveLayerId, out var layer) || layer is null)
        {
            modelStrokeWidth = 0;
            return false;
        }

        modelStrokeWidth = ResolveModelStrokeWidth(document, entity, layer);
        return true;
    }

    public static bool HasInheritedLayerStroke(CadEntity entity) =>
        HasStrokeEdge(entity) && entity.LayerId.Equals(LayerId.Default);

    public static double ResolveLayerModelStrokeWidth(CadDocument document, LayerId layerId)
    {
        if (!document.TryGetLayer(layerId, out var layer) || layer is null)
            return 0.0;
        var graphic = layer.DefaultGraphicStyleId is { } graphicStyleId &&
                      document.TryGetStyle(graphicStyleId, out var style) &&
                      style is CadGraphicStyle g
            ? g
            : null;
        return Math.Max(
            ResolveModelStrokeWidth(null, useLayerLineWeight: true, styleWeight: null, layer.LineWeight),
            ResolveModelStrokeWidth(null, useLayerLineWeight: false, graphic?.LineWeight, layer.LineWeight));
    }

    public static double ResolveLayerStrokeHitPadding(
        CadDocument document,
        LayerId layerId,
        CadHitTestOptions options) =>
        options.ResolveWorldStrokeWidth(ResolveLayerModelStrokeWidth(document, layerId)) * 0.5;

    public static CadRectD InflateByStroke(
        CadDocument document,
        CadEntity entity,
        CadHitTestOptions options)
    {
        var padding = ResolveStrokeHitPadding(document, entity, options);
        return padding <= 0 ? entity.Bounds : entity.Bounds.Inflate(padding);
    }

    private static LayerId ResolveEffectiveLayerId(CadEntity entity, LayerId? inheritedLayerId) =>
        inheritedLayerId is { } inherited && entity.LayerId.Equals(LayerId.Default)
            ? inherited
            : entity.LayerId;

    private static bool HasStrokeEdge(CadEntity entity)
    {
        return entity is CadLine or
            CadCircle or
            CadEllipse or
            CadEllipseArc or
            CadRectangle or
            CadArc or
            CadPolyline or
            CadSpline or
            CadCompositePath or CadRegion or
            CadShapeText or
            CadDimension;
    }

    private static double ResolveWorldStrokeWidth(
        CadDocument document,
        CadEntity entity,
        CadHitTestOptions options,
        LayerId? inheritedLayerId = null)
    {
        var layer = document.GetLayer(ResolveEffectiveLayerId(entity, inheritedLayerId));
        return options.ResolveWorldStrokeWidth(ResolveModelStrokeWidth(document, entity, layer));
    }

    private static double ResolveModelStrokeWidth(
        CadDocument document,
        CadEntity entity,
        CadLayer layer)
    {
        var graphic = ResolveGraphicStyle(document, entity, layer);
        return ResolveModelStrokeWidth(
            entity.LineWeight,
            entity.UseLayerLineWeight,
            graphic?.LineWeight,
            layer.LineWeight);
    }

    private static CadGraphicStyle? ResolveGraphicStyle(
        CadDocument document,
        CadEntity entity,
        CadLayer layer)
    {
        var styleId = entity.GetGraphicStyleId() ?? layer.DefaultGraphicStyleId;
        return styleId is { } graphicStyleId &&
               document.TryGetStyle(graphicStyleId, out var style) &&
               style is CadGraphicStyle graphic
            ? graphic
            : null;
    }

    private static double ResolveModelStrokeWidth(
        CadLineWeight? entityWeight,
        bool useLayerLineWeight,
        CadLineWeight? styleWeight,
        CadLineWeight layerWeight)
    {
        var weight = useLayerLineWeight
            ? layerWeight
            : entityWeight switch
            {
                { IsByLayer: false } explicitWeight => explicitWeight,
                { IsByLayer: true } => layerWeight,
                _ => styleWeight is { IsByLayer: false }
                    ? styleWeight.Value
                    : layerWeight
            };

        if (weight.IsByLayer || weight.Value <= 0)
            weight = CadLineWeight.Default;

        return Math.Max(weight.Value, 0.01);
    }
}
