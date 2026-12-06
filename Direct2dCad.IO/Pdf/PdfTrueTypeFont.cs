using System.Buffers.Binary;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace Direct2dCad.IO.Pdf;

/// <summary>
/// A TrueType font file read only as far as drawing characters beyond the Basic Multilingual Plane and emoji sequences
/// from it in a PDF needs: its full-Unicode cmap (format 12), the emoji ligatures and placements of its GSUB and GPOS
/// tables, the colour layers of its COLR table, the outlines and advance widths of the glyphs used, and a subset of them
/// to embed. Outlines and those tables are read from the file when needed, so a 20 MB CJK font is not loaded to look up
/// one character;
/// the file stays open until the font is disposed, so they come from the file the tables were read from.
/// </summary>
internal sealed class PdfTrueTypeFont : IDisposable
{
    private const uint TrueTypeVersion = 0x00010000;
    private const int MaximumCompositeDepth = 16;

    // OS/2 fsType (OpenType): bits 1-3 are the usage permission, the least restrictive one applying when several are
    // set. A restricted-license font may not be embedded at all, and the outline subset written here is not allowed
    // for a font that forbids subsetting or allows only its bitmaps to be embedded.
    private const int UsagePermissions = 0x000E;
    private const int RestrictedLicenseEmbedding = 0x0002;
    private const int NoSubsetting = 0x0100;
    private const int BitmapEmbeddingOnly = 0x0200;

    private static readonly string[] RequiredTables = ["head", "hhea", "maxp", "hmtx", "loca", "glyf", "cmap"];

    private readonly SafeFileHandle _file;
    private readonly long _length;
    private readonly (long Offset, int Length) _glyf;
    // Start code, end code and start glyph of each format 12 group, ordered by start code.
    private readonly uint[] _groups;
    private readonly uint[] _loca;
    private readonly byte[] _hmtx;
    private readonly byte[] _maxp;
    private readonly int _numberOfHMetrics;
    private readonly byte[] _head;
    private readonly byte[] _hhea;
    private readonly Dictionary<int, byte[]> _glyphs = [];
    // Hinting programs and the OS/2 metrics some readers look for go into the subset as they are.
    private readonly Dictionary<string, byte[]> _extraTables;
    private readonly Dictionary<string, (long Offset, int Length)> _tables;
    private PdfGlyphSubstitution? _substitution;
    private PdfGlyphPositioning? _positioning;
    private PdfColorGlyphs? _colorGlyphs;
    private bool _layoutRead;
    private bool _colorGlyphsRead;

    private PdfTrueTypeFont(
        SafeFileHandle file, long length, Dictionary<string, (long Offset, int Length)> tables, uint[] groups, uint[] loca,
        byte[] hmtx, byte[] maxp, byte[] head, byte[] hhea, Dictionary<string, byte[]> extraTables, string postScriptName)
    {
        _file = file;
        _length = length;
        _tables = tables;
        _glyf = tables["glyf"];
        _groups = groups;
        _loca = loca;
        _hmtx = hmtx;
        _maxp = maxp;
        _head = head;
        _hhea = hhea;
        _extraTables = extraTables;
        GlyphCount = loca.Length - 1;
        PostScriptName = postScriptName;
        UnitsPerEm = BinaryPrimitives.ReadUInt16BigEndian(head.AsSpan(18));
        _numberOfHMetrics = BinaryPrimitives.ReadUInt16BigEndian(hhea.AsSpan(34));
    }

    public string PostScriptName { get; }
    public int UnitsPerEm { get; }
    public int GlyphCount { get; }

    public short XMin => BinaryPrimitives.ReadInt16BigEndian(_head.AsSpan(36));
    public short YMin => BinaryPrimitives.ReadInt16BigEndian(_head.AsSpan(38));
    public short XMax => BinaryPrimitives.ReadInt16BigEndian(_head.AsSpan(40));
    public short YMax => BinaryPrimitives.ReadInt16BigEndian(_head.AsSpan(42));
    public short Ascent => BinaryPrimitives.ReadInt16BigEndian(_hhea.AsSpan(4));
    public short Descent => BinaryPrimitives.ReadInt16BigEndian(_hhea.AsSpan(6));

