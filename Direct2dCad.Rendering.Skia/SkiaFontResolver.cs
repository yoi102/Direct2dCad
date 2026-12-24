using System.Collections.Concurrent;
using Direct2dCad.Db;
using Direct2dCad.Db.Cad;
using Direct2dCad.Db.Data.Entities;
using Direct2dCad.Db.Data.Styles;
using Direct2dCad.Db.Geometry;
using Direct2dCad.Rendering.Transient;
using SkiaSharp;

namespace Direct2dCad.Rendering.Skia;

/// <summary>
/// Resolves cross-platform Skia typefaces (including registered embedded web fonts) and measures CAD text bounds.
/// </summary>
public static class SkiaFontResolver
{
    private const double MaximumOblique = 85.0 * Math.PI / 180.0;
    private static readonly object RegistryLock = new();
    private static readonly List<SKTypeface> RegisteredTypefaces = [];
    private static readonly Dictionary<string, SKTypeface> NamedTypefaces = new(StringComparer.OrdinalIgnoreCase);
    private static readonly ConcurrentDictionary<(string Family, bool Bold, bool Italic), SKTypeface> Cache = new();
    private static SKTypeface? _defaultFallback;

    /// <summary>
    /// Registers a font from bytes (e.g. bundled web/cross-platform TTF/OTF) so text rendering and measurement
    /// work in sandboxed runtimes such as WebAssembly where OS font directories are unavailable.
    /// </summary>
    public static void RegisterFont(byte[] fontBytes, string? alias = null, bool setAsDefaultFallback = false) =>
        RegisterFont(fontBytes, string.IsNullOrWhiteSpace(alias) ? [] : [alias], setAsDefaultFallback);

    /// <summary>
    /// Registers a single font binary once under multiple family aliases (e.g. CJK fallback aliases in WebAssembly)
    /// without duplicating the underlying <see cref="SKTypeface"/> memory.
    /// </summary>
    public static void RegisterFont(byte[] fontBytes, IReadOnlyList<string> aliases, bool setAsDefaultFallback = false)
    {
        ArgumentNullException.ThrowIfNull(fontBytes);
        if (fontBytes.Length == 0)
            return;

        using var data = SKData.CreateCopy(fontBytes);
        var typeface = SKTypeface.FromData(data);
        if (typeface is null)
            return;

        lock (RegistryLock)
        {
            RegisteredTypefaces.Add(typeface);
            if (!string.IsNullOrWhiteSpace(typeface.FamilyName))
                NamedTypefaces.TryAdd(typeface.FamilyName, typeface);
            if (aliases is not null)
            {
                foreach (var alias in aliases)
                {
                    if (!string.IsNullOrWhiteSpace(alias))
                        NamedTypefaces[alias.Trim()] = typeface;
                }
            }
            if (setAsDefaultFallback || _defaultFallback is null)
                _defaultFallback = typeface;
            Cache.Clear();
        }
    }

    public static IReadOnlyList<string> GetRegisteredFontFamilies()
    {
        lock (RegistryLock)
        {
            return NamedTypefaces.Keys.Order(StringComparer.OrdinalIgnoreCase).ToArray();
        }
    }

    public static SKTypeface ResolveTypeface(string? familyName, bool isBold, bool isItalic)
    {
        var normalized = string.IsNullOrWhiteSpace(familyName) ? "Meiryo" : familyName.Trim();
        return Cache.GetOrAdd((normalized, isBold, isItalic), static key => ResolveCore(key.Family, key.Bold, key.Italic));
    }

    private static SKTypeface ResolveCore(string family, bool isBold, bool isItalic)
    {
        var style = new SKFontStyle(
            isBold ? SKFontStyleWeight.Bold : SKFontStyleWeight.Normal,
            SKFontStyleWidth.Normal,
            isItalic ? SKFontStyleSlant.Italic : SKFontStyleSlant.Upright);

        lock (RegistryLock)
        {
            if (NamedTypefaces.TryGetValue(family, out var registered))
                return registered;
        }

        // Try matching a system typeface if available (Desktop Windows/macOS/Linux).
        var matched = SKFontManager.Default.MatchFamily(family, style);
        if (matched is not null && !string.IsNullOrEmpty(matched.FamilyName) &&
            string.Equals(matched.FamilyName, family, StringComparison.OrdinalIgnoreCase))
        {
            return matched;
        }

        // Fall back to registered embedded font first in sandboxed/WASM environments.
        lock (RegistryLock)
        {
            if (_defaultFallback is not null)
            {
                matched?.Dispose();
                return _defaultFallback;
            }
        }

        if (matched is not null)
            return matched;

        return SKTypeface.FromFamilyName(family, style) ?? SKTypeface.Default;
    }

    /// <summary>Finds a typeface that can render <paramref name="codepoint"/>, preferring <paramref name="preferred"/>.</summary>
    public static SKTypeface ResolveTypefaceForGlyph(SKTypeface preferred, int codepoint)
    {
        if (preferred.ContainsGlyph(codepoint))
            return preferred;

        lock (RegistryLock)
        {
            foreach (var registered in RegisteredTypefaces)
            {
                if (registered.ContainsGlyph(codepoint))
                    return registered;
            }
        }

        var fallback = SKFontManager.Default.MatchCharacter(codepoint);
        return fallback ?? preferred;
    }

