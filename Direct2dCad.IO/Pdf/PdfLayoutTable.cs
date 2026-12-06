using System.Buffers.Binary;
using System.Text;
using Direct2dCad.IO.Export;

namespace Direct2dCad.IO.Pdf;

/// <summary>A glyph shaped from a cluster and the part of the cluster's text (UTF-16 units) it stands for.</summary>
internal readonly record struct PdfShapedGlyph(int Glyph, int Start, int End)
{
    /// <summary>How far GPOS moves the glyph, and the pen after it, in font units.</summary>
    public int XPlacement { get; init; }

    public int XAdvance { get; init; }

    /// <summary>
    /// A default-ignorable character other than a joiner, such as a variation selector: matching passes over it unless
    /// it is the glyph matched, as HarfBuzz does, since fonts list emoji sequences without U+FE0F.
    /// </summary>
    public bool Skippable { get; init; }
}

/// <summary>
/// What GSUB and GPOS tables share: the lookups of some features of the default script (else Latin's, else the first
/// script's), applied in lookup order to a cluster's glyphs, and coverage-based chained contexts (format 3) whose
/// nested lookups apply at their input positions. Lookups that skip glyphs by their GDEF class are left out.
/// </summary>
internal abstract class PdfLayoutTable
{
    // Lookup flags that make a lookup skip glyphs by class (IgnoreBaseGlyphs, IgnoreLigatures, IgnoreMarks,
    // UseMarkFilteringSet, MarkAttachmentType): matching them needs GDEF.
    private const int SkippingFlags = 0xFF1E;
    private const int MaximumNesting = 4;

    private readonly int _lookupList;
    private readonly int[] _lookups;
    private readonly int _contextType;

    protected PdfLayoutTable(byte[] table, (int LookupList, int[] Lookups) lookups, int contextType)
    {
        Table = table;
        (_lookupList, _lookups) = lookups;
        _contextType = contextType;
    }

    protected byte[] Table { get; }

    /// <summary>
    /// The glyphs <paramref name="map"/> gives a cluster's characters, substituted and positioned. A default-ignorable
    /// character the font has no glyph for is left out, as is the glyph of one it has that no substitution took into
    /// another: neither draws anything on screen. Each glyph's range takes in what was left out after it. Null when the
    /// font lacks any other character (or the text is not valid UTF-16).
    /// </summary>
    public static List<PdfShapedGlyph>? Shape(
        ReadOnlySpan<char> cluster, Func<int, int> map, PdfGlyphSubstitution? substitution, PdfGlyphPositioning? positioning)
    {
        var glyphs = new List<PdfShapedGlyph>(cluster.Length);
        for (var at = 0; at < cluster.Length;)
        {
            if (Rune.DecodeFromUtf16(cluster[at..], out var rune, out var length) != System.Buffers.OperationStatus.Done)
                return null;
            var glyph = map(rune.Value);
            var ignorable = CadTextCharacters.IsDefaultIgnorable(rune.Value);
            if (glyph != 0)
                glyphs.Add(new PdfShapedGlyph(glyph, at, at + length) { Skippable = ignorable && rune.Value is not (0x200C or 0x200D) });
            else if (!ignorable)
                return null;
            at += length;
        }
        substitution?.Apply(glyphs);
        positioning?.Apply(glyphs);
        for (var k = glyphs.Count - 1; k >= 0; k--)
        {
            if (IsIgnorable(cluster[glyphs[k].Start..glyphs[k].End]))
                glyphs.RemoveAt(k);
        }
        for (var k = 0; k < glyphs.Count; k++)
        {
            var start = k == 0 ? 0 : glyphs[k - 1].End;
            var end = k == glyphs.Count - 1 ? cluster.Length : Math.Max(start, glyphs[k + 1].Start);
            glyphs[k] = glyphs[k] with { Start = start, End = end };
        }
        return glyphs;
    }

