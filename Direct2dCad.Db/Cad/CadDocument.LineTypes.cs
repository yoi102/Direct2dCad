using Direct2dCad.Db.Data.Styles;

namespace Direct2dCad.Db.Cad;

public sealed partial class CadDocument
{
    public LineTypeId CreateLineType(
        string name,
        IEnumerable<double>? dashPattern = null,
        string description = "")
    {
        ValidateUniqueLineTypeName(name);
        var lineType = new CadLineTypeDefinition(
            _ids.NewLineTypeId(), name, dashPattern, description);
        AddLineTypeCore(lineType);
        return lineType.Id;
    }

    public void RenameLineType(LineTypeId lineTypeId, string name)
    {
        var lineType = GetLineType(lineTypeId);
        ValidateUniqueLineTypeName(name, lineTypeId);
        lineType.Rename(name);
    }

    public int GetLineTypeReferenceCount(LineTypeId lineTypeId) =>
        _styles.Values.OfType<CadGraphicStyle>().Count(style => style.LineTypeId == lineTypeId);

    public bool RemoveLineType(LineTypeId lineTypeId)
    {
        if (lineTypeId == LineTypeId.Continuous)
            throw new InvalidOperationException("The Continuous line type cannot be deleted.");
        if (GetLineTypeReferenceCount(lineTypeId) > 0)
            throw new InvalidOperationException($"Line type is still referenced: {lineTypeId}");
        return _lineTypes.Remove(lineTypeId);
    }

    internal void AddLineTypeCore(CadLineTypeDefinition lineType)
    {
        ArgumentNullException.ThrowIfNull(lineType);
        if (_lineTypes.ContainsKey(lineType.Id))
            throw new InvalidOperationException($"Line type already exists: {lineType.Id}");
        ValidateUniqueLineTypeName(lineType.Name, lineType.Id);
        _lineTypes.Add(lineType.Id, lineType);
        _ids.RegisterExisting(lineType.Id);
    }

    public CadLineTypeDefinition GetLineType(LineTypeId lineTypeId) =>
        _lineTypes.TryGetValue(lineTypeId, out var lineType)
            ? lineType
            : throw new KeyNotFoundException($"Line type does not exist: {lineTypeId}");
}
