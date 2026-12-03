using Direct2dCad.Db.Data.Entities;
using Direct2dCad.Db.Data.Styles;
using Direct2dCad.Db.Data.Styles.FillStyles;
using Direct2dCad.Db.Geometry;

namespace Direct2dCad.Db.Cad;

public sealed partial class CadDocument
{
    public StyleId CreateGraphicStyle(
        string name,
        CadColor strokeColor,
        CadLineWeight lineWeight,
        LineTypeId lineTypeId)
    {
        ValidateLineType(lineTypeId);
        var style = new CadGraphicStyle(
            _ids.NewStyleId(),
            name,
            strokeColor,
            lineWeight,
            lineTypeId);

        AddStyleCore(style);
        return style.Id;
    }

    public StyleId CreateTextStyle(
        string name,
        string fontFamily,
        double textHeight,
        double widthFactor = 1.0,
        double obliqueAngle = 0.0,
        bool isBold = false,
        bool isItalic = false)
    {
        var style = new CadTextStyle(
            _ids.NewStyleId(),
            name,
            fontFamily,
            textHeight,
            widthFactor,
            obliqueAngle,
            isBold,
            isItalic);

        AddStyleCore(style);
        return style.Id;
    }

    public HatchPatternId CreateHatchPattern(
        string name,
        IEnumerable<CadHatchLineDefinition> lines,
        string description = "")
    {
        var pattern = new CadHatchPatternDefinition(
            _ids.NewHatchPatternId(),
            name,
            lines,
            description);

        AddHatchPatternCore(pattern);
        return pattern.Id;
    }

    public StyleId CreateHatchFillStyle(
        string name,
        HatchPatternId patternId,
        CadColor foregroundColor,
        double hatchScale = 1.0,
        double hatchAngle = 0.0,
        CadPointD? hatchOrigin = null,
        bool isAnnotative = false)
    {
        ValidateHatchPattern(patternId);

        var style = new CadHatchFillStyle(
            _ids.NewStyleId(),
            name,
            patternId,
            foregroundColor,
            hatchScale,
            hatchAngle,
            hatchOrigin,
            isAnnotative);

        AddStyleCore(style);
        return style.Id;
    }

    public StyleId CreateGradientFillStyle(
        string name,
        CadGradientKind gradientKind,
        IEnumerable<CadGradientStop> stops,
        double gradientAngle = 0.0,
        double gradientScale = 1.0,
        CadPointD? gradientOrigin = null,
        bool isCentered = true)
    {
        var style = new CadGradientFillStyle(
            _ids.NewStyleId(),
            name,
            gradientKind,
            stops,
            gradientAngle,
            gradientScale,
            gradientOrigin,
            isCentered);

        AddStyleCore(style);
        return style.Id;
    }

    public StyleId CreateSolidFillStyle(string name, CadColor color)
    {
        var style = CadGradientFillStyle.CreateSolid(_ids.NewStyleId(), name, color);
        AddStyleCore(style);
        return style.Id;
    }

    public void SetHatchStylePattern(StyleId styleId, HatchPatternId patternId)
    {
        ValidateHatchPattern(patternId);
        GetStyle<CadHatchFillStyle>(styleId).SetPatternInternal(patternId);
    }

    public void RenameStyle(StyleId styleId, string name)
    {
        var style = GetStyle<CadStyle>(styleId);
        ValidateUniqueStyleName(name, styleId);
        style.Rename(name);
    }

    public int GetStyleReferenceCount(StyleId styleId)
    {
        var count = _layers.Values.Count(layer => layer.DefaultGraphicStyleId == styleId);
        count += _entities.Values.Count(entity => ReferencesStyle(entity, styleId));
        return count;
    }

    /// <summary>
    /// Counts layers and entities that are not erased and use the style. Erased entities only
    /// wait for a redo, which brings the style back first, so undo may remove a style they use.
    /// </summary>
    public int GetLiveStyleReferenceCount(StyleId styleId)
    {
        var count = _layers.Values.Count(layer => layer.DefaultGraphicStyleId == styleId);
        count += _entities.Values.Count(entity => !entity.IsErased && ReferencesStyle(entity, styleId));
        return count;
    }

