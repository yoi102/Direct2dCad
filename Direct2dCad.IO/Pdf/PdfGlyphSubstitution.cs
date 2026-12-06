namespace Direct2dCad.IO.Pdf;

/// <summary>
/// The glyph substitutions of an OpenType GSUB table that turn an emoji sequence into the glyphs drawing it: the lookups
/// of the 'ccmp', 'liga' and 'rlig' features. Segoe UI Emoji builds its ZWJ sequences, skin tones and keycaps from
/// ligatures (type 4) and from coverage-based chained contexts (type 6 format 3) whose nested lookups are single
/// substitutions (type 1) and ligatures, so only those are applied; it uses no extension lookups (type 7).
/// </summary>
internal sealed class PdfGlyphSubstitution : PdfLayoutTable
{
    private static readonly string[] FeatureTags = ["ccmp", "liga", "rlig"];

    private PdfGlyphSubstitution(byte[] table, (int, int[]) lookups) : base(table, lookups, contextType: 6)
    {
    }

    /// <summary>Reads a GSUB table; null when it is malformed or its script asks for none of the features.</summary>
    public static PdfGlyphSubstitution? TryRead(byte[] table) =>
        ReadLookups(table, FeatureTags) is { } lookups ? new PdfGlyphSubstitution(table, lookups) : null;

    protected override int ApplySubtable(int type, int subtable, List<PdfShapedGlyph> glyphs, int at) => type switch
    {
        1 => ApplySingle(subtable, glyphs, at),
        4 => ApplyLigature(subtable, glyphs, at),
        _ => -1
    };

    private int ApplySingle(int subtable, List<PdfShapedGlyph> glyphs, int at)
    {
        var index = Coverage(subtable + U16(subtable + 2), glyphs[at].Glyph);
        if (index < 0)
            return -1;
        int replacement;
        switch (U16(subtable))
        {
            case 1:
                replacement = (glyphs[at].Glyph + S16(subtable + 4)) & 0xFFFF;
                break;
            case 2:
                if (index >= U16(subtable + 4))
                    return -1;
                replacement = U16(subtable + 6 + index * 2);
                break;
            default:
                return -1;
        }
        glyphs[at] = glyphs[at] with { Glyph = replacement };
        return at + 1;
    }

    // The first ligature of the glyph's set whose components follow it replaces them all, and the skippable glyphs
    // passed over between them.
    private int ApplyLigature(int subtable, List<PdfShapedGlyph> glyphs, int at)
    {
        if (U16(subtable) != 1)
            return -1;
        var index = Coverage(subtable + U16(subtable + 2), glyphs[at].Glyph);
        if (index < 0 || index >= U16(subtable + 4))
            return -1;
        var set = subtable + U16(subtable + 6 + index * 2);
        var ligatures = U16(set);
        for (var i = 0; i < ligatures; i++)
        {
            var ligature = set + U16(set + 2 + i * 2);
            var components = U16(ligature + 2);
            if (components == 0)
                continue;
            var last = at;
            for (var c = 1; c < components && last >= 0; c++)
                last = NextGlyph(glyphs, last, U16(ligature + 4 + (c - 1) * 2));
            if (last < 0)
                continue;
            int start = glyphs[at].Start, end = glyphs[at].End;
            for (var k = at + 1; k <= last; k++)
            {
                start = Math.Min(start, glyphs[k].Start);
                end = Math.Max(end, glyphs[k].End);
            }
            glyphs[at] = new PdfShapedGlyph(U16(ligature), start, end);
            glyphs.RemoveRange(at + 1, last - at);
            return at + 1;
        }
        return -1;
    }
}
