using Direct2dCad.Db;
using Direct2dCad.Db.Cad;
using Direct2dCad.Db.Data.Entities;
using Direct2dCad.Db.Data.Styles;
using Direct2dCad.Db.Geometry;
using Direct2dCad.Rendering.Transient;
using Vortice.DirectWrite;

namespace Direct2dCad.Rendering.Direct2D.Resources;

internal static class Direct2DTextServices
{
    internal const float LayoutExtent = 1_000_000.0f;

    public static IDWriteTextFormat? CreateTextFormat(
        IDWriteFactory? writeFactory,
        CadDocument document,
        CadText text)
    {
        if (writeFactory is null)
            return null;

        return CreateTextFormat(writeFactory, CreateTextFormatKey(document, text.TextStyleId, text.Height));
    }

    public static IDWriteTextFormat? CreateTextFormat(
        IDWriteFactory? writeFactory,
        CadDocument document,
        StyleId? textStyleId,
        double height)
    {
        if (writeFactory is null)
            return null;

        return CreateTextFormat(writeFactory, CreateTextFormatKey(document, textStyleId, height));
    }

    public static bool TryMeasureTextBounds(
        IDWriteFactory? writeFactory,
        CadDocument document,
        CadText text,
        out CadRectD localBounds)
    {
        return TryMeasureTextBounds(
            writeFactory,
            document,
            text.Text,
            text.Height,
            text.TextStyleId,
            out localBounds);
    }

    public static bool TryMeasureTextBounds(
        IDWriteFactory? writeFactory,
        CadDocument document,
        string text,
        double height,
        StyleId? textStyleId,
        out CadRectD localBounds)
    {
        localBounds = CadRectD.Empty;

        if (writeFactory is null ||
            height <= 0 ||
            double.IsNaN(height) ||
            double.IsInfinity(height))
        {
            return false;
        }

        var safeText = string.IsNullOrEmpty(text) ? " " : text;
        using var format = CreateTextFormat(writeFactory, CreateTextFormatKey(document, textStyleId, height));
        // With NoWrap + Leading/Near alignment, a 0x0 layout box makes OverhangMetrics.Right/Bottom exact
        // ink extents relative to the origin (a large box makes Right/Bottom negative by LayoutExtent).
        using var layout = writeFactory.CreateTextLayout(safeText, format, 0.0f, 0.0f);
        var metrics = layout.Metrics;
        var overhang = layout.OverhangMetrics;

        var left = (double)Math.Min(metrics.Left, -overhang.Left);
        var top = (double)Math.Min(metrics.Top, -overhang.Top);
        var right = (double)Math.Max(
            metrics.Left + Math.Max(metrics.WidthIncludingTrailingWhitespace, metrics.Width),
            overhang.Right);
        var bottom = (double)Math.Max(
            metrics.Top + metrics.Height,
            overhang.Bottom);

        var minWidth = Math.Max(height * CadText.FontSizeScale * 0.25, 1e-6);
        var minHeight = Math.Max(height, 1e-6);
        if (right - left < minWidth)
            right = left + minWidth;
        if (bottom - top < minHeight)
            bottom = top + minHeight;

        localBounds = ApplyWidthAndShear(
            CadRectD.FromLTRB(left, top, right, bottom),
            ResolveWidthAndShear(document, textStyleId));
        return !localBounds.IsEmpty;
    }

    /// <summary>
    /// The text style's width factor and oblique angle, as the horizontal scale and slant (tangent of the angle)
    /// applied to text-space offsets from the insertion point: x' = width * x + shear * y. Measuring and
    /// drawing both apply them, so the bounds hold what is drawn.
    /// </summary>
    internal static (double WidthFactor, double Shear) ResolveWidthAndShear(CadDocument document, StyleId? textStyleId) =>
        ResolveTextStyle(document, textStyleId) is { } style
            ? CreateWidthAndShear(style.WidthFactor, style.ObliqueAngle)
            : (1.0, 0.0);

    internal static (double WidthFactor, double Shear) ResolveWidthAndShear(
        CadDocument document,
        StyleId? textStyleId,
        CadTransientTextFormat? format) =>
        format is not null
            ? CreateWidthAndShear(format.WidthFactor, format.ObliqueAngleRadians)
            : ResolveWidthAndShear(document, textStyleId);

    private static (double WidthFactor, double Shear) CreateWidthAndShear(double widthFactor, double obliqueAngle) =>
        (double.IsFinite(widthFactor) && widthFactor > 0 ? widthFactor : 1.0,
         // Kept short of a right angle, where the slant would be unbounded.
         double.IsFinite(obliqueAngle) ? Math.Tan(Math.Clamp(obliqueAngle, -MaximumOblique, MaximumOblique)) : 0.0);

