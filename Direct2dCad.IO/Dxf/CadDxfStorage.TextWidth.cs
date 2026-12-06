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

    // Imported text has no text style, so the renderer draws it in Meiryo (Direct2DTextServices); its advance widths are
    // read from the Windows font once per process, and are null where it is not installed.
    private static readonly Lazy<TrueTypeAdvanceWidths?> MeiryoAdvanceWidths = new(static () =>
    {
        var fonts = Environment.GetFolderPath(Environment.SpecialFolder.Fonts);
        return string.IsNullOrEmpty(fonts) ? null : PdfTrueTypeFont.TryReadAdvanceWidths(Path.Combine(fonts, "meiryo.ttc"));
    });

    /// <summary>
    /// The width one line of imported text will be drawn at. It has no text style, so the renderer uses Meiryo at an em
    /// of <see cref="CadText.FontSizeScale"/> heights: Meiryo's own advances where the font is installed, otherwise an
    /// estimate. A surrogate pair is one character; marks and format characters take no room. Kerning is left out.
    /// </summary>
    internal static double EstimateTextWidth(string line, double height) =>
        EstimateTextWidth(line, height, MeiryoAdvanceWidths.Value);

    /// <summary><see cref="EstimateTextWidth(string, double)"/> with the advances of <paramref name="font"/>, or estimated.</summary>
    internal static double EstimateTextWidth(string line, double height, TrueTypeAdvanceWidths? font)
    {
        var ems = 0.0;
        foreach (var rune in line.EnumerateRunes())
            ems += AdvanceEms(rune.Value, font);
        return ems * height * CadText.FontSizeScale;
    }

    // A tab is drawn as a space; default-ignorable, format and control characters and marks take no room.
    private static double AdvanceEms(int codePoint, TrueTypeAdvanceWidths? font)
    {
        if (codePoint == '\t')
            codePoint = ' ';
        if (CadTextCharacters.IsDefaultIgnorable(codePoint))
            return 0.0;
        var category = CharUnicodeInfo.GetUnicodeCategory(codePoint);
        if (category is UnicodeCategory.NonSpacingMark or UnicodeCategory.EnclosingMark or UnicodeCategory.Format or UnicodeCategory.Control)
            return 0.0;
        if (font is not null && font.TryGetAdvance(codePoint, out var ems))
            return ems;
        if (IsEastAsianWide(codePoint))
            return 1.0;
        return category == UnicodeCategory.SpaceSeparator ? SpaceAdvanceEm : NarrowAdvanceEm;
    }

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
    /// </summary>
    private static void WrapParagraph(
        string paragraph, double height, double width, TrueTypeAdvanceWidths? font, List<string> lines, CancellationToken token)
    {
        var widthEms = width / (height * CadText.FontSizeScale) * (1 + 1e-9);
        var lineStart = 0;
        var lineEms = 0.0;
        // Where the line may end, and where the next one then starts; -1 while the line has no break opportunity.
        var breakEnd = -1;
        var breakNext = -1;
        var previousSpace = false;
        var previousWide = false;
        var steps = 0;
        for (var at = 0; at < paragraph.Length;)
        {
            if ((++steps & 0xFFF) == 0)
                token.ThrowIfCancellationRequested();
            var element = paragraph.AsSpan(at, StringInfo.GetNextTextElementLength(paragraph.AsSpan(at)));
            Rune.DecodeFromUtf16(element, out var first, out _);
            var ems = 0.0;
            foreach (var rune in element.EnumerateRunes())
                ems += AdvanceEms(rune.Value, font);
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
                if (hasContent && !previousSpace && (wide || previousWide))
                    (breakEnd, breakNext) = (at, at);
                if (hasContent && lineEms + ems > widthEms)
                {
                    var (end, next) = breakEnd > lineStart ? (breakEnd, breakNext) : (at, at);
                    lines.Add(paragraph[lineStart..end]);
                    // The next line is measured again from its start.
                    lineStart = at = next;
                    lineEms = 0.0;
                    breakEnd = breakNext = -1;
                    previousSpace = previousWide = false;
                    continue;
                }
            }
            lineEms += ems;
            previousSpace = space;
            previousWide = wide;
            at += element.Length;
        }
        lines.Add(paragraph[lineStart..]);
    }
}
