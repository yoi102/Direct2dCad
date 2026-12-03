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

    /// <summary>
    /// The line types <see cref="GetLineTypeReferenceCount"/> counts as used, in one pass over the styles, for asking
    /// about many line types at once.
    /// </summary>
    public HashSet<LineTypeId> GetLineTypeIdsInUse() =>
        _styles.Values.OfType<CadGraphicStyle>().Select(style => style.LineTypeId).ToHashSet();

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

    /// <summary>
    /// Adds line types back (a redo), checking all their ids and names in one pass, then adding all or none: checking
    /// each name scans every line type, which grew with the square of the count (15,000 scaled line types an EXPLODE
    /// made took seconds to add back).
    /// </summary>
    internal void AddLineTypesCore(IReadOnlyCollection<CadLineTypeDefinition> lineTypes)
    {
        ArgumentNullException.ThrowIfNull(lineTypes);
        if (lineTypes.Count == 0)
            return;
        var names = new HashSet<string>(_lineTypes.Values.Select(lineType => lineType.Name), StringComparer.OrdinalIgnoreCase);
        var ids = new HashSet<LineTypeId>();
        foreach (var lineType in lineTypes)
        {
            ArgumentNullException.ThrowIfNull(lineType);
            if (_lineTypes.ContainsKey(lineType.Id) || !ids.Add(lineType.Id))
                throw new InvalidOperationException($"Line type already exists: {lineType.Id}");
            if (!names.Add(lineType.Name))
                throw new InvalidOperationException($"Line type name already exists: {lineType.Name}");
        }
        foreach (var lineType in lineTypes)
        {
            _lineTypes.Add(lineType.Id, lineType);
            _ids.RegisterExisting(lineType.Id);
        }
    }

    /// <summary>
    /// Creates a line type whose name the caller has checked against the name of every line type, compared as
    /// <see cref="CreateLineType"/> compares them (trimmed, ignoring case), for a command that adds many line types
    /// and keeps a set of the names instead of scanning every line type for each one.
    /// </summary>
    internal CadLineTypeDefinition CreateLineTypeWithCheckedName(string name, IEnumerable<double> dashPattern, string description)
    {
        var lineType = new CadLineTypeDefinition(_ids.NewLineTypeId(), name, dashPattern, description);
        if (_lineTypes.ContainsKey(lineType.Id))
            throw new InvalidOperationException($"Line type already exists: {lineType.Id}");
        _lineTypes.Add(lineType.Id, lineType);
        _ids.RegisterExisting(lineType.Id);
        return lineType;
    }

    /// <summary>
    /// Removes a line type the caller knows no style uses (it counted line-type use once for many line types) without
    /// counting its references again, as <see cref="RemoveStyleCore"/> removes a style.
    /// </summary>
    internal bool RemoveLineTypeCore(LineTypeId lineTypeId) =>
        lineTypeId == LineTypeId.Continuous
            ? throw new InvalidOperationException("The Continuous line type cannot be deleted.")
            : _lineTypes.Remove(lineTypeId);

    public CadLineTypeDefinition GetLineType(LineTypeId lineTypeId) =>
        _lineTypes.TryGetValue(lineTypeId, out var lineType)
            ? lineType
            : throw new KeyNotFoundException($"Line type does not exist: {lineTypeId}");
}
