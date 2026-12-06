using System.Globalization;
using System.Text;
using Direct2dCad.Db.Data.Entities;
using Direct2dCad.IO.Export;
using Direct2dCad.IO.Pdf;

namespace Direct2dCad.IO.Dxf;

public sealed partial class CadDxfStorage
{
    // Advances in em for when Meiryo cannot be read: its average over printable ASCII, its space, and a whole em for the
    // East Asian wide characters.
    private const double NarrowAdvanceEm = 0.6;
    private const double SpaceAdvanceEm = 0.34;

    /// <summary>
    /// The fonts imported text is measured with: the one it is drawn in, and those DirectWrite falls back to for what that
    /// one lacks, emoji to Segoe UI Emoji (about 1.37 em wide, not 1) and other symbols to Segoe UI Symbol. Null for a
    /// font that is not installed.
    /// </summary>
    internal sealed record TextWidthFonts(
        TrueTypeAdvanceWidths? Primary, TrueTypeAdvanceWidths? Emoji = null, TrueTypeAdvanceWidths? Symbol = null);

    // Imported text has no text style, so the renderer draws it in Meiryo (Direct2DTextServices); the advance widths are
    // read from the Windows fonts once per process.
    private static readonly Lazy<TextWidthFonts> SystemTextWidthFonts = new(static () =>
    {
        var fonts = Environment.GetFolderPath(Environment.SpecialFolder.Fonts);
        TrueTypeAdvanceWidths? Read(string file) =>
            string.IsNullOrEmpty(fonts) ? null : PdfTrueTypeFont.TryReadAdvanceWidths(Path.Combine(fonts, file));
        return new TextWidthFonts(Read("meiryo.ttc"), Read("seguiemj.ttf"), Read("seguisym.ttf"));
    });

    /// <summary>
    /// The width one line of imported text will be drawn at. It has no text style, so the renderer uses Meiryo at an em
    /// of <see cref="CadText.FontSizeScale"/> heights, and the fallback fonts for what Meiryo lacks: their own advances
    /// where the fonts are installed, otherwise an estimate. A surrogate pair is one character; marks and format
    /// characters take no room; an emoji sequence is measured as the glyphs it is drawn as. Kerning is left out.
    /// </summary>
    internal static double EstimateTextWidth(string line, double height) =>
        EstimateTextWidth(line, height, SystemTextWidthFonts.Value);

    /// <summary><see cref="EstimateTextWidth(string, double)"/> with the advances of <paramref name="font"/> alone, or estimated.</summary>
    internal static double EstimateTextWidth(string line, double height, TrueTypeAdvanceWidths? font) =>
        EstimateTextWidth(line, height, new TextWidthFonts(font));

    /// <summary><see cref="EstimateTextWidth(string, double)"/> with the advances of <paramref name="fonts"/>.</summary>
    internal static double EstimateTextWidth(string line, double height, TextWidthFonts fonts)
    {
        var ems = 0.0;
        for (var at = 0; at < line.Length;)
        {
            var element = line.AsSpan(at, StringInfo.GetNextTextElementLength(line.AsSpan(at)));
            ems += ElementEms(element, fonts);
            at += element.Length;
        }
        return ems * height * CadText.FontSizeScale;
    }

    // A grapheme cluster: an emoji sequence (a ZWJ sequence, skin tone or keycap) as the glyphs of the font that has it
    // whole, a skin tone or family as one, like the PDF export draws it; anything else character by character.
    private static double ElementEms(ReadOnlySpan<char> element, TextWidthFonts fonts)
    {
        if (CadTextCharacters.IsFallbackCluster(element, out var emojiPresentation, out _))
        {
            Rune.DecodeFromUtf16(element, out var first, out _);
            var emojiFirst = emojiPresentation || IsEmojiPresentation(first.Value);
            ReadOnlySpan<TrueTypeAdvanceWidths?> order = emojiPresentation
                ? [fonts.Emoji, fonts.Primary, fonts.Symbol]
                : [fonts.Primary, emojiFirst ? fonts.Emoji : fonts.Symbol, emojiFirst ? fonts.Symbol : fonts.Emoji];
            foreach (var font in order)
            {
                if (font is not null && font.TryMeasureCluster(element, out var clusterEms))
                    return clusterEms;
            }
        }
        var ems = 0.0;
        foreach (var rune in element.EnumerateRunes())
            ems += AdvanceEms(rune.Value, fonts);
        return ems;
    }

