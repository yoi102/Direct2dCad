namespace Direct2dCad.Db.Data.Entities;

/// <summary>
/// An entity drawn with a graphic style (stroke colour, weight and line type). Every entity type whose
/// capabilities include <see cref="CadEntityCapability.GraphicStyle"/> implements it, and only those.
/// </summary>
public interface ICadGraphicStyledEntity
{
    StyleId? GraphicStyleId { get; }

    internal void SetGraphicStyleInternal(StyleId? styleId);
}

/// <summary>
/// A curve that can carry a fill style. The fill is drawn and hit only while the curve is closed;
/// see <see cref="CadEntityStyles.GetEffectiveFillStyleId"/>.
/// </summary>
public interface ICadFillStyledEntity
{
    StyleId? FillStyleId { get; }

    internal void SetFillStyleInternal(StyleId? styleId);
}

/// <summary>Style access for any entity, without switching on its concrete type.</summary>
public static class CadEntityStyles
{
    /// <summary>The entity's own graphic style, or null when it has none or cannot have one.</summary>
    public static StyleId? GetGraphicStyleId(this CadEntity entity) =>
        entity is ICadGraphicStyledEntity styled ? styled.GraphicStyleId : null;

    /// <summary>The entity's stored fill style, or null when it has none or cannot have one, closed or not.</summary>
    public static StyleId? GetFillStyleId(this CadEntity entity) =>
        entity is ICadFillStyledEntity styled ? styled.FillStyleId : null;

    /// <summary>
    /// The fill style that applies now: an open curve keeps its fill style but shows no fill, so closing it again
    /// brings the fill back. Only an edit that cuts a closed curve open for good (trim, break) drops the style.
    /// </summary>
    public static StyleId? GetEffectiveFillStyleId(this CadEntity entity) =>
        entity is Curve { IsClosed: true } and ICadFillStyledEntity styled ? styled.FillStyleId : null;

    internal static void SetGraphicStyleId(this CadEntity entity, StyleId? styleId)
    {
        ArgumentNullException.ThrowIfNull(entity);
        if (entity is not ICadGraphicStyledEntity styled)
            throw new NotSupportedException($"Entity type has no graphic style: {entity.GetType().Name}");

        styled.SetGraphicStyleInternal(styleId);
    }

    internal static void SetFillStyleId(this CadEntity entity, StyleId? styleId)
    {
        ArgumentNullException.ThrowIfNull(entity);
        if (entity is not ICadFillStyledEntity styled)
            throw new NotSupportedException($"Entity type has no fill style: {entity.GetType().Name}");

        styled.SetFillStyleInternal(styleId);
    }
}
