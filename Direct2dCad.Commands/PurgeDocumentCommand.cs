using Direct2dCad.Db;
using Direct2dCad.Db.Cad;
using Direct2dCad.Db.Data.Styles;
using Direct2dCad.Db.Data.Styles.FillStyles;

namespace Direct2dCad.Commands;

/// <summary>
/// Removes unused non-system blocks, unused non-default empty layers, unused styles, unused hatch
/// patterns, and unused non-continuous line types in a single undoable operation.
/// </summary>
public sealed class PurgeDocumentCommand : ICadCommand
{
    private readonly BlockId? _protectedBlockId;
    private readonly LayerId? _protectedLayerId;
    private readonly List<CadDetachedBlockDefinition> _removedBlocks = [];
    private readonly List<CadLayer> _removedLayers = [];
    private readonly List<CadStyle> _removedStyles = [];
    private readonly List<CadHatchPatternDefinition> _removedHatchPatterns = [];
    private readonly List<CadLineTypeDefinition> _removedLineTypes = [];
    private bool _executed;

    public PurgeDocumentCommand(BlockId? protectedBlockId = null, LayerId? protectedLayerId = null)
    {
        _protectedBlockId = protectedBlockId;
        _protectedLayerId = protectedLayerId;
    }

    public string Name => "Purge Unused";

    public int PurgedBlockCount => _removedBlocks.Count;
    public int PurgedLayerCount => _removedLayers.Count;
    public int PurgedStyleCount => _removedStyles.Count;
    public int PurgedHatchPatternCount => _removedHatchPatterns.Count;
    public int PurgedLineTypeCount => _removedLineTypes.Count;
    public int TotalPurgedCount =>
        PurgedBlockCount + PurgedLayerCount + PurgedStyleCount + PurgedHatchPatternCount + PurgedLineTypeCount;

    public CadDocumentChangeSet Execute(CadDocument document)
    {
        ArgumentNullException.ThrowIfNull(document);
        if (_executed)
            return Redo(document);

        // 1. Iteratively detach unreferenced user blocks (detaching a parent block can unreference child blocks).
        var blockProgress = true;
        while (blockProgress)
        {
            blockProgress = false;
            var candidateIds = document.Blocks.Values
                .Where(b => !b.IsSystem && !b.IsReadOnly &&
                            (_protectedBlockId is null || !b.Id.Equals(_protectedBlockId.Value)) &&
                            !document.IsBlockReferenced(b.Id))
                .Select(b => b.Id)
                .ToArray();
            foreach (var blockId in candidateIds)
            {
                if (!document.Blocks.ContainsKey(blockId) || document.IsBlockReferenced(blockId))
                    continue;
                _removedBlocks.Add(document.DetachBlockDefinition(blockId));
                blockProgress = true;
            }
        }

        // 2. Remove unused non-default empty layers.
        var layerIds = document.Layers.Values
            .Where(l => !l.Id.Equals(LayerId.Default) &&
                        (_protectedLayerId is null || !l.Id.Equals(_protectedLayerId.Value)) &&
                        !document.HasEntitiesOnLayer(l.Id))
            .Select(l => l.Id)
            .ToArray();
        foreach (var layerId in layerIds)
        {
            if (document.TryGetLayer(layerId, out var layer) && layer is not null && document.RemoveLayer(layerId))
                _removedLayers.Add(layer);
        }

        // 3. Remove unused styles (layers were removed first, so layer-only default styles become unused).
        var styleIds = document.Styles.Values
            .Where(s => document.GetLiveStyleReferenceCount(s.Id) == 0)
            .Select(s => s.Id)
            .ToArray();
        foreach (var styleId in styleIds)
        {
            if (document.TryGetStyle(styleId, out var style) && style is not null && document.RemoveStyleCore(styleId))
                _removedStyles.Add(style);
        }

        // 4. Remove unused hatch patterns.
        var patternIds = document.HatchPatterns.Values
            .Where(p => document.GetHatchPatternReferenceCount(p.Id) == 0)
            .Select(p => p.Id)
            .ToArray();
        foreach (var patternId in patternIds)
        {
            if (document.TryGetHatchPattern(patternId, out var pattern) && pattern is not null &&
                document.RemoveHatchPatternCore(patternId))
            {
                _removedHatchPatterns.Add(pattern);
            }
        }

        // 5. Remove unused non-continuous line types.
        var lineTypeIds = document.LineTypes.Values
            .Where(lt => !lt.Id.Equals(LineTypeId.Continuous) && document.GetLineTypeReferenceCount(lt.Id) == 0)
            .Select(lt => lt.Id)
            .ToArray();
        foreach (var lineTypeId in lineTypeIds)
        {
            if (document.LineTypes.TryGetValue(lineTypeId, out var lineType) && document.RemoveLineType(lineTypeId))
                _removedLineTypes.Add(lineType);
        }

        _executed = true;
        return BuildChangeSet(undo: false);
    }

