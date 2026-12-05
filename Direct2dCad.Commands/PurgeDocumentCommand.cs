using Direct2dCad.Db;
using Direct2dCad.Db.Cad;
using Direct2dCad.Db.Data.Styles;
using Direct2dCad.Db.Data.Styles.FillStyles;

namespace Direct2dCad.Commands;

/// <summary>What a purge keeps although nothing uses it yet.</summary>
/// <param name="BlockId">A block that must stay, such as the one being edited or inserted.</param>
/// <param name="LayerId">A layer that must stay, such as the one new entities are drawn on.</param>
/// <param name="StyleIds">Styles that must stay, such as the fill and text styles new entities will use.</param>
public sealed record PurgeProtection(
    BlockId? BlockId = null,
    LayerId? LayerId = null,
    IEnumerable<StyleId>? StyleIds = null)
{
    public static PurgeProtection None { get; } = new();
}

/// <summary>
/// Removes unused non-system blocks, unused non-default empty layers, unused styles, unused hatch
/// patterns, and unused non-continuous line types in a single undoable operation.
/// </summary>
public sealed class PurgeDocumentCommand : ICadCommand
{
    private readonly Func<PurgeProtection> _protection;
    private readonly List<CadDetachedBlockDefinition> _removedBlocks = [];
    private readonly List<RemovedLayer> _removedLayers = [];
    private readonly List<CadStyle> _removedStyles = [];
    private readonly List<CadHatchPatternDefinition> _removedHatchPatterns = [];
    private readonly List<CadLineTypeDefinition> _removedLineTypes = [];
    private readonly List<CadDetachedBlockDefinition> _activeBlocks = [];
    private readonly List<RemovedLayer> _activeLayers = [];
    private readonly List<CadStyle> _activeStyles = [];
    private readonly List<CadHatchPatternDefinition> _activeHatchPatterns = [];
    private readonly List<CadLineTypeDefinition> _activeLineTypes = [];
    private bool _executed;

    /// <param name="protectedStyleIds">
    /// Styles to keep although nothing draws with them yet, such as the fill and text styles new entities will use.
    /// The built-in default graphic style is always kept, as Delete Style refuses to remove it.
    /// </param>
    public PurgeDocumentCommand(
        BlockId? protectedBlockId = null,
        LayerId? protectedLayerId = null,
        IEnumerable<StyleId>? protectedStyleIds = null)
        : this(CreateFixedProtection(protectedBlockId, protectedLayerId, protectedStyleIds))
    {
    }

    /// <param name="protection">
    /// Asked on every execute and redo, and by <see cref="FindsNothingToPurge"/>: what must stay can change between an
    /// undo and a redo (the drawing defaults, the current layer, the block being edited), and a redo must not remove
    /// it then. The built-in default graphic style is always kept, as Delete Style refuses to remove it.
    /// </param>
    public PurgeDocumentCommand(Func<PurgeProtection> protection)
    {
        _protection = protection ?? throw new ArgumentNullException(nameof(protection));
    }

    public string Name => "Purge Unused";

    public int PurgedBlockCount => _activeBlocks.Count;
    public int PurgedLayerCount => _activeLayers.Count;
    public int PurgedStyleCount => _activeStyles.Count;
    public int PurgedHatchPatternCount => _activeHatchPatterns.Count;
    public int PurgedLineTypeCount => _activeLineTypes.Count;
    public int TotalPurgedCount =>
        PurgedBlockCount + PurgedLayerCount + PurgedStyleCount + PurgedHatchPatternCount + PurgedLineTypeCount;