    /// <summary>
    /// Opens the first font of a .ttf or .ttc file; null when it is missing, unreadable, not TrueType or its licence
    /// does not allow embedding a subset of its outlines.
    /// </summary>
    public static PdfTrueTypeFont? TryOpen(string path)
    {
        SafeFileHandle? file = null;
        try
        {
            file = File.OpenHandle(path);
            var length = RandomAccess.GetLength(file);
            if (ReadTableDirectory(file, length) is not { } tables || !RequiredTables.All(tables.ContainsKey))
                return null;

            var extraTables = new Dictionary<string, byte[]>(StringComparer.Ordinal);
            if (tables.TryGetValue("OS/2", out var os2Table))
            {
                var os2 = ReadTable(file, length, os2Table);
                if (os2.Length >= 10 && !AllowsSubsetEmbedding(BinaryPrimitives.ReadUInt16BigEndian(os2.AsSpan(8))))
                    return null;
                extraTables["OS/2"] = os2;
            }
            if (ReadMetrics(file, length, tables) is not { } metrics)
                return null;
            var glyphCount = BinaryPrimitives.ReadUInt16BigEndian(metrics.Maxp.AsSpan(4));
            var locaTable = ReadTable(file, length, tables["loca"]);
            var longLoca = BinaryPrimitives.ReadInt16BigEndian(metrics.Head.AsSpan(50)) != 0;
            if (locaTable.Length < (glyphCount + 1) * (longLoca ? 4 : 2))
                return null;
            var loca = new uint[glyphCount + 1];
            for (var i = 0; i <= glyphCount; i++)
            {
                loca[i] = longLoca
                    ? BinaryPrimitives.ReadUInt32BigEndian(locaTable.AsSpan(i * 4))
                    : BinaryPrimitives.ReadUInt16BigEndian(locaTable.AsSpan(i * 2)) * 2u;
            }
            foreach (var tag in new[] { "cvt ", "fpgm", "prep" })
            {
                if (tables.TryGetValue(tag, out var extra))
                    extraTables[tag] = ReadTable(file, length, extra);
            }
            var name = tables.TryGetValue("name", out var nameTable) ? ReadPostScriptName(ReadTable(file, length, nameTable)) : null;
            var font = new PdfTrueTypeFont(file, length, tables, metrics.Groups, loca, metrics.Hmtx, metrics.Maxp,
                metrics.Head, metrics.Hhea, extraTables, name ?? SanitizeName(Path.GetFileNameWithoutExtension(path)));
            file = null;
            return font;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidDataException or ArgumentException or NotSupportedException)
        {
            return null;
        }
        finally
        {
            file?.Dispose();
        }
    }

    /// <summary>
    /// The advance widths of the first font of a .ttf or .ttc file, with its ligatures, read whole so the file is closed
    /// again; null when it is missing, unreadable or not TrueType. Measuring is not embedding, so the licence is not asked.
    /// </summary>
    public static TrueTypeAdvanceWidths? TryReadAdvanceWidths(string path)
    {
        try
        {
            using var file = File.OpenHandle(path);
            var length = RandomAccess.GetLength(file);
            if (ReadTableDirectory(file, length) is not { } tables || !RequiredTables.All(tables.ContainsKey) ||
                ReadMetrics(file, length, tables) is not { } metrics)
            {
                return null;
            }
            var substitution = tables.TryGetValue("GSUB", out var gsub) ? PdfGlyphSubstitution.TryRead(ReadTable(file, length, gsub)) : null;
            var positioning = tables.TryGetValue("GPOS", out var gpos) ? PdfGlyphPositioning.TryRead(ReadTable(file, length, gpos)) : null;
            return new TrueTypeAdvanceWidths(metrics.Groups, metrics.Hmtx,
                BinaryPrimitives.ReadUInt16BigEndian(metrics.Hhea.AsSpan(34)),
                BinaryPrimitives.ReadUInt16BigEndian(metrics.Maxp.AsSpan(4)),
                BinaryPrimitives.ReadUInt16BigEndian(metrics.Head.AsSpan(18)),
                substitution, positioning);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidDataException or ArgumentException or NotSupportedException)
        {
            return null;
        }
    }

    public void Dispose() => _file.Dispose();

