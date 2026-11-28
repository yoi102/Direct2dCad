using Direct2dCad.Db.Cad;
using Direct2dCad.Db.Geometry;

namespace Direct2dCad.Db.Data.Styles.FillStyles;

/// <summary>
/// Hatch fill style.
/// Stores only how a HatchPattern is applied, not the pattern's line definitions.
/// </summary>
public sealed class CadHatchFillStyle : CadFillStyle
{
    public override CadFillKind FillKind => CadFillKind.Hatch;

    public HatchPatternId PatternId { get; private set; }
    public CadColor ForegroundColor { get; private set; }
    public double HatchScale { get; private set; }
    public double HatchAngle { get; private set; }
    public CadPointD HatchOrigin { get; private set; }

    /// <summary>
    /// Whether the hatch is annotative. Note: Annotative does not mean "does not scale with the view"; it adjusts the base scale by the AnnotationScale.
    /// </summary>
    public bool IsAnnotative { get; private set; }

    internal CadHatchFillStyle(
        StyleId id,
        string name,
        HatchPatternId patternId,
        CadColor foregroundColor,
        double hatchScale = 1.0,
        double hatchAngle = 0.0,
        CadPointD? hatchOrigin = null,
        bool isAnnotative = false)
        : base(id, name)
    {
        PatternId = patternId;
        ForegroundColor = foregroundColor;
        HatchScale = GuardPositive(hatchScale, nameof(hatchScale));
        HatchAngle = hatchAngle;
        HatchOrigin = hatchOrigin ?? CadPointD.Origin;
        IsAnnotative = isAnnotative;
    }

    internal void SetPatternInternal(HatchPatternId patternId) => PatternId = patternId;

    public void SetForegroundColor(CadColor color) => ForegroundColor = color;
    public void SetScale(double scale) => HatchScale = GuardPositive(scale, nameof(scale));
    public void SetAngle(double angle) => HatchAngle = angle;
    public void SetOrigin(CadPointD origin) => HatchOrigin = origin;
    public void SetAnnotative(bool value) => IsAnnotative = value;

    public double GetEffectiveScale(double annotationScale)
    {
        if (annotationScale <= 0)
            throw new ArgumentOutOfRangeException(nameof(annotationScale));

        return IsAnnotative ? HatchScale * annotationScale : HatchScale;
    }

    private static double GuardPositive(double value, string paramName)
    {
        return value <= 0 || double.IsNaN(value) || double.IsInfinity(value)
            ? throw new ArgumentOutOfRangeException(paramName)
            : value;
    }
}