    /// <summary>
    /// The styles <see cref="GetLiveStyleReferenceCount"/> counts as used, in one pass over layers and entities: asking
    /// per style scans every entity each time (1,101 styles over 1M entities took 21 s).
    /// </summary>
    public HashSet<StyleId> GetLiveStyleIdsInUse()
    {
        var used = new HashSet<StyleId>();
        foreach (var layer in _layers.Values)
        {
            if (layer.DefaultGraphicStyleId is { } layerStyleId)
                used.Add(layerStyleId);
        }
        foreach (var entity in _entities.Values)
        {
            if (entity.IsErased)
                continue;
            if (entity.GetGraphicStyleId() is { } graphicStyleId)
                used.Add(graphicStyleId);
            if (entity.GetFillStyleId() is { } fillStyleId)
                used.Add(fillStyleId);
            if (entity is CadText { TextStyleId: { } textStyleId })
                used.Add(textStyleId);
        }
        return used;
    }

    public int GetHatchPatternReferenceCount(HatchPatternId patternId) =>
        _styles.Values.OfType<CadHatchFillStyle>().Count(style => style.PatternId == patternId);

    /// <summary>
    /// The hatch patterns <see cref="GetHatchPatternReferenceCount"/> counts as used, in one pass over the styles.
    /// </summary>
    public HashSet<HatchPatternId> GetHatchPatternIdsInUse() =>
        _styles.Values.OfType<CadHatchFillStyle>().Select(style => style.PatternId).ToHashSet();

    public bool TryGetStyle(StyleId styleId, out CadStyle? style) => _styles.TryGetValue(styleId, out style);

    public bool TryGetHatchPattern(HatchPatternId patternId, out CadHatchPatternDefinition? pattern) => _hatchPatterns.TryGetValue(patternId, out pattern);

    public TStyle GetStyle<TStyle>(StyleId styleId) where TStyle : CadStyle
    {
        if (!_styles.TryGetValue(styleId, out var style))
            throw new KeyNotFoundException($"Style does not exist: {styleId}");

        if (style is not TStyle typedStyle)
            throw new InvalidOperationException($"Style {styleId} is {style.GetType().Name}, but requested {typeof(TStyle).Name}.");

        return typedStyle;
    }

    public CadHatchPatternDefinition GetHatchPattern(HatchPatternId patternId)
    {
        if (!_hatchPatterns.TryGetValue(patternId, out var pattern))
            throw new KeyNotFoundException($"Hatch pattern does not exist: {patternId}");

        return pattern;
    }

    internal void AddStyleCore(CadStyle style)
    {
        ArgumentNullException.ThrowIfNull(style);

        if (_styles.ContainsKey(style.Id))
            throw new InvalidOperationException($"Style already exists: {style.Id}");

        ValidateStyleReferences(style);
        _styles.Add(style.Id, style);
        _ids.RegisterExisting(style.Id);
    }

    internal bool RemoveStyleCore(StyleId styleId) => _styles.Remove(styleId);

    internal void AddHatchPatternCore(CadHatchPatternDefinition pattern)
    {
        ArgumentNullException.ThrowIfNull(pattern);

        if (_hatchPatterns.ContainsKey(pattern.Id))
            throw new InvalidOperationException($"Hatch pattern already exists: {pattern.Id}");

        _hatchPatterns.Add(pattern.Id, pattern);
        _ids.RegisterExisting(pattern.Id);
    }

    internal bool RemoveHatchPatternCore(HatchPatternId patternId) => _hatchPatterns.Remove(patternId);

    private static bool ReferencesStyle(CadEntity entity, StyleId styleId) =>
        entity.GetGraphicStyleId() == styleId ||
        entity.GetFillStyleId() == styleId ||
        entity is CadText text && text.TextStyleId == styleId;
}