    /// <summary>The glyph drawing <paramref name="codePoint"/>, if the font maps it to one that has an outline.</summary>
    public bool TryGetGlyph(int codePoint, out int glyph)
    {
        glyph = MapGlyph(codePoint);
        if (!HasOutline(glyph))
        {
            glyph = 0;
            return false;
        }
        return true;
    }

    /// <summary>The glyph the cmap maps <paramref name="codePoint"/> to, outline or not; 0 when it maps none.</summary>
    public int MapGlyph(int codePoint)
    {
        var glyph = MapCharacter(_groups, codePoint);
        return glyph < GlyphCount ? glyph : 0;
    }

    /// <summary>Whether <paramref name="glyph"/> (not the missing glyph) can be read and draws something.</summary>
    public bool HasOutline(int glyph) => glyph != 0 && LoadGlyph(glyph, 0) && _glyphs[glyph].Length > 0;

    /// <summary>Advance width of a glyph TryGetGlyph returned, in font units.</summary>
    public int Advance(int glyph) => ReadAdvance(_hmtx, _numberOfHMetrics, glyph);

    /// <summary>Whether the font has colour glyphs (COLR and CPAL tables) to try first for an emoji sequence.</summary>
    public bool HasColorTables => _tables.ContainsKey("COLR") && _tables.ContainsKey("CPAL");

    /// <summary>
    /// The glyphs drawing a grapheme cluster, substituted and positioned (<see cref="PdfLayoutTable.Shape"/>); null when
    /// the font lacks one of its characters or a glyph it would draw has no outline.
    /// </summary>
    public List<PdfShapedGlyph>? Shape(ReadOnlySpan<char> cluster)
    {
        if (!_layoutRead)
        {
            _layoutRead = true;
            _substitution = ReadOptionalTable("GSUB") is { } gsub ? PdfGlyphSubstitution.TryRead(gsub) : null;
            _positioning = ReadOptionalTable("GPOS") is { } gpos ? PdfGlyphPositioning.TryRead(gpos) : null;
        }
        var glyphs = PdfLayoutTable.Shape(cluster, MapGlyph, _substitution, _positioning);
        return glyphs is null || glyphs.Exists(glyph => !HasOutline(glyph.Glyph)) ? null : glyphs;
    }

    /// <summary>
    /// The colour layers of <paramref name="glyph"/> (<see cref="PdfColorGlyphs"/>); null when it has none or one of
    /// them cannot be read, and it is drawn in black and white.
    /// </summary>
    public PdfColorLayer[]? GetColorLayers(int glyph)
    {
        if (!_colorGlyphsRead)
        {
            _colorGlyphsRead = true;
            if (HasColorTables)
                _colorGlyphs = PdfColorGlyphs.TryRead(ReadTablePart(_tables["COLR"]), ReadTablePart(_tables["CPAL"]));
        }
        var layers = _colorGlyphs?.GetLayers(glyph);
        return layers is not null && Array.TrueForAll(layers, layer => layer.Glyph < GlyphCount && LoadGlyph(layer.Glyph, 0)) ? layers : null;
    }

    // A table only some fonts have, read whole when first needed; null when it is missing or cannot be read.
    private byte[]? ReadOptionalTable(string tag)
    {
        try
        {
            return _tables.TryGetValue(tag, out var table) ? ReadTable(_file, _length, table) : null;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidDataException)
        {
            return null;
        }
    }

    // Reads part of a table (a 7 MB COLR table holds a few hundred kilobytes of version 0 records); outside the table or
    // on a read error it throws InvalidDataException.
    private Func<long, int, byte[]> ReadTablePart((long Offset, int Length) table) => (offset, count) =>
    {
        if (offset < 0 || count < 0 || offset + count > table.Length)
            throw new InvalidDataException("Font data outside the table.");
        try
        {
            return Read(_file, _length, table.Offset + offset, count);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            throw new InvalidDataException("Font table unreadable.", e);
        }
    };