    // A tab is drawn as a space; default-ignorable, format and control characters and marks take no room. What Meiryo
    // lacks is measured in the font DirectWrite falls back to: an emoji in Segoe UI Emoji, another symbol in Segoe UI
    // Symbol, each before the other.
    private static double AdvanceEms(int codePoint, TextWidthFonts fonts)
    {
        if (codePoint == '\t')
            codePoint = ' ';
        if (CadTextCharacters.IsDefaultIgnorable(codePoint))
            return 0.0;
        var category = CharUnicodeInfo.GetUnicodeCategory(codePoint);
        if (category is UnicodeCategory.NonSpacingMark or UnicodeCategory.EnclosingMark or UnicodeCategory.Format or UnicodeCategory.Control)
            return 0.0;
        var emoji = IsEmojiPresentation(codePoint);
        if (fonts.Primary is { } primary && primary.TryGetAdvance(codePoint, out var ems) ||
            (emoji ? fonts.Emoji : fonts.Symbol) is { } first && first.TryGetAdvance(codePoint, out ems) ||
            (emoji ? fonts.Symbol : fonts.Emoji) is { } second && second.TryGetAdvance(codePoint, out ems))
        {
            return ems;
        }
        if (IsEastAsianWide(codePoint))
            return 1.0;
        return category == UnicodeCategory.SpaceSeparator ? SpaceAdvanceEm : NarrowAdvanceEm;
    }

    // Characters drawn as emoji by default (Emoji_Presentation, emoji-data.txt): the emoji blocks beyond the BMP (where
    // Segoe UI Emoji lacks a symbol, Segoe UI Symbol has it), and those of the BMP.
    private static bool IsEmojiPresentation(int c) => c is
        >= 0x1F000 and <= 0x1FAFF or
        >= 0x231A and <= 0x231B or
        >= 0x23E9 and <= 0x23EC or
        0x23F0 or 0x23F3 or
        >= 0x25FD and <= 0x25FE or
        >= 0x2614 and <= 0x2615 or
        >= 0x2648 and <= 0x2653 or
        0x267F or 0x2693 or 0x26A1 or
        >= 0x26AA and <= 0x26AB or
        >= 0x26BD and <= 0x26BE or
        >= 0x26C4 and <= 0x26C5 or
        0x26CE or 0x26D4 or 0x26EA or
        >= 0x26F2 and <= 0x26F3 or
        0x26F5 or 0x26FA or 0x26FD or 0x2705 or
        >= 0x270A and <= 0x270B or
        0x2728 or 0x274C or 0x274E or
        >= 0x2753 and <= 0x2755 or
        0x2757 or
        >= 0x2795 and <= 0x2797 or
        0x27B0 or 0x27BF or
        >= 0x2B1B and <= 0x2B1C or
        0x2B50 or 0x2B55;

