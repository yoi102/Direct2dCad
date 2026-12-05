using Direct2dCad.Lang;

namespace Direct2dCad.ViewModels.Localization;

/// <summary>
/// Localized labels for the DXF import and export reports. The storage reports English keys; a key not listed here
/// is shown as it is (DXF entity type names such as MTEXT stay untranslated).
/// </summary>
public static class CadDxfReportText
{
    private static readonly IReadOnlyDictionary<string, string> Keys = new Dictionary<string, string>(StringComparer.Ordinal)
    {
        ["Paper space layout content"] = LangKeys.L10nDxfPaperSpace,
        ["3D/extrusion"] = LangKeys.L10nDxf3D,
        ["Polyline width omitted"] = LangKeys.L10nDxfPolylineWidth,
        ["TEXT alignment/shape"] = LangKeys.L10nDxfTextAlignment,
        ["TEXT with zero or negative height"] = LangKeys.L10nDxfTextHeight,
        ["MTEXT with zero or negative height"] = LangKeys.L10nDxfMTextHeight,
        ["TEXT font substituted"] = LangKeys.L10nDxfTextFont,
        ["TEXT font/effects"] = LangKeys.L10nDxfTextEffects,
        ["INSERT array (MINSERT)"] = LangKeys.L10nDxfMinsert,
        ["INSERT of a special anonymous block"] = LangKeys.L10nDxfAnonymousBlock,
        ["INSERT of a missing block"] = LangKeys.L10nDxfMissingBlock,
        ["Custom line type substituted"] = LangKeys.L10nDxfLineTypeSubstituted,
        ["Complex line type simplified"] = LangKeys.L10nDxfLineTypeSimplified,
        ["Invalid line type replaced by Continuous"] = LangKeys.L10nDxfLineTypeInvalid,
        ["Line type scale omitted"] = LangKeys.L10nDxfLineTypeScaleOmitted,
        ["ByBlock line type approximated"] = LangKeys.L10nDxfByBlockLineType,
        ["Gradient approximated"] = LangKeys.L10nDxfGradientApproximated,
        ["ACI color substituted"] = LangKeys.L10nDxfAciColor,
        ["Dimension association flattened to strokes"] = LangKeys.L10nDxfDimensionFlattened,
        ["Region converted to exact boundary curves"] = LangKeys.L10nDxfRegionCurves,
        ["Region converted to boundary polylines"] = LangKeys.L10nDxfRegionPolylines,
        ["Fill omitted"] = LangKeys.L10nDxfFillOmitted,
        ["Gradient simplified to two colours"] = LangKeys.L10nDxfGradientSimplified,
        ["Entity lock omitted"] = LangKeys.L10nDxfLockOmitted,
        ["Stroke caps/joins omitted"] = LangKeys.L10nDxfCapsJoinsOmitted,
        ["DashDotDot substituted"] = LangKeys.L10nDxfDashDotDot,
        ["Line weight rounded to a standard DXF value"] = LangKeys.L10nDxfLineWeightRounded,
        ["Layer or block name changed to a valid DXF name"] = LangKeys.L10nDxfNameReplaced,
        ["Line type name changed to a valid DXF name"] = LangKeys.L10nDxfLineTypeNameReplaced,
        ["Line type shortened to 12 dashes and gaps"] = LangKeys.L10nDxfLineTypeShortened,
        ["Unitless drawing"] = LangKeys.L10nDxfUnitless,
        ["Shape text"] = LangKeys.L10nDxfShapeText,
        ["Raster image"] = LangKeys.L10nDxfRasterImage,
        ["OLE object"] = LangKeys.L10nDxfOleObject,
        ["Block expansion limit reached"] = LangKeys.L10nExportBlockLimit,
        ["Path with spline segments"] = LangKeys.L10nDxfSplinePath
    };

    // Keys built around a DXF type name: "Invalid SPLINE", "Degenerate ARC", "CIRCLE with zero or negative radius".
    private static readonly (string Prefix, string Suffix, string Key)[] Patterns =
    [
        ("Invalid ", "", LangKeys.L10nDxfInvalidFormat),
        ("Degenerate ", "", LangKeys.L10nDxfDegenerateFormat),
        ("", " with zero or negative radius", LangKeys.L10nDxfZeroRadiusFormat)
    ];

    public static string Describe(string key)
    {
        if (Keys.TryGetValue(key, out var resource)) return CadUiText.GetOrDefault(resource, key);
        foreach (var (prefix, suffix, format) in Patterns)
            if (key.Length > prefix.Length + suffix.Length && key.StartsWith(prefix, StringComparison.Ordinal) &&
                key.EndsWith(suffix, StringComparison.Ordinal))
            {
                var subject = key[prefix.Length..^suffix.Length];
                // DXF type names (SPLINE, ARC) stay as they are; the one plain word is translated.
                return CadUiText.Format(format, subject == "polyline" ? CadUiText.Get(LangKeys.Polyline) : subject);
            }
        return key;
    }

    /// <summary>One "label: count" line per entry, in the report's order.</summary>
    public static IEnumerable<string> Lines(IReadOnlyDictionary<string, int> report) =>
        report.Select(entry => CadUiText.Format(LangKeys.L10nDxfReportLineFormat, Describe(entry.Key), entry.Value));
}
