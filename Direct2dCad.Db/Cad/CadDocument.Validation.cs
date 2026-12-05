using Direct2dCad.Db.Data.Entities;
using Direct2dCad.Db.Data.Styles;
using Direct2dCad.Db.Data.Styles.FillStyles;

namespace Direct2dCad.Db.Cad;

public sealed partial class CadDocument
{
    private void ValidateUniqueLayoutName(string name, LayoutId? excludedLayoutId = null)
    {
        var normalized = string.IsNullOrWhiteSpace(name)
            ? throw new ArgumentException("Layout name cannot be empty.", nameof(name))
            : name.Trim();
        if (_layouts.Values.Any(layout =>
                (excludedLayoutId is null || !layout.Id.Equals(excludedLayoutId.Value)) &&
                string.Equals(layout.Name, normalized, StringComparison.OrdinalIgnoreCase)))
        {
            throw new InvalidOperationException($"Layout name already exists: {normalized}");
        }
    }

    private void ValidateEntityReferences(CadEntity entity)
    {
        ValidateLayer(entity.LayerId);
        ValidateBlock(entity.OwnerBlockId);

        if (entity.GetGraphicStyleId() is { } graphicStyleId)
            ValidateGraphicStyle(graphicStyleId, allowNull: false);

        if (entity.GetFillStyleId() is { } fillStyleId)
            ValidateFillStyle(fillStyleId, allowNull: false);

        if (entity is CadText text)
            ValidateTextStyle(text.TextStyleId, allowNull: true);

        if (entity is CadBlockReference blockReference)
        {
            ValidateBlock(blockReference.DefinitionBlockId);
            EnsureDefinitionCanBeReferenced(blockReference.DefinitionBlockId);
            EnsureBlockReferenceDoesNotCreateCycle(
                blockReference.OwnerBlockId,
                blockReference.DefinitionBlockId);
        }
    }

    private void ValidateStyleReferences(CadStyle style)
    {
        if (style is CadGraphicStyle graphic)
            ValidateLineType(graphic.LineTypeId);
        if (style is CadHatchFillStyle hatchStyle)
            ValidateHatchPattern(hatchStyle.PatternId);
    }

    private void ValidateLayer(LayerId layerId)
    {
        if (!_layers.ContainsKey(layerId))
            throw new InvalidOperationException($"Layer does not exist: {layerId}");
    }

    private void ValidateUniqueLayerName(string name, LayerId? layerId = null)
    {
        var normalizedName = NormalizeLayerName(name);
        var duplicate = _layers.Values.FirstOrDefault(layer =>
            (layerId is null || !layer.Id.Equals(layerId.Value)) &&
            string.Equals(layer.Name, normalizedName, StringComparison.OrdinalIgnoreCase));

        if (duplicate is not null)
            throw new InvalidOperationException($"Layer name already exists: {normalizedName}");
    }

    private static string NormalizeLayerName(string name)
    {
        return string.IsNullOrWhiteSpace(name)
            ? throw new ArgumentException("Layer name cannot be empty.", nameof(name))
            : name.Trim();
    }

    private void ValidateUniqueBlockName(string name, BlockId? blockId = null)
    {
        var normalizedName = string.IsNullOrWhiteSpace(name)
            ? throw new ArgumentException("Block name cannot be empty.", nameof(name))
            : name.Trim();
        var duplicate = _blocks.Values.FirstOrDefault(block =>
            (blockId is null || !block.Id.Equals(blockId.Value)) &&
            string.Equals(block.Name, normalizedName, StringComparison.OrdinalIgnoreCase));
        if (duplicate is not null)
            throw new InvalidOperationException($"Block name already exists: {normalizedName}");
    }

    private void ValidateUniqueStyleName(string name, StyleId? styleId = null)
    {
        var normalizedName = string.IsNullOrWhiteSpace(name)
            ? throw new ArgumentException("Style name cannot be empty.", nameof(name))
            : name.Trim();
        if (_styles.Values.Any(style =>
                (styleId is null || !style.Id.Equals(styleId.Value)) &&
                string.Equals(style.Name, normalizedName, StringComparison.OrdinalIgnoreCase)))
        {
            throw new InvalidOperationException($"Style name already exists: {normalizedName}");
        }
    }

