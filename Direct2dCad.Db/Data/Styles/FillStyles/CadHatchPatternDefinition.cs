using Direct2dCad.Db.Geometry;

namespace Direct2dCad.Db.Data.Styles.FillStyles;

/// <summary>
/// Hatch pattern definition.
/// Describes only the pattern itself; it does not store color, scale, rotation or origin.
/// Color, scale, rotation and origin are stored by CadHatchFillStyle.
/// </summary>
public sealed class CadHatchPatternDefinition : IEquatable<CadHatchPatternDefinition>
{
    private readonly List<CadHatchLineDefinition> _lines = new();

    public HatchPatternId Id { get; }
    public string Name { get; private set; }
    public string Description { get; private set; }
    public IReadOnlyList<CadHatchLineDefinition> Lines => _lines;

    internal CadHatchPatternDefinition(
        HatchPatternId id,
        string name,
        IEnumerable<CadHatchLineDefinition> lines,
        string description = "")
    {
        Id = id;
        Name = GuardName(name);
        Description = description?.Trim() ?? string.Empty;
        ReplaceLines(lines);
    }

    public void Rename(string name) => Name = GuardName(name);
    public void SetDescription(string description) => Description = description?.Trim() ?? string.Empty;

    public void AddLine(CadHatchLineDefinition line) => _lines.Add(line);

    public bool RemoveLine(CadHatchLineDefinition line)
    {
        if (_lines.Count <= 1)
            throw new InvalidOperationException("Hatch pattern requires at least one line definition.");

        return _lines.Remove(line);
    }


    public void ReplaceLines(IEnumerable<CadHatchLineDefinition> lines)
    {
        ArgumentNullException.ThrowIfNull(lines);

        var list = lines.ToArray();
        if (list.Length == 0)
            throw new ArgumentException("Hatch pattern requires at least one line definition.", nameof(lines));

        _lines.Clear();
        _lines.AddRange(list);
    }

    public bool Equals(CadHatchPatternDefinition? other) => other is not null && Id.Equals(other.Id);
    public override bool Equals(object? obj) => obj is CadHatchPatternDefinition other && Equals(other);
    public override int GetHashCode() => Id.GetHashCode();

    private static string GuardName(string name)
    {
        return string.IsNullOrWhiteSpace(name)
            ? throw new ArgumentException("Name cannot be empty.", nameof(name))
            : name.Trim();
    }
}

/// <summary>
/// One family of repeating lines in a hatch pattern, like one pattern line in an AutoCAD .pat file.
/// Angle should always be in degrees.
/// DashPattern: an empty array is a solid line; positive values are dash lengths, negative values are gap lengths, and 0 can represent a dot.
/// </summary>
public readonly struct CadHatchLineDefinition : IEquatable<CadHatchLineDefinition>
{
    private readonly double[] _dashPattern;

    public double Angle { get; }
    public CadPointD Origin { get; }
    public CadVectorD Offset { get; }
    public IReadOnlyList<double> DashPattern => _dashPattern;
    public bool IsSolidLine => _dashPattern.Length == 0;

    public CadHatchLineDefinition(
        double angle,
        CadPointD origin,
        CadVectorD offset,
        IEnumerable<double>? dashPattern = null)
    {
        if (offset.LengthSquared <= double.Epsilon)
            throw new ArgumentException("Offset cannot be zero.", nameof(offset));

        Angle = angle;
        Origin = origin;
        Offset = offset;
        _dashPattern = dashPattern?.ToArray() ?? Array.Empty<double>();
        ValidateDashPattern(_dashPattern);
    }

    public bool Equals(CadHatchLineDefinition other)
    {
        return Angle.Equals(other.Angle)
               && Origin.Equals(other.Origin)
               && Offset.Equals(other.Offset)
               && _dashPattern.SequenceEqual(other._dashPattern);
    }

    public override bool Equals(object? obj) => obj is CadHatchLineDefinition other && Equals(other);

    public override int GetHashCode()
    {
        var hash = HashCode.Combine(Angle, Origin, Offset);

        foreach (var value in _dashPattern)
            hash = HashCode.Combine(hash, value);

        return hash;
    }

    public static bool operator ==(CadHatchLineDefinition left, CadHatchLineDefinition right) => left.Equals(right);
    public static bool operator !=(CadHatchLineDefinition left, CadHatchLineDefinition right) => !left.Equals(right);

    private static void ValidateDashPattern(double[] dashPattern)
    {
        foreach (var value in dashPattern)
        {
            if (double.IsNaN(value) || double.IsInfinity(value))
                throw new ArgumentException("Dash pattern cannot contain NaN or Infinity.", nameof(dashPattern));
        }
    }
}