    public CadDocumentChangeSet Execute(CadDocument document)
    {
        ArgumentNullException.ThrowIfNull(document);
        var keep = Keep.From(_protection());
        if (_executed)
            return Redo(document, keep);

        try
        {
            // 1. Iteratively detach unreferenced user blocks (detaching a parent block can unreference child blocks).
            var blockProgress = true;
            while (blockProgress)
            {
                blockProgress = false;
                foreach (var blockId in UnusedBlocks(document, keep).ToArray())
                {
                    if (!document.Blocks.ContainsKey(blockId) || document.IsBlockReferenced(blockId))
                        continue;
                    _removedBlocks.Add(document.DetachBlockDefinition(blockId));
                    blockProgress = true;
                }
            }

            // 2. Remove unused non-default empty layers.
            foreach (var layerId in UnusedLayers(document, keep).ToArray())
            {
                if (document.TryGetLayer(layerId, out var layer) && layer is not null)
                    RemoveLayer(document, layer);
            }

            // 3. Remove unused styles (layers were removed first, so layer-only default styles become unused).
            foreach (var styleId in UnusedStyles(document, keep).ToArray())
            {
                if (document.TryGetStyle(styleId, out var style) && style is not null && document.RemoveStyleCore(styleId))
                    _removedStyles.Add(style);
            }

            // 4. Remove unused hatch patterns.
            foreach (var patternId in UnusedHatchPatterns(document).ToArray())
            {
                if (document.TryGetHatchPattern(patternId, out var pattern) && pattern is not null &&
                    document.RemoveHatchPatternCore(patternId))
                {
                    _removedHatchPatterns.Add(pattern);
                }
            }

            // 5. Remove unused non-continuous line types (counted unused once, after the styles went).
            foreach (var lineTypeId in UnusedLineTypes(document).ToArray())
            {
                if (document.LineTypes.TryGetValue(lineTypeId, out var lineType) && document.RemoveLineTypeCore(lineTypeId))
                    _removedLineTypes.Add(lineType);
            }
        }
        catch
        {
            // All or nothing: a failed purge records no history, so nothing it removed may stay removed.
            Restore(document);
            _removedBlocks.Clear();
            _removedLayers.Clear();
            _removedStyles.Clear();
            _removedHatchPatterns.Clear();
            _removedLineTypes.Clear();
            throw;
        }

        _activeBlocks.AddRange(_removedBlocks);
        _activeLayers.AddRange(_removedLayers);
        _activeStyles.AddRange(_removedStyles);
        _activeHatchPatterns.AddRange(_removedHatchPatterns);
        _activeLineTypes.AddRange(_removedLineTypes);
        _executed = true;
        return BuildChangeSet(undo: false);
    }

    /// <summary>
    /// True when executing would remove nothing, so the caller can skip it: an empty purge would still be an undo step
    /// that marks a saved drawing modified and drops the redo history. Each step only frees things for the next one
    /// by removing something, so when no step finds anything in the current document, none would.
    /// </summary>
    public bool FindsNothingToPurge(CadDocument document)
    {
        ArgumentNullException.ThrowIfNull(document);
        var keep = Keep.From(_protection());
        return !UnusedBlocks(document, keep).Any() && !UnusedLayers(document, keep).Any() &&
               !UnusedStyles(document, keep).Any() && !UnusedHatchPatterns(document).Any() &&
               !UnusedLineTypes(document).Any();
    }

    private static IEnumerable<BlockId> UnusedBlocks(CadDocument document, Keep keep) => document.Blocks.Values
        .Where(b => !b.IsSystem && !b.IsReadOnly &&
                    (keep.BlockId is null || !b.Id.Equals(keep.BlockId.Value)) &&
                    !document.IsBlockReferenced(b.Id))
        .Select(b => b.Id);

    private static IEnumerable<LayerId> UnusedLayers(CadDocument document, Keep keep)
    {
        var unused = document.Layers.Values
            .Where(l => !l.Id.Equals(LayerId.Default) &&
                        (keep.LayerId is null || !l.Id.Equals(keep.LayerId.Value)) &&
                        !document.HasEntitiesOnLayer(l.Id))
            .Select(l => l.Id)
            .OrderBy(id => id.Value)
            .ToList();
        // A document must keep a layer. One whose default layer was deleted keeps its oldest empty layer instead of
        // failing on the last removal.
        if (unused.Count > 0 && unused.Count >= document.Layers.Count)
            unused.RemoveAt(0);
        return unused;
    }

    private static IEnumerable<StyleId> UnusedStyles(CadDocument document, Keep keep)
    {
        var stylesInUse = document.GetLiveStyleIdsInUse();
        return document.Styles.Values
            .Where(s => !keep.StyleIds.Contains(s.Id) && !stylesInUse.Contains(s.Id))
            .Select(s => s.Id);
    }

