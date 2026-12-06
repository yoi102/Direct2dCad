using System.Numerics;

namespace Direct2dCad.IO.Pdf;

/// <summary>
/// The glyph positioning of an OpenType GPOS table that sets the pieces of an emoji sequence over each other: the
/// lookups of the 'dist' feature. Segoe UI Emoji draws a family or a couple of two skin tones as several glyphs that
/// coverage-based chained contexts (type 8 format 3) move with single adjustments (type 1), so only those are applied,
/// and only their horizontal placement and advance.
/// </summary>
internal sealed class PdfGlyphPositioning : PdfLayoutTable
{
    private static readonly string[] FeatureTags = ["dist"];

    private PdfGlyphPositioning(byte[] table, (int, int[]) lookups) : base(table, lookups, contextType: 8)
    {
    }

    /// <summary>Reads a GPOS table; null when it is malformed or its script asks for none of the features.</summary>
    public static PdfGlyphPositioning? TryRead(byte[] table) =>
        ReadLookups(table, FeatureTags) is { } lookups ? new PdfGlyphPositioning(table, lookups) : null;

    protected override int ApplySubtable(int type, int subtable, List<PdfShapedGlyph> glyphs, int at)
    {
        if (type != 1)
            return -1;
        var index = Coverage(subtable + U16(subtable + 2), glyphs[at].Glyph);
        if (index < 0)
            return -1;
        var format = U16(subtable + 4);
        int record;
        switch (U16(subtable))
        {
            case 1:
                record = subtable + 6;
                break;
            case 2:
                if (index >= U16(subtable + 6))
                    return -1;
                record = subtable + 8 + index * BitOperations.PopCount((uint)format & 0xFF) * 2;
                break;
            default:
                return -1;
        }
        // A value record holds the fields its format names, in bit order: XPlacement, YPlacement, XAdvance, ...
        var placement = (format & 0x1) != 0 ? S16(record) : 0;
        var advance = (format & 0x4) != 0 ? S16(record + ((format & 0x1) != 0 ? 2 : 0) + ((format & 0x2) != 0 ? 2 : 0)) : 0;
        var glyph = glyphs[at];
        glyphs[at] = glyph with { XPlacement = glyph.XPlacement + placement, XAdvance = glyph.XAdvance + advance };
        return at + 1;
    }
}