    private const double MaximumOblique = 85.0 * Math.PI / 180.0;

    internal static bool IsIdentity((double WidthFactor, double Shear) widthAndShear) =>
        widthAndShear.WidthFactor == 1.0 && widthAndShear.Shear == 0.0;

    /// <summary>The bounds of <paramref name="bounds"/> (offsets from the insertion point) once scaled and slanted.</summary>
    internal static CadRectD ApplyWidthAndShear(CadRectD bounds, (double WidthFactor, double Shear) widthAndShear)
    {
        if (bounds.IsEmpty || IsIdentity(widthAndShear))
            return bounds;

        var (width, shear) = widthAndShear;
        var left = Math.Min(width * bounds.MinX + shear * bounds.MinY, width * bounds.MinX + shear * bounds.MaxY);
        var right = Math.Max(width * bounds.MaxX + shear * bounds.MinY, width * bounds.MaxX + shear * bounds.MaxY);
        return CadRectD.FromLTRB(left, bounds.MinY, right, bounds.MaxY);
    }

    /// <summary>Scales and slants text space about <paramref name="origin"/>, the insertion point.</summary>
    internal static System.Numerics.Matrix3x2 CreateWidthAndShearTransform(
        CadPointD origin,
        (double WidthFactor, double Shear) widthAndShear)
    {
        var (width, shear) = widthAndShear;
        var x = (float)origin.X;
        var y = (float)origin.Y;
        return System.Numerics.Matrix3x2.CreateTranslation(-x, -y) *
               new System.Numerics.Matrix3x2((float)width, 0f, (float)shear, 1f, 0f, 0f) *
               System.Numerics.Matrix3x2.CreateTranslation(x, y);
    }

    internal static Direct2DTextFormatKey CreateTextFormatKey(
        CadDocument document,
        StyleId? textStyleId,
        double height)
    {
        var style = ResolveTextStyle(document, textStyleId);
        var fontFamily = style?.FontFamily ?? "Meiryo";
        var fontWeight = style?.IsBold == true ? FontWeight.Bold : FontWeight.Normal;
        var fontStyle = style?.IsItalic == true ? FontStyle.Italic : FontStyle.Normal;
        var fontSize = (float)(height * CadText.FontSizeScale);
        return new Direct2DTextFormatKey(fontFamily, fontWeight, fontStyle, fontSize);
    }

    internal static Direct2DTextFormatKey CreateTextFormatKey(
        CadTransientTextFormat format,
        double height)
    {
        ArgumentNullException.ThrowIfNull(format);
        var fontFamily = string.IsNullOrWhiteSpace(format.FontFamily) ? "Meiryo" : format.FontFamily.Trim();
        var fontWeight = format.IsBold ? FontWeight.Bold : FontWeight.Normal;
        var fontStyle = format.IsItalic ? FontStyle.Italic : FontStyle.Normal;
        var fontSize = (float)(height * CadText.FontSizeScale);
        return new Direct2DTextFormatKey(fontFamily, fontWeight, fontStyle, fontSize);
    }

    internal static IDWriteTextFormat CreateTextFormat(
        IDWriteFactory writeFactory,
        Direct2DTextFormatKey key)
    {
        var format = writeFactory.CreateTextFormat(
            key.FontFamily,
            null,
            key.FontWeight,
            key.FontStyle,
            FontStretch.Normal,
            key.FontSize,
            "ja-JP");

        format.TextAlignment = TextAlignment.Leading;
        format.ParagraphAlignment = ParagraphAlignment.Near;
        format.WordWrapping = WordWrapping.NoWrap;
        return format;
    }

    internal static IDWriteTextLayout CreateTextLayout(
        IDWriteFactory writeFactory,
        string text,
        IDWriteTextFormat format)
    {
        var safeText = string.IsNullOrEmpty(text) ? " " : text;
        return writeFactory.CreateTextLayout(
            safeText,
            format,
            LayoutExtent,
            LayoutExtent);
    }

    private static CadTextStyle? ResolveTextStyle(CadDocument document, StyleId? styleId)
    {
        return styleId is not null &&
               document.TryGetStyle(styleId.Value, out var style) &&
               style is CadTextStyle textStyle
            ? textStyle
            : null;
    }
}

internal readonly record struct Direct2DTextFormatKey(
    string FontFamily,
    FontWeight FontWeight,
    FontStyle FontStyle,
    float FontSize);