    // Use is counted once per call: counting it per pattern or line type scans every style each time, which made
    // purging the thousands of scaled line types an EXPLODE can leave grow with the square of their count.
    private static IEnumerable<HatchPatternId> UnusedHatchPatterns(CadDocument document)
    {
        var inUse = document.GetHatchPatternIdsInUse();
        return document.HatchPatterns.Values.Where(p => !inUse.Contains(p.Id)).Select(p => p.Id);
    }

    private static IEnumerable<LineTypeId> UnusedLineTypes(CadDocument document)
    {
        var inUse = document.GetLineTypeIdsInUse();
        return document.LineTypes.Values
            .Where(lt => !lt.Id.Equals(LineTypeId.Continuous) && !inUse.Contains(lt.Id))
            .Select(lt => lt.Id);
    }

    public CadDocumentChangeSet Undo(CadDocument document)
    {
        ArgumentNullException.ThrowIfNull(document);
        if (!_executed || TotalPurgedCount == 0)
            return CadDocumentChangeSet.Empty;

        Restore(document);
        return BuildChangeSet(undo: true);
    }

    /// <summary>Puts back whatever of the recorded items is missing, in exact reverse dependency order.</summary>
    private void Restore(CadDocument document)
    {
        // Line types -> hatch patterns -> styles -> layers -> blocks.
        // One batch: adding each line type back on its own checks its name against every line type.
        document.AddLineTypesCore(_removedLineTypes.Where(lineType => !document.LineTypes.ContainsKey(lineType.Id)).ToArray());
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
            var (layer, priority) = _removedLayers[i];
            if (document.Layers.ContainsKey(layer.Id))
                continue;
            document.AddLayerCore(layer);
            // As Delete Layer: the layer's own draw-order priority comes back with it.
            if (priority is { } value)
                document.DocumentSettings.LayerDrawingPriority.SetPriority(layer.Id, value);
        }
        var restoredBlock = false;
        for (var i = _removedBlocks.Count - 1; i >= 0; i--)
        {
            if (!document.Blocks.ContainsKey(_removedBlocks[i].Definition.Id))
            {
                // One bounds refresh for all of them: each walks every block reference in the document.
                document.RestoreBlockDefinition(_removedBlocks[i], refreshBounds: false);
                restoredBlock = true;
            }
        }
        if (restoredBlock)
            document.RefreshBlockReferenceBounds();
    }

    private CadDocumentChangeSet Redo(CadDocument document, Keep keep)
    {
        if (_removedBlocks.Count == 0 && _removedLayers.Count == 0 && _removedStyles.Count == 0 &&
            _removedHatchPatterns.Count == 0 && _removedLineTypes.Count == 0)
        {
            return CadDocumentChangeSet.Empty;
        }

        var redoneBlocks = new List<CadDetachedBlockDefinition>();
        var redoneLayers = new List<RemovedLayer>();
        var redoneStyles = new List<CadStyle>();
        var redoneHatchPatterns = new List<CadHatchPatternDefinition>();
        var redoneLineTypes = new List<CadLineTypeDefinition>();

        // What must stay is asked again: an item protected or used since the undo stays, and so does whatever it
        // needs (a kept block's nested blocks, a kept layer's default style, a kept style's pattern and line type).
        try
        {
            for (var i = 0; i < _removedBlocks.Count; i++)
            {
                var blockId = _removedBlocks[i].Definition.Id;
                if (document.Blocks.ContainsKey(blockId) && keep.BlockId != blockId && !document.IsBlockReferenced(blockId))
                {
                    var detached = document.DetachBlockDefinition(blockId);
                    _removedBlocks[i] = detached;
                    redoneBlocks.Add(detached);
                }
            }
            foreach (var removedLayer in _removedLayers)
            {
                var (layer, _) = removedLayer;
                if (document.Layers.ContainsKey(layer.Id) && keep.LayerId != layer.Id &&
                    !document.HasEntitiesOnLayer(layer.Id) && document.Layers.Count > 1)
                {
                    document.RemoveLayer(layer.Id);
                    document.DocumentSettings.LayerDrawingPriority.RemovePriority(layer.Id);
                    redoneLayers.Add(removedLayer);
                }
            }
            var stylesInUse = document.GetLiveStyleIdsInUse();
            foreach (var style in _removedStyles)
            {
                if (document.Styles.ContainsKey(style.Id) && !keep.StyleIds.Contains(style.Id) && !stylesInUse.Contains(style.Id))
                {
                    if (document.RemoveStyleCore(style.Id))
                        redoneStyles.Add(style);
                }
            }
            var patternsInUse = document.GetHatchPatternIdsInUse();
            foreach (var pattern in _removedHatchPatterns)
            {
                if (document.HatchPatterns.ContainsKey(pattern.Id) && !patternsInUse.Contains(pattern.Id))
                {
                    if (document.RemoveHatchPatternCore(pattern.Id))
                        redoneHatchPatterns.Add(pattern);
                }
            }
            var lineTypesInUse = document.GetLineTypeIdsInUse();
            foreach (var lineType in _removedLineTypes)
            {
                if (document.LineTypes.ContainsKey(lineType.Id) && !lineTypesInUse.Contains(lineType.Id))
                {
                    if (document.RemoveLineTypeCore(lineType.Id))
                        redoneLineTypes.Add(lineType);
                }
            }
        }
        catch
        {
            Restore(document);
            throw;
        }

        _activeBlocks.Clear();
        _activeBlocks.AddRange(redoneBlocks);
        _activeLayers.Clear();
        _activeLayers.AddRange(redoneLayers);
        _activeStyles.Clear();
        _activeStyles.AddRange(redoneStyles);
        _activeHatchPatterns.Clear();
        _activeHatchPatterns.AddRange(redoneHatchPatterns);
        _activeLineTypes.Clear();
        _activeLineTypes.AddRange(redoneLineTypes);

        return BuildChangeSet(undo: false);
    }

    private void RemoveLayer(CadDocument document, CadLayer layer)
    {
        var priorities = document.DocumentSettings.LayerDrawingPriority;
        int? priority = priorities.Priorities.TryGetValue(layer.Id, out var value) ? value : null;
        if (!document.RemoveLayer(layer.Id))
            return;
        _removedLayers.Add(new RemovedLayer(layer, priority));
        // A priority left behind for a removed layer would be saved with the drawing (Delete Layer drops it too).
        priorities.RemovePriority(layer.Id);
    }

    private CadDocumentChangeSet BuildChangeSet(bool undo)
    {
        if (TotalPurgedCount == 0)
            return CadDocumentChangeSet.Empty;

        var blockEntityIds = _activeBlocks.SelectMany(b => b.Entities.Select(e => e.Id)).ToArray();
        var changes = blockEntityIds.Length > 0
            ? CadDocumentChangeSet.ForEntities(blockEntityIds, undo ? CadEntityChangeKind.Created : CadEntityChangeKind.Deleted)
            : CadDocumentChangeSet.Empty;

        if (_activeBlocks.Count > 0)
            changes = changes.WithDocumentStructureChanged();
        if (_activeLayers.Count > 0)
            changes = changes.WithTableChanges(CadDocumentTableChangeKind.LayerMetadata);
        if (_activeStyles.Count > 0 || _activeHatchPatterns.Count > 0 || _activeLineTypes.Count > 0)
            changes = changes.WithTableChanges(CadDocumentTableChangeKind.Styles);
        return changes;
    }

    private static Func<PurgeProtection> CreateFixedProtection(
        BlockId? protectedBlockId,
        LayerId? protectedLayerId,
        IEnumerable<StyleId>? protectedStyleIds)
    {
        var protection = new PurgeProtection(protectedBlockId, protectedLayerId, protectedStyleIds?.ToArray());
        return () => protection;
    }

    private readonly record struct RemovedLayer(CadLayer Layer, int? Priority);

    /// <summary>The protection resolved for one run, with the built-in default graphic style always kept.</summary>
    private sealed record Keep(BlockId? BlockId, LayerId? LayerId, HashSet<StyleId> StyleIds)
    {
        public static Keep From(PurgeProtection? protection)
        {
            protection ??= PurgeProtection.None;
            return new Keep(protection.BlockId, protection.LayerId, [StyleId.DefaultGraphic, .. protection.StyleIds ?? []]);
        }
    }
}