    // The glyph a format 12 cmap maps a character to; 0 (the missing glyph) when it maps none.
    internal static int MapCharacter(uint[] groups, int codePoint)
    {
        int low = 0, high = groups.Length / 3 - 1;
        while (low <= high)
        {
            var mid = (low + high) >>> 1;
            if ((uint)codePoint < groups[mid * 3])
                high = mid - 1;
            else if ((uint)codePoint > groups[mid * 3 + 1])
                low = mid + 1;
            else
            {
                var id = groups[mid * 3 + 2] + ((uint)codePoint - groups[mid * 3]);
                return id > ushort.MaxValue ? 0 : (int)id;
            }
        }
        return 0;
    }

    // A glyph's advance in font units; the glyphs after the last long metric share its advance.
    internal static int ReadAdvance(byte[] hmtx, int numberOfHMetrics, int glyph) =>
        BinaryPrimitives.ReadUInt16BigEndian(hmtx.AsSpan(Math.Min(glyph, numberOfHMetrics - 1) * 4));

    private static bool AllowsSubsetEmbedding(int fsType) =>
        (fsType & UsagePermissions) != RestrictedLicenseEmbedding && (fsType & (NoSubsetting | BitmapEmbeddingOnly)) == 0;

    // The table directory of the first font in the file; null when it is not a TrueType font.
    private static Dictionary<string, (long Offset, int Length)>? ReadTableDirectory(SafeFileHandle file, long length)
    {
        var header = Read(file, length, 0, 16);
        var fontOffset = 0L;
        if (header.AsSpan(0, 4).SequenceEqual("ttcf"u8))
            fontOffset = BinaryPrimitives.ReadUInt32BigEndian(header.AsSpan(12));
        var offsetTable = Read(file, length, fontOffset, 12);
        // CFF ('OTTO') outlines would need a CIDFontType0 program; only glyf outlines are embedded.
        if (BinaryPrimitives.ReadUInt32BigEndian(offsetTable) is not (TrueTypeVersion or 0x74727565))
            return null;
        int tableCount = BinaryPrimitives.ReadUInt16BigEndian(offsetTable.AsSpan(4));
        var records = Read(file, length, fontOffset + 12, tableCount * 16);
        var tables = new Dictionary<string, (long Offset, int Length)>(StringComparer.Ordinal);
        for (var i = 0; i < tableCount; i++)
        {
            var record = records.AsSpan(i * 16, 16);
            var offset = (long)BinaryPrimitives.ReadUInt32BigEndian(record[8..]);
            var size = BinaryPrimitives.ReadUInt32BigEndian(record[12..]);
            if (offset + size > length || size > int.MaxValue)
                return null;
            tables[Encoding.ASCII.GetString(record[..4])] = (offset, (int)size);
        }
        return tables;
    }

    // The tables measuring needs, checked against each other; null when they do not fit together.
    private static (byte[] Head, byte[] Hhea, byte[] Maxp, byte[] Hmtx, uint[] Groups)? ReadMetrics(
        SafeFileHandle file, long length, Dictionary<string, (long Offset, int Length)> tables)
    {
        var head = ReadTable(file, length, tables["head"]);
        var hhea = ReadTable(file, length, tables["hhea"]);
        var maxp = ReadTable(file, length, tables["maxp"]);
        if (head.Length < 54 || hhea.Length < 36 || maxp.Length < 6)
            return null;
        var unitsPerEm = BinaryPrimitives.ReadUInt16BigEndian(head.AsSpan(18));
        var glyphCount = BinaryPrimitives.ReadUInt16BigEndian(maxp.AsSpan(4));
        var numberOfHMetrics = BinaryPrimitives.ReadUInt16BigEndian(hhea.AsSpan(34));
        if (unitsPerEm is < 16 or > 16384 || glyphCount == 0 || numberOfHMetrics == 0)
            return null;
        var hmtx = ReadTable(file, length, tables["hmtx"]);
        if (hmtx.Length < numberOfHMetrics * 4 + (glyphCount - Math.Min(numberOfHMetrics, glyphCount)) * 2)
            return null;
        var groups = ReadFullUnicodeCmap(ReadTable(file, length, tables["cmap"]));
        return groups.Length == 0 ? null : (head, hhea, maxp, hmtx, groups);
    }

