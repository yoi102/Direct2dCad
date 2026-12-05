using Direct2dCad.Db;
using Direct2dCad.Db.Cad;
using Direct2dCad.Db.Data.Entities;

namespace Direct2dCad.Commands;

/// <summary>
/// Copies layer, color/graphic style, line weight, stroke style, fill style, opacity, and text style
/// from a source entity onto one or more target entities in a single undoable operation.
/// Each target takes only what both it and the source have: an image, OLE object or dimension has no graphic style,
/// line weight or stroke style of its own, and only curves have a stroke style.
/// </summary>
public sealed class MatchPropertiesCommand : ICadCommand
{
    private readonly EntityId _sourceEntityId;
    private readonly EntityId[] _targetEntityIds;
    private readonly Dictionary<EntityId, TargetSnapshot> _previous = [];

    public MatchPropertiesCommand(EntityId sourceEntityId, IEnumerable<EntityId> targetEntityIds)
    {
        _sourceEntityId = sourceEntityId;
        _targetEntityIds = (targetEntityIds ?? throw new ArgumentNullException(nameof(targetEntityIds)))
            .Where(id => !id.Equals(sourceEntityId))
            .Distinct()
            .ToArray();
        if (_targetEntityIds.Length == 0)
            throw new ArgumentException("At least one distinct target entity is required.", nameof(targetEntityIds));
    }

    public string Name => "Match Properties";

    /// <summary>
    /// False after a run whose source is on a locked or frozen layer. The source is only read, so it may sit there,
    /// but nothing can be added to such a layer: the targets keep their own layer and take every other property.
    /// </summary>
    public bool MatchedLayer { get; private set; } = true;

    public CadDocumentChangeSet Execute(CadDocument document)
    {
        ArgumentNullException.ThrowIfNull(document);
        var source = document.GetEntity(_sourceEntityId);
        if (source.IsErased)
            throw new InvalidOperationException($"Source entity is erased: {_sourceEntityId}");

        CadCommandEntityAccess.EnsureEditable(document, _targetEntityIds);
        var matchesLayer = CadEntityAccessPolicy.CanAddToLayer(document, source.LayerId);

        _previous.Clear();
        var sourceHasGraphicStyle = source is ICadGraphicStyledEntity;
        var sourceHasStrokeStyle = CadEntityCapabilities.SupportsStrokeStyle(source);
        var sourceGraphicStyleId = source.GetGraphicStyleId();
        var sourceFillStyleId = source.GetFillStyleId();
        var sourceTextStyleId = source is CadText sourceText ? sourceText.TextStyleId : null;
        double? sourceOpacity = source switch
        {
            CadImage img => img.Opacity,
            CadOleObject ole => ole.Opacity,
            _ => null
        };

        foreach (var targetId in _targetEntityIds)
        {
            var target = document.GetEntity(targetId);
            _previous[targetId] = new TargetSnapshot(
                target.LayerId,
                target.ColorSource,
                target.GetGraphicStyleId(),
                target.LineWeight,
                target.UseLayerLineWeight,
                target.StrokeStyle,
                target.GetFillStyleId(),
                target is CadText t ? t.TextStyleId : null,
                target is CadImage ti ? ti.Opacity : target is CadOleObject to ? to.Opacity : null);

            if (matchesLayer && !target.LayerId.Equals(source.LayerId))
                document.ChangeEntityLayer(target.Id, source.LayerId);
            // Colour source, graphic style and line weight together make up how a styled entity is stroked
            // (Set Entity Color Source refuses entities without a graphic style).
            if (sourceHasGraphicStyle && target is ICadGraphicStyledEntity)
            {
                target.SetColorSource(source.ColorSource);
                target.SetGraphicStyleId(sourceGraphicStyleId);
                target.SetLineWeightState(source.LineWeight, source.UseLayerLineWeight);
            }
            if (sourceHasStrokeStyle && CadEntityCapabilities.SupportsStrokeStyle(target))
                target.SetStrokeStyle(source.StrokeStyle);
            if (CadEntityCapabilities.SupportsFill(target) && CadEntityCapabilities.SupportsFill(source))
                target.SetFillStyleId(sourceFillStyleId);
            if (target is CadText && source is CadText)
                document.SetTextEntityStyle(target.Id, sourceTextStyleId);
            if (sourceOpacity is { } opacity)
            {
                if (target is CadImage targetImage)
                    targetImage.SetOpacity(opacity);
                else if (target is CadOleObject targetOle)
                    targetOle.SetOpacity(opacity);
            }
        }

        MatchedLayer = matchesLayer;
        return BuildChangeSet(document, _targetEntityIds, source is CadText);
    }

    public CadDocumentChangeSet Undo(CadDocument document)
    {
        ArgumentNullException.ThrowIfNull(document);
        if (_previous.Count == 0)
            return CadDocumentChangeSet.Empty;

        var restoredTextStyle = false;
        foreach (var (targetId, snap) in _previous)
        {
            var target = document.GetEntity(targetId);
            if (!target.LayerId.Equals(snap.LayerId))
                document.ChangeEntityLayer(target.Id, snap.LayerId);
            target.SetColorSource(snap.ColorSource);
            if (target is ICadGraphicStyledEntity)
                target.SetGraphicStyleId(snap.GraphicStyleId);
            target.SetLineWeightState(snap.LineWeight, snap.UseLayerLineWeight);
            target.SetStrokeStyle(snap.StrokeStyle);
            if (target is ICadFillStyledEntity)
                target.SetFillStyleId(snap.FillStyleId);
            if (target is CadText text && text.TextStyleId != snap.TextStyleId)
            {
                document.SetTextEntityStyle(target.Id, snap.TextStyleId);
                restoredTextStyle = true;
            }
            if (snap.Opacity is { } opacity)
            {
                if (target is CadImage targetImage)
                    targetImage.SetOpacity(opacity);
                else if (target is CadOleObject targetOle)
                    targetOle.SetOpacity(opacity);
            }
        }

        return BuildChangeSet(document, _previous.Keys, restoredTextStyle);
    }

    private static CadDocumentChangeSet BuildChangeSet(
        CadDocument document,
        IEnumerable<EntityId> targetIds,
        bool includeTextGeometry)
    {
        const CadEntityChangeKind baseKind =
            CadEntityChangeKind.Layer | CadEntityChangeKind.Appearance | CadEntityChangeKind.Fill | CadEntityChangeKind.Opacity;
        if (!includeTextGeometry)
            return CadDocumentChangeSet.ForEntities(targetIds, baseKind);
        var changes = targetIds
            .Select(id => new CadEntityChange(
                id,
                document.TryGetEntity(id, out var entity) && entity is CadText
                    ? baseKind | CadEntityChangeKind.Geometry
                    : baseKind))
            .ToArray();
        return new CadDocumentChangeSet(changes);
    }

    private readonly record struct TargetSnapshot(
        LayerId LayerId,
        CadColorSource ColorSource,
        StyleId? GraphicStyleId,
        CadLineWeight? LineWeight,
        bool UseLayerLineWeight,
        CadStrokeStyle StrokeStyle,
        StyleId? FillStyleId,
        StyleId? TextStyleId,
        double? Opacity);
}