    private static void EnsureBlockCanBeEdited(CadBlockDefinition block)
    {
        if (block.IsSystem || block.IsReadOnly)
            throw new InvalidOperationException($"Block is read-only: {block.Name}");
    }

    private void EnsureDefinitionCanBeReferenced(BlockId definitionBlockId)
    {
        var definition = GetBlock(definitionBlockId);
        if (definition.IsSystem)
            throw new InvalidOperationException("Model and paper space blocks cannot be inserted as block references.");
    }

    private void EnsureBlockReferenceDoesNotCreateCycle(BlockId ownerBlockId, BlockId definitionBlockId)
    {
        if (ownerBlockId.Equals(definitionBlockId) || BlockDependsOn(definitionBlockId, ownerBlockId, []))
            throw new InvalidOperationException("Block reference would create a circular block dependency.");
    }

    private bool BlockDependsOn(BlockId blockId, BlockId targetBlockId, HashSet<BlockId> visited)
    {
        if (blockId.Equals(targetBlockId))
            return true;
        if (!visited.Add(blockId))
            return false;

        foreach (var reference in GetEntitiesInBlock(blockId).OfType<CadBlockReference>())
        {
            if (!reference.IsErased && BlockDependsOn(reference.DefinitionBlockId, targetBlockId, visited))
                return true;
        }

        return false;
    }

    private void ValidateBlock(BlockId blockId)
    {
        if (!_blocks.ContainsKey(blockId))
            throw new InvalidOperationException($"Block does not exist: {blockId}");
    }

    private void ValidateHatchPattern(HatchPatternId patternId)
    {
        if (!_hatchPatterns.ContainsKey(patternId))
            throw new InvalidOperationException($"Hatch pattern does not exist: {patternId}");
    }

    private void ValidateLineType(LineTypeId lineTypeId)
    {
        if (!_lineTypes.ContainsKey(lineTypeId))
            throw new InvalidOperationException($"Line type does not exist: {lineTypeId}");
    }

    private void ValidateUniqueLineTypeName(string name, LineTypeId? lineTypeId = null)
    {
        var normalizedName = string.IsNullOrWhiteSpace(name)
            ? throw new ArgumentException("Line type name cannot be empty.", nameof(name))
            : name.Trim();
        if (_lineTypes.Values.Any(candidate =>
                (lineTypeId is null || !candidate.Id.Equals(lineTypeId.Value)) &&
                candidate.Name.Equals(normalizedName, StringComparison.OrdinalIgnoreCase)))
            throw new InvalidOperationException($"Line type name already exists: {normalizedName}");
    }

    private void ValidateGraphicStyle(StyleId? styleId, bool allowNull)
    {
        if (styleId is null)
        {
            if (!allowNull)
                throw new ArgumentNullException(nameof(styleId));
            return;
        }

        if (!_styles.TryGetValue(styleId.Value, out var style))
            throw new InvalidOperationException($"Style does not exist: {styleId}");

        if (style is not CadGraphicStyle)
            throw new InvalidOperationException($"Style is not graphic style: {styleId}");
    }

    private void ValidateTextStyle(StyleId? styleId, bool allowNull)
    {
        if (styleId is null)
        {
            if (!allowNull)
                throw new ArgumentNullException(nameof(styleId));
            return;
        }

        if (!_styles.TryGetValue(styleId.Value, out var style))
            throw new InvalidOperationException($"Style does not exist: {styleId}");

        if (style is not CadTextStyle)
            throw new InvalidOperationException($"Style is not text style: {styleId}");
    }

    private void ValidateFillStyle(StyleId? styleId, bool allowNull)
    {
        if (styleId is null)
        {
            if (!allowNull)
                throw new ArgumentNullException(nameof(styleId));
            return;
        }

        if (!_styles.TryGetValue(styleId.Value, out var style))
            throw new InvalidOperationException($"Style does not exist: {styleId}");

        if (style is not CadFillStyle)
            throw new InvalidOperationException($"Style is not fill style: {styleId}");
    }
}