    /// <summary>
    /// Applies the lookups to <paramref name="glyphs"/>; false, with the glyphs left as they were, when the table turns
    /// out to be malformed.
    /// </summary>
    public bool Apply(List<PdfShapedGlyph> glyphs)
    {
        var work = new List<PdfShapedGlyph>(glyphs);
        try
        {
            foreach (var lookup in _lookups)
            {
                for (var at = 0; at < work.Count;)
                {
                    var next = ApplyLookup(lookup, work, at, 0);
                    at = next > at ? next : at + 1;
                }
            }
        }
        catch (InvalidDataException)
        {
            return false;
        }
        glyphs.Clear();
        glyphs.AddRange(work);
        return true;
    }

    /// <summary>The lookups the default script's <paramref name="featureTags"/> use; null when there are none.</summary>
    protected static (int LookupList, int[] Lookups)? ReadLookups(byte[] table, string[] featureTags)
    {
        try
        {
            if (U16(table, 0) != 1)
                return null;
            var scriptList = U16(table, 4);
            var featureList = U16(table, 6);
            var lookupList = U16(table, 8);
            int defaultScript = -1, latin = -1, first = -1;
            var scripts = U16(table, scriptList);
            for (var i = 0; i < scripts; i++)
            {
                var tag = Tag(table, scriptList + 2 + i * 6);
                var script = scriptList + U16(table, scriptList + 6 + i * 6);
                if (tag == "DFLT")
                    defaultScript = script;
                else if (tag == "latn")
                    latin = script;
                if (i == 0)
                    first = script;
            }
            var chosen = defaultScript >= 0 ? defaultScript : latin >= 0 ? latin : first;
            if (chosen < 0 || U16(table, chosen) == 0)
                return null;
            var langSys = chosen + U16(table, chosen);
            var features = U16(table, featureList);
            var lookups = new SortedSet<int>();
            var required = U16(table, langSys + 2);
            var count = U16(table, langSys + 4);
            for (var i = -1; i < count; i++)
            {
                var feature = i < 0 ? required : U16(table, langSys + 6 + i * 2);
                if (feature >= features || !featureTags.Contains(Tag(table, featureList + 2 + feature * 6)))
                    continue;
                var at = featureList + U16(table, featureList + 6 + feature * 6);
                var lookupCount = U16(table, at + 2);
                for (var k = 0; k < lookupCount; k++)
                    lookups.Add(U16(table, at + 4 + k * 2));
            }
            lookups.RemoveWhere(index => index >= U16(table, lookupList));
            return lookups.Count == 0 ? null : (lookupList, [.. lookups]);
        }
        catch (InvalidDataException)
        {
            return null;
        }
    }

    /// <summary>Applies a lookup subtable of a type other than the chained context at a position; as ApplyLookup.</summary>
    protected abstract int ApplySubtable(int type, int subtable, List<PdfShapedGlyph> glyphs, int at);

    // Applies the first subtable of a lookup that matches at a position; the position after what it changed, or -1.
    private int ApplyLookup(int index, List<PdfShapedGlyph> glyphs, int at, int depth)
    {
        if (depth > MaximumNesting || index >= U16(_lookupList))
            return -1;
        var lookup = _lookupList + U16(_lookupList + 2 + index * 2);
        var type = U16(lookup);
        if ((U16(lookup + 2) & SkippingFlags) != 0)
            return -1;
        var subtables = U16(lookup + 4);
        for (var i = 0; i < subtables; i++)
        {
            var subtable = lookup + U16(lookup + 6 + i * 2);
            var next = type == _contextType ? ApplyChainedContext(subtable, glyphs, at, depth) : ApplySubtable(type, subtable, glyphs, at);
            if (next >= 0)
                return next;
        }
        return -1;
    }