    // East Asian Width W and F (UAX #11) for the blocks CAD text uses (hangul, CJK punctuation and ideographs with the
    // supplementary planes, kana, fullwidth forms, emoji) and the Ambiguous symbols Meiryo draws a whole em wide: dashes,
    // daggers, ellipsis, per mille, reference mark, letterlike units, Roman numerals, arrows, some maths, circled
    // numbers, box drawing, blocks, geometric shapes, stars, card suits and notes. Halfwidth katakana stays narrow.
    private static bool IsEastAsianWide(int c) => c is
        >= 0x1100 and <= 0x115F or
        >= 0x2014 and <= 0x2016 or
        >= 0x2020 and <= 0x2021 or
        >= 0x2025 and <= 0x2026 or
        >= 0x2030 and <= 0x2031 or
        >= 0x203B and <= 0x203C or
        0x2103 or 0x2109 or 0x2113 or 0x2116 or 0x2121 or 0x212B or
        >= 0x2150 and <= 0x216B or
        >= 0x2170 and <= 0x217B or
        >= 0x2190 and <= 0x2194 or
        >= 0x2196 and <= 0x2199 or
        0x21D2 or 0x21D4 or
        0x2200 or 0x2203 or 0x2207 or 0x221D or 0x221E or 0x2234 or 0x2235 or
        0x2312 or
        >= 0x2460 and <= 0x24FF or
        >= 0x2500 and <= 0x2595 or
        >= 0x25A0 and <= 0x25FF or
        >= 0x2600 and <= 0x2603 or
        >= 0x2605 and <= 0x2606 or
        >= 0x260E and <= 0x260F or
        0x2640 or 0x2642 or
        >= 0x2660 and <= 0x266F or
        >= 0x2776 and <= 0x2793 or
        >= 0x2E80 and <= 0x303E or
        >= 0x3041 and <= 0x33FF or
        >= 0x3400 and <= 0x4DBF or
        >= 0x4E00 and <= 0x9FFF or
        >= 0xA000 and <= 0xA4CF or
        >= 0xA960 and <= 0xA97F or
        >= 0xAC00 and <= 0xD7A3 or
        >= 0xF900 and <= 0xFAFF or
        >= 0xFE10 and <= 0xFE19 or
        >= 0xFE30 and <= 0xFE6F or
        >= 0xFF00 and <= 0xFF60 or
        >= 0xFFE0 and <= 0xFFE6 or
        >= 0x1F000 and <= 0x1FAFF or
        >= 0x20000 and <= 0x3FFFD;

    /// <summary>
    /// Adds to <paramref name="lines"/> the lines AutoCAD wraps <paramref name="paragraph"/> to in an MTEXT reference
    /// rectangle <paramref name="width"/> wide, measured as this app draws them (<see cref="EstimateTextWidth(string, double)"/>):
    /// after spaces, which hang past the edge and are dropped at a break, and before or after East Asian wide characters;
    /// inside a word only when that word alone is wider than the rectangle. Characters are never split from their marks.
    /// Japanese and Chinese line breaking rules (JIS X 4051) hold at every break: no line starts with closing punctuation,
    /// an iteration or prolonged sound mark or a small kana, and none ends with an opening bracket.
    /// </summary>
    private static void WrapParagraph(
        string paragraph, double height, double width, TextWidthFonts fonts, List<string> lines, CancellationToken token)
    {
        var widthEms = width / (height * CadText.FontSizeScale) * (1 + 1e-9);
        var lineStart = 0;
        var lineEms = 0.0;
        // Where the line may end, and where the next one then starts; -1 while the line has no break opportunity.
        var breakEnd = -1;
        var breakNext = -1;
        var previousSpace = false;
        var previousWide = false;
        var previous = -1;
        // Where each text element of the line starts, for a forced break to step back over.
        var starts = new List<int>();
        var steps = 0;
        for (var at = 0; at < paragraph.Length;)
        {
            if ((++steps & 0xFFF) == 0)
                token.ThrowIfCancellationRequested();
            var element = paragraph.AsSpan(at, StringInfo.GetNextTextElementLength(paragraph.AsSpan(at)));
            Rune.DecodeFromUtf16(element, out var first, out _);
            var ems = ElementEms(element, fonts);
            var space = first.Value is ' ' or '\t';
            var wide = IsEastAsianWide(first.Value);
            var hasContent = at > lineStart;
            if (space)
            {
                if (hasContent && !previousSpace)
                    breakEnd = at;
                breakNext = at + element.Length;
            }
            else
            {
                if (hasContent && !previousSpace && (wide || previousWide) && MayBreakBetween(previous, first.Value))
                    (breakEnd, breakNext) = (at, at);
                if (hasContent && lineEms + ems > widthEms)
                {
                    var end = breakEnd > lineStart ? breakEnd : ForcedBreak(paragraph, starts, at);
                    var next = breakEnd > lineStart ? breakNext : end;
                    lines.Add(paragraph[lineStart..end]);
                    // The next line is measured again from its start.
                    lineStart = at = next;
                    lineEms = 0.0;
                    breakEnd = breakNext = previous = -1;
                    previousSpace = previousWide = false;
                    starts.Clear();
                    continue;
                }
            }
            lineEms += ems;
            previousSpace = space;
            previousWide = wide;
            previous = first.Value;
            starts.Add(at);
            at += element.Length;
        }
        // Punctuation hanging at the end of the paragraph leaves no line after it.
        if (lineStart < paragraph.Length || lineStart == 0)
            lines.Add(paragraph[lineStart..]);
    }