    /// <summary>
    /// A font program with the outlines of <paramref name="glyphs"/> (and of the glyphs they are built from) at their
    /// own glyph ids, every other glyph empty, and only the tables a PDF reader uses.
    /// </summary>
    public byte[] Subset(IEnumerable<int> glyphs)
    {
        var used = new SortedSet<int>();
        AddWithComponents(0, used, 0);
        foreach (var glyph in glyphs)
            AddWithComponents(glyph, used, 0);
        if (used.Count == 0)
            throw new InvalidOperationException("Only a font that gave glyphs can be subset.");
        var count = used.Max + 1;

        var glyf = new MemoryStream();
        var loca = new byte[(count + 1) * 4];
        for (var id = 0; id < count; id++)
        {
            BinaryPrimitives.WriteUInt32BigEndian(loca.AsSpan(id * 4), (uint)glyf.Length);
            if (used.Contains(id) && _glyphs.TryGetValue(id, out var data))
            {
                glyf.Write(data);
                while (glyf.Length % 4 != 0)
                    glyf.WriteByte(0);
            }
        }
        BinaryPrimitives.WriteUInt32BigEndian(loca.AsSpan(count * 4), (uint)glyf.Length);

        var head = (byte[])_head.Clone();
        BinaryPrimitives.WriteUInt32BigEndian(head.AsSpan(8), 0);
        BinaryPrimitives.WriteInt16BigEndian(head.AsSpan(50), 1);
        var metrics = Math.Min(_numberOfHMetrics, count);
        var hhea = (byte[])_hhea.Clone();
        BinaryPrimitives.WriteUInt16BigEndian(hhea.AsSpan(34), (ushort)metrics);
        var maxp = (byte[])_maxp.Clone();
        BinaryPrimitives.WriteUInt16BigEndian(maxp.AsSpan(4), (ushort)count);

        // The leading metrics, then the left side bearings of the glyphs after them, laid out as in the font. Only the
        // used glyphs (and the last full metric, whose advance the later glyphs share) keep theirs: the PDF gives the
        // widths, and the zeros of the empty glyphs compress away even when a composite's parts sit near the end.
        var hmtx = new byte[metrics * 4 + (count - metrics) * 2];
        foreach (var glyph in used.Append(metrics - 1))
        {
            var (at, size) = glyph < metrics ? (glyph * 4, 4) : (metrics * 4 + (glyph - metrics) * 2, 2);
            _hmtx.AsSpan(at, size).CopyTo(hmtx.AsSpan(at));
        }

        var tables = new SortedDictionary<string, byte[]>(_extraTables, StringComparer.Ordinal)
        {
            ["glyf"] = glyf.ToArray(),
            ["head"] = head,
            ["hhea"] = hhea,
            ["hmtx"] = hmtx,
            ["loca"] = loca,
            ["maxp"] = maxp
        };
        return WriteFont(tables);
    }

    private void AddWithComponents(int glyph, SortedSet<int> used, int depth)
    {
        if (depth > MaximumCompositeDepth || !LoadGlyph(glyph, 0) || !used.Add(glyph))
            return;
        foreach (var component in Components(_glyphs[glyph]))
            AddWithComponents(component, used, depth + 1);
    }

    // Reads a glyph's outline and those of the glyphs it is composed of, once. A glyph that cannot be read (outside the
    // glyf table, a component out of range or nested too deep, a read error) fails alone: its character falls back.
    private bool LoadGlyph(int glyph, int depth)
    {
        if (_glyphs.ContainsKey(glyph))
            return true;
        if ((uint)glyph >= (uint)GlyphCount || depth > MaximumCompositeDepth)
            return false;
        var start = _loca[glyph];
        var end = _loca[glyph + 1];
        if (end < start || end > _glyf.Length)
            return false;
        try
        {
            var data = Read(_file, _length, _glyf.Offset + start, (int)(end - start));
            _glyphs[glyph] = data;
            foreach (var component in Components(data))
            {
                if (!LoadGlyph(component, depth + 1))
                {
                    _glyphs.Remove(glyph);
                    return false;
                }
            }
            return true;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidDataException)
        {
            _glyphs.Remove(glyph);
            return false;
        }
    }