    // Format 3: a coverage per backtrack, input and lookahead glyph; the nested lookups apply at the input positions they
    // name, and processing goes on after the input.
    private int ApplyChainedContext(int subtable, List<PdfShapedGlyph> glyphs, int at, int depth)
    {
        if (U16(subtable) != 3)
            return -1;
        var p = subtable + 2;
        var backtrack = U16(p);
        var j = at;
        for (var k = 0; k < backtrack && j >= 0; k++)
            j = Previous(glyphs, j, subtable + U16(p + 2 + k * 2));
        if (j < 0)
            return -1;
        p += 2 + backtrack * 2;
        var input = U16(p);
        if (input == 0 || Coverage(subtable + U16(p + 2), glyphs[at].Glyph) < 0)
            return -1;
        var positions = new int[input];
        positions[0] = j = at;
        for (var k = 1; k < input && j >= 0; k++)
            positions[k] = j = Next(glyphs, j, subtable + U16(p + 2 + k * 2));
        if (j < 0)
            return -1;
        p += 2 + input * 2;
        var lookahead = U16(p);
        for (var k = 0; k < lookahead && j >= 0; k++)
            j = Next(glyphs, j, subtable + U16(p + 2 + k * 2));
        if (j < 0)
            return -1;
        p += 2 + lookahead * 2;
        var records = U16(p);
        for (var r = 0; r < records; r++)
        {
            var sequence = U16(p + 2 + r * 4);
            if (sequence >= input || positions[sequence] >= glyphs.Count)
                continue;
            var position = positions[sequence];
            var before = glyphs.Count;
            ApplyLookup(U16(p + 4 + r * 4), glyphs, position, depth + 1);
            var removed = before - glyphs.Count;
            for (var k = 0; k < input && removed > 0; k++)
            {
                if (positions[k] > position)
                    positions[k] = Math.Max(position, positions[k] - removed);
            }
        }
        return Math.Max(positions[input - 1] + 1, at + 1);
    }

    // The next glyph after `from` the coverage matches, passing over skippable glyphs it does not; -1 when there is none.
    private int Next(List<PdfShapedGlyph> glyphs, int from, int coverage)
    {
        for (var j = from + 1; j < glyphs.Count; j++)
        {
            if (Coverage(coverage, glyphs[j].Glyph) >= 0)
                return j;
            if (!glyphs[j].Skippable)
                return -1;
        }
        return -1;
    }

    private int Previous(List<PdfShapedGlyph> glyphs, int from, int coverage)
    {
        for (var j = from - 1; j >= 0; j--)
        {
            if (Coverage(coverage, glyphs[j].Glyph) >= 0)
                return j;
            if (!glyphs[j].Skippable)
                return -1;
        }
        return -1;
    }

    /// <summary>The next glyph after <paramref name="from"/> that is <paramref name="glyph"/>, passing over skippable ones.</summary>
    protected static int NextGlyph(List<PdfShapedGlyph> glyphs, int from, int glyph)
    {
        for (var j = from + 1; j < glyphs.Count; j++)
        {
            if (glyphs[j].Glyph == glyph)
                return j;
            if (!glyphs[j].Skippable)
                return -1;
        }
        return -1;
    }

    /// <summary>The coverage index of a glyph; -1 when the coverage table does not cover it.</summary>
    protected int Coverage(int coverage, int glyph)
    {
        var format = U16(coverage);
        var count = U16(coverage + 2);
        int low = 0, high = count - 1;
        while (low <= high)
        {
            var mid = (low + high) >>> 1;
            if (format == 1)
            {
                var value = U16(coverage + 4 + mid * 2);
                if (glyph == value)
                    return mid;
                if (glyph < value)
                    high = mid - 1;
                else
                    low = mid + 1;
            }
            else if (format == 2)
            {
                var range = coverage + 4 + mid * 6;
                if (glyph < U16(range))
                    high = mid - 1;
                else if (glyph > U16(range + 2))
                    low = mid + 1;
                else
                    return U16(range + 4) + glyph - U16(range);
            }
            else
            {
                return -1;
            }
        }
        return -1;
    }

    protected int U16(int at) => U16(Table, at);

    protected int S16(int at) => (short)U16(Table, at);

    private static int U16(byte[] table, int at) =>
        at >= 0 && at <= table.Length - 2
            ? BinaryPrimitives.ReadUInt16BigEndian(table.AsSpan(at))
            : throw new InvalidDataException("Layout data outside the table.");

    private static string Tag(byte[] table, int at) =>
        at >= 0 && at <= table.Length - 4 ? Encoding.ASCII.GetString(table, at, 4) : throw new InvalidDataException("Layout data outside the table.");

    private static bool IsIgnorable(ReadOnlySpan<char> text)
    {
        foreach (var rune in text.EnumerateRunes())
        {
            if (!CadTextCharacters.IsDefaultIgnorable(rune.Value))
                return false;
        }
        return true;
    }
}
