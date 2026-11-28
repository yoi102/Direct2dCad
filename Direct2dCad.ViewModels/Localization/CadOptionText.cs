using Direct2dCad.Db.Cad.Settings;
using Direct2dCad.Db.Data.Entities;
using Direct2dCad.Lang;

namespace Direct2dCad.ViewModels.Localization;

/// <summary>Localized names for enum values shown as choices. An unknown value shows its enum name.</summary>
public static class CadOptionText
{
    public static string Get(CadStrokeCap value) => Text(value switch
    {
        CadStrokeCap.Flat => LangKeys.L10nStrokeCapFlat,
        CadStrokeCap.Square => LangKeys.L10nStrokeCapSquare,
        CadStrokeCap.Round => LangKeys.L10nStrokeCapRound,
        CadStrokeCap.Triangle => LangKeys.L10nStrokeCapTriangle,
        _ => null
    }, value);

    public static string Get(CadStrokeDashStyle value) => Text(value switch
    {
        CadStrokeDashStyle.Solid => LangKeys.L10nDashSolid,
        CadStrokeDashStyle.Dash => LangKeys.L10nDashDash,
        CadStrokeDashStyle.Dot => LangKeys.L10nDashDot,
        CadStrokeDashStyle.DashDot => LangKeys.L10nDashDashDot,
        CadStrokeDashStyle.DashDotDot => LangKeys.L10nDashDashDotDot,
        _ => null
    }, value);

    public static string Get(CadStrokeLineJoin value) => Text(value switch
    {
        CadStrokeLineJoin.Miter => LangKeys.L10nLineJoinMiter,
        CadStrokeLineJoin.Bevel => LangKeys.L10nLineJoinBevel,
        CadStrokeLineJoin.Round => LangKeys.L10nLineJoinRound,
        CadStrokeLineJoin.MiterOrBevel => LangKeys.L10nLineJoinMiterOrBevel,
        _ => null
    }, value);

    public static string Get(CadUnit value) => Text(value switch
    {
        CadUnit.Unitless => LangKeys.Unitless,
        CadUnit.Millimeter => LangKeys.Millimeter,
        CadUnit.Centimeter => LangKeys.Centimeter,
        CadUnit.Meter => LangKeys.Meter,
        CadUnit.Inch => LangKeys.Inch,
        CadUnit.Foot => LangKeys.Foot,
        CadUnit.Mil => LangKeys.Mil,
        _ => null
    }, value);

    /// <summary>"Millimeter (mm)"; a unit without a symbol shows its name only.</summary>
    public static string WithSymbol(CadUnit value) => CadUnitConversion.GetSymbol(value) is { Length: > 0 } symbol
        ? CadUiText.Format(LangKeys.L10nUnitWithSymbolFormat, Get(value), symbol)
        : Get(value);

    private static string Text<T>(string? key, T value) where T : struct, Enum =>
        key is null ? value.ToString() : CadUiText.GetOrDefault(key, value.ToString());
}