    public CadDocumentChangeSet Undo(CadDocument document)
    {
        ArgumentNullException.ThrowIfNull(document);
        if (!_executed || TotalPurgedCount == 0)
            return CadDocumentChangeSet.Empty;

        // Restore in exact reverse dependency order: line types -> hatch patterns -> styles -> layers -> blocks.
        for (var i = _removedLineTypes.Count - 1; i >= 0; i--)
        {
            if (!document.LineTypes.ContainsKey(_removedLineTypes[i].Id))
                document.AddLineTypeCore(_removedLineTypes[i]);
        }
        for (var i = _removedHatchPatterns.Count - 1; i >= 0; i--)
        {
            if (!document.HatchPatterns.ContainsKey(_removedHatchPatterns[i].Id))
                document.AddHatchPatternCore(_removedHatchPatterns[i]);
        }
        for (var i = _removedStyles.Count - 1; i >= 0; i--)
        {
            if (!document.Styles.ContainsKey(_removedStyles[i].Id))
                document.AddStyleCore(_removedStyles[i]);
        }
        for (var i = _removedLayers.Count - 1; i >= 0; i--)
        {
            if (!document.Layers.ContainsKey(_removedLayers[i].Id))
                document.AddLayerCore(_removedLayers[i]);
        }
        for (var i = _removedBlocks.Count - 1; i >= 0; i--)
        {
            if (!document.Blocks.ContainsKey(_removedBlocks[i].Definition.Id))
                document.RestoreBlockDefinition(_removedBlocks[i]);
        }

        return BuildChangeSet(undo: true);
    }

    private CadDocumentChangeSet Redo(CadDocument document)
    {
        if (TotalPurgedCount == 0)
            return CadDocumentChangeSet.Empty;

        for (var i = 0; i < _removedBlocks.Count; i++)
        {
            if (document.Blocks.ContainsKey(_removedBlocks[i].Definition.Id))
                _removedBlocks[i] = document.DetachBlockDefinition(_removedBlocks[i].Definition.Id);
        }
        foreach (var layer in _removedLayers)
        {
            if (document.Layers.ContainsKey(layer.Id))
                document.RemoveLayer(layer.Id);
        }
        foreach (var style in _removedStyles)
        {
            if (document.Styles.ContainsKey(style.Id))
                document.RemoveStyleCore(style.Id);
        }
        foreach (var pattern in _removedHatchPatterns)
        {
            if (document.HatchPatterns.ContainsKey(pattern.Id))
                document.RemoveHatchPatternCore(pattern.Id);
        }
        foreach (var lineType in _removedLineTypes)
        {
            if (document.LineTypes.ContainsKey(lineType.Id))
                document.RemoveLineType(lineType.Id);
        }

        return BuildChangeSet(undo: false);
    }

    private CadDocumentChangeSet BuildChangeSet(bool undo)
    {
        if (TotalPurgedCount == 0)
            return CadDocumentChangeSet.Empty;

        var blockEntityIds = _removedBlocks.SelectMany(b => b.Entities.Select(e => e.Id)).ToArray();
        var changes = blockEntityIds.Length > 0
            ? CadDocumentChangeSet.ForEntities(blockEntityIds, undo ? CadEntityChangeKind.Created : CadEntityChangeKind.Deleted)
            : CadDocumentChangeSet.Empty;

        if (_removedBlocks.Count > 0)
            changes = changes.WithDocumentStructureChanged();
        if (_removedLayers.Count > 0)
            changes = changes.WithTableChanges(CadDocumentTableChangeKind.LayerMetadata);
        if (_removedStyles.Count > 0 || _removedHatchPatterns.Count > 0 || _removedLineTypes.Count > 0)
            changes = changes.WithTableChanges(CadDocumentTableChangeKind.Styles);
        return changes;
    }
}
