using System.Buffers.Binary;
using System.Text;

namespace Direct2dCad.IO.Pdf;

/// <summary>
/// A TrueType font file read only as far as drawing characters beyond the Basic Multilingual Plane from it in a PDF
/// needs: its full-Unicode cmap (format 12), the outlines and advance widths of the glyphs used, and a subset of them
/// to embed. Tables are read from the file when needed, so a 20 MB CJK font is not loaded to look up one character.
/// </summary>
internal sealed class PdfTrueTypeFont
{
    private const uint TrueTypeVersion = 0x00010000;
    private const int MaximumCompositeDepth = 16;

    private readonly string _path;
    private readonly Dictionary<string, (long Offset, int Length)> _tables;
    // Start code, end code and start glyph of each format 12 group, ordered by start code.
    private readonly uint[] _groups;
    private readonly int _numberOfHMetrics;
    private readonly bool _longLoca;
    private readonly byte[] _head;
    private readonly byte[] _hhea;
    private readonly Dictionary<int, byte[]> _glyphs = [];
    // Read with the first glyph, so that writing the subset needs the file no more.
    private readonly Dictionary<string, byte[]> _extraTables = new(StringComparer.Ordinal);
    private uint[]? _loca;
    private byte[]? _hmtx;
    private byte[]? _maxp;
    private bool _unreadable;

    private PdfTrueTypeFont(string path, Dictionary<string, (long, int)> tables, uint[] groups, byte[] head, byte[] hhea, int glyphCount, string postScriptName)
    {
        _path = path;
        _tables = tables;
        _groups = groups;
        _head = head;
        _hhea = hhea;
        GlyphCount = glyphCount;
        PostScriptName = postScriptName;
        UnitsPerEm = BinaryPrimitives.ReadUInt16BigEndian(head.AsSpan(18));
        _longLoca = BinaryPrimitives.ReadInt16BigEndian(head.AsSpan(50)) != 0;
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

    /// <summary>Opens the first font of a .ttf or .ttc file; null when it is missing, unreadable or not TrueType.</summary>
    public static PdfTrueTypeFont? TryOpen(string path)
    {
        try
        {
            using var file = File.OpenHandle(path);
            var length = RandomAccess.GetLength(file);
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
            if (!new[] { "head", "hhea", "maxp", "hmtx", "loca", "glyf", "cmap" }.All(tables.ContainsKey))
                return null;

            var head = ReadTable(file, length, tables["head"]);
            var hhea = ReadTable(file, length, tables["hhea"]);
            var maxp = ReadTable(file, length, tables["maxp"]);
            if (head.Length < 54 || hhea.Length < 36 || maxp.Length < 6)
                return null;
            var unitsPerEm = BinaryPrimitives.ReadUInt16BigEndian(head.AsSpan(18));
            var glyphCount = BinaryPrimitives.ReadUInt16BigEndian(maxp.AsSpan(4));
            if (unitsPerEm is < 16 or > 16384 || glyphCount == 0 || BinaryPrimitives.ReadUInt16BigEndian(hhea.AsSpan(34)) == 0)
                return null;
            var groups = ReadFullUnicodeCmap(ReadTable(file, length, tables["cmap"]));
            if (groups.Length == 0)
                return null;
            var name = tables.TryGetValue("name", out var nameTable) ? ReadPostScriptName(ReadTable(file, length, nameTable)) : null;
            return new PdfTrueTypeFont(path, tables, groups, head, hhea, glyphCount,
                name ?? SanitizeName(Path.GetFileNameWithoutExtension(path)));
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidDataException or ArgumentException or NotSupportedException)
        {
            return null;
        }
    }

    /// <summary>The glyph drawing <paramref name="codePoint"/>, if the font maps it to one that has an outline.</summary>
    public bool TryGetGlyph(int codePoint, out int glyph)
    {
        glyph = 0;
        int low = 0, high = _groups.Length / 3 - 1;
        while (low <= high)
        {
            var mid = (low + high) >>> 1;
            if ((uint)codePoint < _groups[mid * 3])
                high = mid - 1;
            else if ((uint)codePoint > _groups[mid * 3 + 1])
                low = mid + 1;
            else
            {
                var id = _groups[mid * 3 + 2] + ((uint)codePoint - _groups[mid * 3]);
                if (id == 0 || id >= GlyphCount || !LoadGlyph((int)id, 0) || _glyphs[(int)id].Length == 0)
                    return false;
                glyph = (int)id;
                return true;
            }
        }
        return false;
    }

    /// <summary>Advance width of a glyph TryGetGlyph returned, in font units.</summary>
    public int Advance(int glyph)
    {
        var metric = Math.Min(glyph, _numberOfHMetrics - 1);
        return BinaryPrimitives.ReadUInt16BigEndian(_hmtx!.AsSpan(metric * 4));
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
        if (_hmtx is null || _maxp is null || used.Count == 0)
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

    // Reads a glyph's outline and those of the glyphs it is composed of, once.
    private bool LoadGlyph(int glyph, int depth)
    {
        if (_glyphs.ContainsKey(glyph))
            return true;
        if (_unreadable || glyph >= GlyphCount || depth > MaximumCompositeDepth)
            return false;
        try
        {
            using var file = File.OpenHandle(_path);
            var length = RandomAccess.GetLength(file);
            if (_loca is null)
            {
                var table = ReadTable(file, length, _tables["loca"]);
                var loca = new uint[GlyphCount + 1];
                for (var i = 0; i <= GlyphCount; i++)
                {
                    loca[i] = _longLoca
                        ? BinaryPrimitives.ReadUInt32BigEndian(table.AsSpan(i * 4))
                        : BinaryPrimitives.ReadUInt16BigEndian(table.AsSpan(i * 2)) * 2u;
                }
                var hmtx = ReadTable(file, length, _tables["hmtx"]);
                if (hmtx.Length < _numberOfHMetrics * 4 + (GlyphCount - Math.Min(_numberOfHMetrics, GlyphCount)) * 2)
                    throw new InvalidDataException("Truncated hmtx table.");
                // Hinting programs and the OS/2 metrics some readers look for go into the subset as they are.
                foreach (var tag in new[] { "cvt ", "fpgm", "prep", "OS/2" })
                {
                    if (_tables.TryGetValue(tag, out var extra))
                        _extraTables[tag] = ReadTable(file, length, extra);
                }
                (_loca, _hmtx, _maxp) = (loca, hmtx, ReadTable(file, length, _tables["maxp"]));
            }
            var (glyfOffset, glyfLength) = _tables["glyf"];
            var start = _loca[glyph];
            var end = _loca[glyph + 1];
            if (end < start || end > glyfLength)
                throw new InvalidDataException("Glyph outside the glyf table.");
            var data = Read(file, length, glyfOffset + start, (int)(end - start));
            _glyphs[glyph] = data;
            foreach (var component in Components(data))
            {
                if (!LoadGlyph(component, depth + 1))
                    throw new InvalidDataException("Missing component glyph.");
            }
            return true;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidDataException or ArgumentException)
        {
            _glyphs.Remove(glyph);
            _unreadable = true;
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

    private static byte[] ReadTable(Microsoft.Win32.SafeHandles.SafeFileHandle file, long length, (long Offset, int Length) table) =>
        Read(file, length, table.Offset, table.Length);

    private static byte[] Read(Microsoft.Win32.SafeHandles.SafeFileHandle file, long length, long offset, int count)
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