    // Where a line with no break opportunity is broken: before the element that does not fit, or, when that would start
    // the next line with closing punctuation or end this one with an opening bracket, one element earlier, and so on back
    // to the line's second element. When no break there is allowed either, the punctuation hangs past the edge: the
    // break moves on past it.
    private static int ForcedBreak(string paragraph, List<int> starts, int at)
    {
        for (var k = starts.Count; k > 0; k--)
        {
            var position = k == starts.Count ? at : starts[k];
            if (MayBreakBetween(FirstCodePoint(paragraph, starts[k - 1]), FirstCodePoint(paragraph, position)))
                return position;
        }
        var before = starts.Count > 0 ? FirstCodePoint(paragraph, starts[^1]) : -1;
        var end = at;
        while (end < paragraph.Length)
        {
            var current = FirstCodePoint(paragraph, end);
            if (MayBreakBetween(before, current))
                break;
            before = current;
            end += StringInfo.GetNextTextElementLength(paragraph.AsSpan(end));
        }
        return end;
    }

    private static int FirstCodePoint(string text, int at)
    {
        Rune.DecodeFromUtf16(text.AsSpan(at), out var rune, out _);
        return rune.Value;
    }

    // JIS X 4051 basics: a line may not start with closing brackets or quotes, hyphens and wave dashes, dividing
    // punctuation, middle dots, colons, full stops, commas, ellipses, iteration marks, the prolonged sound mark, small
    // kana or postfixed units; it may not end with opening brackets or quotes. -1 is the start of the paragraph.
    private static bool MayBreakBetween(int before, int after) => !NoBreakAfter(before) && !NoBreakBefore(after);

    private static bool NoBreakBefore(int c) => c is
        ')' or ']' or '}' or ',' or '.' or ':' or ';' or '!' or '?' or '%' or
        0x00B0 or 0x00BB or 0x2019 or 0x201D or 0x2010 or 0x2013 or 0x2014 or 0x2025 or 0x2026 or 0x2030 or 0x2032 or
        0x2033 or 0x203C or 0x2047 or 0x2048 or 0x2049 or 0x2103 or 0x2986 or
        0x3001 or 0x3002 or 0x3005 or 0x3009 or 0x300B or 0x300D or 0x300F or 0x3011 or 0x3015 or 0x3017 or 0x3019 or
        0x301B or 0x301C or 0x301F or 0x303B or 0x30A0 or 0x30FB or 0x30FC or 0x30FD or 0x30FE or 0x309B or 0x309C or
        0x309D or 0x309E or
        // Small hiragana and katakana.
        0x3041 or 0x3043 or 0x3045 or 0x3047 or 0x3049 or 0x3063 or 0x3083 or 0x3085 or 0x3087 or 0x308E or 0x3095 or
        0x3096 or 0x30A1 or 0x30A3 or 0x30A5 or 0x30A7 or 0x30A9 or 0x30C3 or 0x30E3 or 0x30E5 or 0x30E7 or 0x30EE or
        0x30F5 or 0x30F6 or >= 0x31F0 and <= 0x31FF or
        // Fullwidth and halfwidth forms.
        0xFF01 or 0xFF05 or 0xFF09 or 0xFF0C or 0xFF0E or 0xFF1A or 0xFF1B or 0xFF1F or 0xFF3D or 0xFF5D or 0xFF5E or
        0xFF60 or 0xFF61 or 0xFF63 or 0xFF64 or 0xFF65 or >= 0xFF67 and <= 0xFF70 or 0xFF9E or 0xFF9F;

    private static bool NoBreakAfter(int c) => c is
        '(' or '[' or '{' or 0x00AB or 0x2018 or 0x201C or 0x2985 or
        0x3008 or 0x300A or 0x300C or 0x300E or 0x3010 or 0x3014 or 0x3016 or 0x3018 or 0x301A or 0x301D or
        0xFF08 or 0xFF3B or 0xFF5B or 0xFF5F or 0xFF62;
}