    // The glyph ids a composite glyph refers to (its components' flags decide how long each record is).
    private static IEnumerable<int> Components(byte[] glyph)
    {
        if (glyph.Length < 10 || BinaryPrimitives.ReadInt16BigEndian(glyph) >= 0)
            yield break;
        var at = 10;
        while (at + 4 <= glyph.Length)
        {
            var flags = BinaryPrimitives.ReadUInt16BigEndian(glyph.AsSpan(at));
            yield return BinaryPrimitives.ReadUInt16BigEndian(glyph.AsSpan(at + 2));
            at += 4 + ((flags & 0x0001) != 0 ? 4 : 2);
            if ((flags & 0x0008) != 0)
                at += 2;
            else if ((flags & 0x0040) != 0)
                at += 4;
            else if ((flags & 0x0080) != 0)
                at += 8;
            if ((flags & 0x0020) == 0)
                break;
        }
    }

    private static uint[] ReadFullUnicodeCmap(byte[] cmap)
    {
        int count = BinaryPrimitives.ReadUInt16BigEndian(cmap.AsSpan(2));
        var best = -1;
        for (var i = 0; i < count; i++)
        {
            var record = cmap.AsSpan(4 + i * 8, 8);
            var platform = BinaryPrimitives.ReadUInt16BigEndian(record);
            var encoding = BinaryPrimitives.ReadUInt16BigEndian(record[2..]);
            var offset = (int)BinaryPrimitives.ReadUInt32BigEndian(record[4..]);
            if (offset < 0 || offset + 16 > cmap.Length || BinaryPrimitives.ReadUInt16BigEndian(cmap.AsSpan(offset)) != 12)
                continue;
            // Windows full Unicode first, then the Unicode platform's full repertoire encodings.
            if (platform == 3 && encoding == 10)
            {
                best = offset;
                break;
            }
            if (platform == 0 && encoding is 4 or 6 && best < 0)
                best = offset;
        }
        if (best < 0)
            return [];
        var groupCount = BinaryPrimitives.ReadUInt32BigEndian(cmap.AsSpan(best + 12));
        if (groupCount > (cmap.Length - best - 16) / 12)
            throw new InvalidDataException("Truncated cmap.");
        var groups = new uint[groupCount * 3];
        for (var i = 0; i < groups.Length; i++)
            groups[i] = BinaryPrimitives.ReadUInt32BigEndian(cmap.AsSpan(best + 16 + i * 4));
        return groups;
    }

    private static string? ReadPostScriptName(byte[] name)
    {
        if (name.Length < 6)
            return null;
        int count = BinaryPrimitives.ReadUInt16BigEndian(name.AsSpan(2));
        int strings = BinaryPrimitives.ReadUInt16BigEndian(name.AsSpan(4));
        for (var i = 0; i < count && 6 + i * 12 + 12 <= name.Length; i++)
        {
            var record = name.AsSpan(6 + i * 12, 12);
            var platform = BinaryPrimitives.ReadUInt16BigEndian(record);
            var nameId = BinaryPrimitives.ReadUInt16BigEndian(record[6..]);
            int size = BinaryPrimitives.ReadUInt16BigEndian(record[8..]);
            var offset = strings + BinaryPrimitives.ReadUInt16BigEndian(record[10..]);
            if (nameId != 6 || platform is not (1 or 3) || offset + size > name.Length)
                continue;
            var text = platform == 3
                ? Encoding.BigEndianUnicode.GetString(name, offset, size)
                : Encoding.ASCII.GetString(name, offset, size);
            var sanitized = SanitizeName(text);
            if (sanitized.Length > 0)
                return sanitized;
        }
        return null;
    }

    // A PDF name without delimiters, '#' or spaces.
    private static string SanitizeName(string name) =>
        new(name.Where(static c => c is > ' ' and < (char)0x7F and not ('(' or ')' or '<' or '>' or '[' or ']' or '{' or '}' or '/' or '%' or '#')).ToArray());

