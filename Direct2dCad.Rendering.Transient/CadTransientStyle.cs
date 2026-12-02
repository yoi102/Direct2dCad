using Direct2dCad.Db.Cad;
using Direct2dCad.Db.Data.Entities;
using Direct2dCad.Db.Data.Styles.FillStyles;
using Direct2dCad.Db.Geometry;

namespace Direct2dCad.Rendering.Transient;

public sealed record CadTransientHatchFill(
    CadColor ForegroundColor,
    double HatchScale,
    double HatchAngle,
    CadPointD HatchOrigin,
    IReadOnlyList<CadHatchLineDefinition> Lines);

/// <summary>
/// A gradient fill for a preview, laid out over the previewed shape's frame as committed entities lay theirs out
/// (CadGradientFillLayout). <paramref name="GradientAngle"/> is in radians, as CadGradientFillStyle stores it.
/// </summary>
public sealed record CadTransientGradientFill(
    CadGradientKind Kind,
    IReadOnlyList<CadGradientStop> Stops,
    double GradientAngle);

public readonly record struct CadTransientStyle(
    CadColor StrokeColor,
    double StrokeWidth = 1.0,
    CadTransientLinePattern LinePattern = CadTransientLinePattern.Solid,
    CadColor? FillColor = null,
    bool KeepStrokeWidthScreenConstant = true,
    double MinimumScreenStrokeWidth = 0.5,
    CadTransientHatchFill? HatchFill = null,
    CadStrokeStyle? StrokeStyle = null,
    CadLineTypeDefinition? LineType = null,
    CadTransientGradientFill? GradientFill = null)
{
    public static CadTransientStyle Construction { get; } = new(
        CadColor.FromArgb(230, 64, 196, 255),
        1.0,
        CadTransientLinePattern.Dash);

    public static CadTransientStyle SelectionWindow { get; } = new(
        CadColor.FromArgb(230, 64, 196, 255),
        1.0,
        CadTransientLinePattern.Dash,
        CadColor.FromArgb(32, 64, 196, 255));

    public static CadTransientStyle SelectionCrossing { get; } = new(
        CadColor.FromArgb(230, 92, 220, 128),
        1.0,
        CadTransientLinePattern.Dash,
        CadColor.FromArgb(36, 92, 220, 128));

    public static CadTransientStyle PastePreview { get; } = new(
        CadColor.FromArgb(210, 116, 239, 164),
        1.25,
        CadTransientLinePattern.Dash,
        CadColor.FromArgb(24, 116, 239, 164));
}
