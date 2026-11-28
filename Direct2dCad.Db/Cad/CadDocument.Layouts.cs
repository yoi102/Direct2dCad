using Direct2dCad.Db.Geometry;

namespace Direct2dCad.Db.Cad;

public sealed partial class CadDocument
{
    public LayoutId CreateLayout(
        string name,
        double paperWidth = 420,
        double paperHeight = 297,
        bool createDefaultViewport = true)
    {
        ValidateUniqueLayoutName(name);
        CadLayout.ValidatePaper(paperWidth, paperHeight, 10, 10, 10, 10);
        var layoutId = _ids.NewLayoutId();
        var paperSpaceBlockId = CreateBlockDefinition(
            $"*PaperSpace_{layoutId.Value}",
            CadPointD.Origin,
            CadBlockKind.SystemSpace,
            isReadOnly: true);
        var layout = new CadLayout(layoutId, name, paperSpaceBlockId, paperWidth, paperHeight);
        if (createDefaultViewport)
        {
            layout.AddViewport(new CadLayoutViewport(
                _ids.NewLayoutViewportId(),
                layout.PrintableBounds,
                CadPointD.Origin,
                scale: 1));
        }

        AddLayoutCore(layout);
        return layout.Id;
    }

    public void RenameLayout(LayoutId layoutId, string name)
    {
        ValidateUniqueLayoutName(name, layoutId);
        GetLayout(layoutId).Rename(name);
    }

    public CadLayout DetachLayout(LayoutId layoutId)
    {
        if (_layouts.Count <= 1)
            throw new InvalidOperationException("Document must contain at least one paper layout.");
        if (!_layouts.Remove(layoutId, out var layout))
            throw new KeyNotFoundException($"Layout not found: {layoutId}");
        return layout;
    }

    public void RestoreLayout(CadLayout layout)
    {
        ArgumentNullException.ThrowIfNull(layout);
        ValidateUniqueLayoutName(layout.Name);
        if (!_blocks.ContainsKey(layout.PaperSpaceBlockId))
            AddBlockCore(new CadBlockDefinition(
                layout.PaperSpaceBlockId,
                $"*PaperSpace_{layout.Id.Value}",
                CadPointD.Origin,
                CadBlockKind.SystemSpace,
                isReadOnly: true));
        AddLayoutCore(layout);
    }

    public void SetLayoutPaper(
        LayoutId layoutId,
        double width,
        double height,
        double marginLeft,
        double marginTop,
        double marginRight,
        double marginBottom)
    {
        GetLayout(layoutId).SetPaper(
            width,
            height,
            marginLeft,
            marginTop,
            marginRight,
            marginBottom);
    }

    public LayoutViewportId AddLayoutViewport(
        LayoutId layoutId,
        CadRectD bounds,
        CadPointD modelCenter,
        double scale,
        double rotationRadians = 0)
    {
        var viewport = new CadLayoutViewport(
            _ids.NewLayoutViewportId(),
            bounds,
            modelCenter,
            scale,
            rotationRadians);
        GetLayout(layoutId).AddViewport(viewport);
        return viewport.Id;
    }

    public void RemoveLayoutViewport(LayoutId layoutId, LayoutViewportId viewportId)
    {
        if (!GetLayout(layoutId).RemoveViewport(viewportId))
            throw new KeyNotFoundException($"Layout viewport not found: {viewportId}");
    }

    public void RestoreLayoutViewport(LayoutId layoutId, CadLayoutViewport viewport) =>
        RestoreLayoutViewport(layoutId, viewport, index: null);

    /// <summary>
    /// Puts a removed viewport back. With an index it returns to its old place in the
    /// viewport list, which is also its draw order on the sheet.
    /// </summary>
    public void RestoreLayoutViewport(LayoutId layoutId, CadLayoutViewport viewport, int? index)
    {
        ArgumentNullException.ThrowIfNull(viewport);
        GetLayout(layoutId).AddViewport(viewport, index);
        _ids.RegisterExisting(viewport.Id);
    }

    /// <summary>
    /// Removes the paper-space block of a layout that has already been detached, keeping
    /// the block's entities with the returned snapshot. Undo of Create Layout uses it so the
    /// block does not stay behind, and redo brings back the same block and entity ids.
    /// </summary>
    public CadDetachedBlockDefinition DetachUnusedPaperSpaceBlock(BlockId blockId)
    {
        var block = GetBlock(blockId);
        if (blockId.Equals(BlockId.ModelSpace) || blockId.Equals(BlockId.PaperSpace) || !block.IsSystem)
            throw new InvalidOperationException($"Block is not a layout paper-space block: {block.Name}");
        if (_layouts.Values.Any(layout => layout.PaperSpaceBlockId.Equals(blockId)))
            throw new InvalidOperationException($"Paper-space block is still used by a layout: {block.Name}");

        var entities = block.EntityIds.Select(GetEntity).ToArray();
        foreach (var entity in entities)
        {
            _entities.Remove(entity.Id);
            UnindexEntity(entity);
        }
        _blocks.Remove(blockId);
        return new CadDetachedBlockDefinition(block, entities);
    }

    public CadLayout GetLayout(LayoutId layoutId) =>
        _layouts.TryGetValue(layoutId, out var layout)
            ? layout
            : throw new KeyNotFoundException($"Layout not found: {layoutId}");

    public bool TryGetLayout(LayoutId layoutId, out CadLayout? layout) =>
        _layouts.TryGetValue(layoutId, out layout);

    internal void AddLayoutCore(CadLayout layout)
    {
        ArgumentNullException.ThrowIfNull(layout);
        if (_layouts.ContainsKey(layout.Id))
            throw new InvalidOperationException($"Layout already exists: {layout.Id}");
        if (!_blocks.ContainsKey(layout.PaperSpaceBlockId))
            throw new InvalidOperationException($"Layout paper-space block does not exist: {layout.PaperSpaceBlockId}");
        ValidateUniqueLayoutName(layout.Name);
        _layouts.Add(layout.Id, layout);
        _ids.RegisterExisting(layout.Id);
        foreach (var viewport in layout.Viewports)
            _ids.RegisterExisting(viewport.Id);
    }

    internal void ResetLayoutsForStorage()
    {
        _layouts.Clear();
    }

    internal void RestoreBlockEntityOrderForStorage(BlockId blockId, IEnumerable<EntityId> savedOrder)
    {
        if (_blocks.TryGetValue(blockId, out var block))
            block.RestoreEntityOrder(savedOrder);
    }

    internal void EnsurePaperSpaceBlockForStorage(BlockId blockId, string name)
    {
        if (!_blocks.ContainsKey(blockId))
            AddBlockCore(new CadBlockDefinition(
                blockId,
                name,
                CadPointD.Origin,
                CadBlockKind.SystemSpace,
                isReadOnly: true));
    }
}