    private static byte[] WriteFont(SortedDictionary<string, byte[]> tables)
    {
        var count = tables.Count;
        var power = 1;
        var log = 0;
        while (power * 2 <= count)
        {
            power *= 2;
            log++;
        }
        var directoryLength = 12 + count * 16;
        var size = directoryLength + tables.Values.Sum(static t => (t.Length + 3) & ~3);
        var font = new byte[size];
        BinaryPrimitives.WriteUInt32BigEndian(font, TrueTypeVersion);
        BinaryPrimitives.WriteUInt16BigEndian(font.AsSpan(4), (ushort)count);
        BinaryPrimitives.WriteUInt16BigEndian(font.AsSpan(6), (ushort)(power * 16));
        BinaryPrimitives.WriteUInt16BigEndian(font.AsSpan(8), (ushort)log);
        BinaryPrimitives.WriteUInt16BigEndian(font.AsSpan(10), (ushort)(count * 16 - power * 16));
        var record = 12;
        var at = directoryLength;
        var headAt = 0;
        foreach (var (tag, data) in tables)
        {
            Encoding.ASCII.GetBytes(tag, font.AsSpan(record));
            BinaryPrimitives.WriteUInt32BigEndian(font.AsSpan(record + 4), Checksum(data));
            BinaryPrimitives.WriteUInt32BigEndian(font.AsSpan(record + 8), (uint)at);
            BinaryPrimitives.WriteUInt32BigEndian(font.AsSpan(record + 12), (uint)data.Length);
            if (tag == "head")
                headAt = at;
            data.CopyTo(font, at);
            at += (data.Length + 3) & ~3;
            record += 16;
        }
        BinaryPrimitives.WriteUInt32BigEndian(font.AsSpan(headAt + 8), unchecked(0xB1B0AFBA - Checksum(font)));
        return font;
    }

    private static uint Checksum(byte[] data)
    {
        var sum = 0u;
        for (var i = 0; i < data.Length; i += 4)
        {
            var word = 0u;
            for (var j = 0; j < 4; j++)
                word = (word << 8) | (i + j < data.Length ? data[i + j] : 0u);
            sum = unchecked(sum + word);
        }
        return sum;
    }

    private static byte[] ReadTable(SafeFileHandle file, long length, (long Offset, int Length) table) =>
        Read(file, length, table.Offset, table.Length);

    private static byte[] Read(SafeFileHandle file, long length, long offset, int count)
    {
        if (count < 0 || offset < 0 || offset + count > length)
            throw new InvalidDataException("Font data outside the file.");
        var buffer = new byte[count];
        var read = 0;
        while (read < count)
        {
            var n = RandomAccess.Read(file, buffer.AsSpan(read), offset + read);
            if (n == 0)
                throw new InvalidDataException("Font file ended early.");
            read += n;
        }
        return buffer;
    }
}

/// <summary>
/// The advance widths of a font's characters and emoji sequences (<see cref="PdfTrueTypeFont.TryReadAdvanceWidths"/>),
/// held in memory and never changed, so one instance can be shared by every thread.
/// </summary>
internal sealed class TrueTypeAdvanceWidths(
    uint[] groups, byte[] hmtx, int numberOfHMetrics, int glyphCount, int unitsPerEm,
    PdfGlyphSubstitution? substitution = null, PdfGlyphPositioning? positioning = null)
{
    /// <summary>The advance of <paramref name="codePoint"/> in em, if the font maps it to a glyph.</summary>
    public bool TryGetAdvance(int codePoint, out double ems)
    {
        var glyph = Map(codePoint);
        if (glyph == 0)
        {
            ems = 0;
            return false;
        }
        ems = PdfTrueTypeFont.ReadAdvance(hmtx, numberOfHMetrics, glyph) / (double)unitsPerEm;
        return true;
    }

    /// <summary>
    /// The advance of a grapheme cluster shaped as the PDF export draws it (<see cref="PdfLayoutTable.Shape"/>): a skin
    /// tone or a ZWJ sequence the font has a ligature for is one glyph, a family its pieces set over each other. False
    /// when the font lacks one of its characters.
    /// </summary>
    public bool TryMeasureCluster(ReadOnlySpan<char> cluster, out double ems)
    {
        ems = 0;
        if (PdfLayoutTable.Shape(cluster, Map, substitution, positioning) is not { } glyphs)
            return false;
        foreach (var glyph in glyphs)
            ems += (PdfTrueTypeFont.ReadAdvance(hmtx, numberOfHMetrics, glyph.Glyph) + glyph.XAdvance) / (double)unitsPerEm;
        return true;
    }

    private int Map(int codePoint)
    {
        var glyph = PdfTrueTypeFont.MapCharacter(groups, codePoint);
        return glyph < glyphCount ? glyph : 0;
    }
}
