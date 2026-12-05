using System.Globalization;
using Direct2dCad.Db.Cad.Settings;
using Direct2dCad.Lang;

namespace Direct2dCad.CommandLine;

public readonly record struct CadCommandLinePoint(double X, double Y);

public static class CadCommandLinePointParser
{
    public static bool LooksLikePoint(string? value)
    {
        var text = value?.Trim() ?? string.Empty;
        return text.StartsWith('@') || text.Length > 0 &&
            (char.IsDigit(text[0]) || text[0] is '-' or '+' or '.') && (text.Contains(',') || text.Contains('<'));
    }

    public static bool TryParse(
        string value,
        CadCommandLinePoint? relativeBase,
        out CadCommandLinePoint point,
        out string? error)
    {
        return TryParse(value, relativeBase, CadUnit.Millimeter, out point, out error);
    }

    public static bool TryParse(
        string value,
        CadCommandLinePoint? relativeBase,
        CadUnit unit,
        out CadCommandLinePoint point,
        out string? error)
    {
        var text = value.Trim();
        var isRelative = text.StartsWith('@');
        if (isRelative)
            text = text[1..].Trim();

        if (isRelative && relativeBase is null)
        {
            point = default;
            error = CadUiText.Get(LangKeys.L10nTerminalPointRelativeRequiresBase);
            return false;
        }

        if (text.Contains('<'))
            return TryParsePolar(text, relativeBase, isRelative, unit, out point, out error);

        var parts = text.Split(',', StringSplitOptions.TrimEntries);
        if (parts.Length != 2 || !TryParseNumber(parts[0], out var x) || !TryParseNumber(parts[1], out var y))
        {
            point = default;
            error = CadUiText.Get(LangKeys.L10nTerminalPointFormatInvalid);
            return false;
        }

        var origin = isRelative ? relativeBase!.Value : default;
        point = new CadCommandLinePoint(
            origin.X + CadUnitConversion.ToMillimeters(x, unit),
            origin.Y + CadUnitConversion.ToMillimeters(y, unit));
        return ValidatePoint(ref point, out error);
    }

    private static bool TryParsePolar(
        string text,
        CadCommandLinePoint? relativeBase,
        bool isRelative,
        CadUnit unit,
        out CadCommandLinePoint point,
        out string? error)
    {
        var parts = text.Split('<', StringSplitOptions.TrimEntries);
        if (parts.Length != 2 ||
            !TryParseNumber(parts[0], out var distance) ||
            !TryParseNumber(parts[1], out var angleDegrees))
        {
            point = default;
            // Name the form the user typed: absolute "distance<angle" or relative "@distance<angle".
            error = CadUiText.Get(isRelative
                ? LangKeys.L10nTerminalPointPolarRelativeInvalid
                : LangKeys.L10nTerminalPointPolarAbsoluteInvalid);
            return false;
        }

        var origin = isRelative ? relativeBase!.Value : default;
        var angleRadians = angleDegrees * Math.PI / 180.0;
        var distanceMillimeters = CadUnitConversion.ToMillimeters(distance, unit);
        point = new CadCommandLinePoint(
            origin.X + distanceMillimeters * Math.Cos(angleRadians),
            origin.Y + distanceMillimeters * Math.Sin(angleRadians));
        return ValidatePoint(ref point, out error);
    }

    private static bool ValidatePoint(ref CadCommandLinePoint point, out string? error)
    {
        if (double.IsFinite(point.X) && double.IsFinite(point.Y))
        {
            error = null;
            return true;
        }

        point = default;
        error = CadUiText.Get(LangKeys.L10nTerminalPointOutOfRange);
        return false;
    }

    private static bool TryParseNumber(string value, out double result) =>
        double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out result) &&
        double.IsFinite(result);
}