    internal static (string FontFamily, bool IsBold, bool IsItalic, double WidthFactor, double Shear) ResolveTextAppearance(
        CadDocument document,
        StyleId? textStyleId,
        CadTransientTextFormat? transientFormat = null)
    {
        if (transientFormat is not null)
        {
            var (wf, sh) = CreateWidthAndShear(transientFormat.WidthFactor, transientFormat.ObliqueAngleRadians);
            return (transientFormat.FontFamily, transientFormat.IsBold, transientFormat.IsItalic, wf, sh);
        }

        if (textStyleId is { } id && document.TryGetStyle(id, out var style) && style is CadTextStyle textStyle)
        {
            var (wf, sh) = CreateWidthAndShear(textStyle.WidthFactor, textStyle.ObliqueAngle);
            return (textStyle.FontFamily, textStyle.IsBold, textStyle.IsItalic, wf, sh);
        }

        return ("Meiryo", false, false, 1.0, 0.0);
    }

    internal static (double WidthFactor, double Shear) CreateWidthAndShear(double widthFactor, double obliqueAngle) =>
        (double.IsFinite(widthFactor) && widthFactor > 0 ? widthFactor : 1.0,
         double.IsFinite(obliqueAngle) ? Math.Tan(Math.Clamp(obliqueAngle, -MaximumOblique, MaximumOblique)) : 0.0);

    public static bool TryMeasureTextBounds(
        CadDocument document,
        string text,
        double height,
        StyleId? textStyleId,
        out CadRectD localBounds)
    {
        localBounds = CadRectD.Empty;
        if (!double.IsFinite(height) || height <= 0)
            return false;

        var (fontFamily, isBold, isItalic, widthFactor, shear) = ResolveTextAppearance(document, textStyleId);
        var typeface = ResolveTypeface(fontFamily, isBold, isItalic);
        var fontSize = (float)(height * CadText.FontSizeScale);
        if (!(fontSize > 0) || !float.IsFinite(fontSize))
            return false;

        using var font = new SKFont(typeface, fontSize)
        {
            Subpixel = true,
            Edging = SKFontEdging.Antialias
        };
        var metrics = font.Metrics;
        var lineHeight = Math.Max((double)(metrics.Descent - metrics.Ascent + metrics.Leading), height);
        var safeText = string.IsNullOrEmpty(text) ? " " : text;
        var lines = SplitLines(safeText);

        var maxWidth = 0.0;
        var minLeft = 0.0;
        foreach (var line in lines)
        {
            var segment = line.Length == 0 ? " " : line;
            var advance = MeasureLineAdvance(font, typeface, segment);
            font.MeasureText(segment, out var inkBounds);
            minLeft = Math.Min(minLeft, Math.Min(0.0, inkBounds.Left));
            maxWidth = Math.Max(maxWidth, Math.Max(advance, inkBounds.Right));
        }

        var totalHeight = Math.Max(lineHeight * lines.Length, height);
        var minWidth = Math.Max(height * CadText.FontSizeScale * 0.25, 1e-6);
        var right = Math.Max(maxWidth, minLeft + minWidth);
        var bottom = Math.Max(totalHeight, Math.Max(height, 1e-6));

        var raw = CadRectD.FromLTRB(minLeft, 0.0, right, bottom);
        localBounds = ApplyWidthAndShear(raw, (widthFactor, shear));
        return !localBounds.IsEmpty;
    }

    internal static double MeasureLineAdvance(SKFont primaryFont, SKTypeface primaryTypeface, string line)
    {
        if (string.IsNullOrEmpty(line))
            return 0;

        // Fast path when all glyphs are covered by the primary typeface.
        if (HasAllGlyphs(primaryTypeface, line))
            return primaryFont.MeasureText(line);

        double total = 0;
        var i = 0;
        while (i < line.Length)
        {
            var cp = char.ConvertToUtf32(line, i);
            var charLen = char.IsSurrogatePair(line, i) ? 2 : 1;
            var face = ResolveTypefaceForGlyph(primaryTypeface, cp);
            var start = i;
            i += charLen;
            while (i < line.Length)
            {
                var nextCp = char.ConvertToUtf32(line, i);
                if (!ReferenceEquals(ResolveTypefaceForGlyph(primaryTypeface, nextCp), face))
                    break;
                i += char.IsSurrogatePair(line, i) ? 2 : 1;
            }

            var run = line.Substring(start, i - start);
            if (ReferenceEquals(face, primaryTypeface))
            {
                total += primaryFont.MeasureText(run);
            }
            else
            {
                using var runFont = new SKFont(face, primaryFont.Size) { Subpixel = true };
                total += runFont.MeasureText(run);
            }
        }

        return total;
    }

    internal static bool HasAllGlyphs(SKTypeface typeface, string text)
    {
        for (var i = 0; i < text.Length;)
        {
            var cp = char.ConvertToUtf32(text, i);
            if (!char.IsControl(text[i]) && !typeface.ContainsGlyph(cp))
                return false;
            i += char.IsSurrogatePair(text, i) ? 2 : 1;
        }
        return true;
    }

    internal static string[] SplitLines(string text)
    {
        if (string.IsNullOrEmpty(text))
            return [" "];
        return text.Replace("\r\n", "\n", StringComparison.Ordinal).Replace('\r', '\n').Split('\n');
    }

    internal static CadRectD ApplyWidthAndShear(CadRectD bounds, (double WidthFactor, double Shear) widthAndShear)
    {
        if (bounds.IsEmpty || (widthAndShear.WidthFactor == 1.0 && widthAndShear.Shear == 0.0))
            return bounds;

        var (width, shear) = widthAndShear;
        var left = Math.Min(width * bounds.MinX + shear * bounds.MinY, width * bounds.MinX + shear * bounds.MaxY);
        var right = Math.Max(width * bounds.MaxX + shear * bounds.MinY, width * bounds.MaxX + shear * bounds.MaxY);
        return CadRectD.FromLTRB(left, bounds.MinY, right, bounds.MaxY);
    }
}
