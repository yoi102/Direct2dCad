using System.Buffers.Binary;
using Direct2dCad.Db.Cad;

namespace Direct2dCad.IO.Pdf;

/// <summary>A layer of a colour glyph: the glyph drawn and its colour; null for the colour of the text.</summary>
internal readonly record struct PdfColorLayer(int Glyph, CadColor? Color);

/// <summary>
/// The colour glyphs of an OpenType COLR table, version 0 records only: a base glyph drawn as layer glyphs stacked at
/// its position, each in a colour of the CPAL table's first palette or in the text's colour (palette index 0xFFFF). The
/// paint graphs of version 1 are not read, so a glyph only they describe is drawn as its black-and-white outline.
/// </summary>
internal sealed class PdfColorGlyphs
{
    private const int ForegroundIndex = 0xFFFF;

    // Glyph, first layer and layer count of each base glyph (6 bytes, ordered by glyph); glyph and palette index of each
    // layer (4 bytes).
    private readonly byte[] _bases;
    private readonly byte[] _layers;
    private readonly CadColor[] _palette;

    private PdfColorGlyphs(byte[] bases, byte[] layers, CadColor[] palette)
    {
        _bases = bases;
        _layers = layers;
        _palette = palette;
    }

    /// <summary>
    /// Reads the version 0 records of a COLR table and the first palette of a CPAL table through readers that give
    /// <c>count</c> bytes at an offset in the table (throwing <see cref="InvalidDataException"/> outside it); null when
    /// there are none or they do not fit together.
    /// </summary>
    public static PdfColorGlyphs? TryRead(Func<long, int, byte[]> colr, Func<long, int, byte[]> cpal)
    {
        try
        {
            var header = colr(0, 14);
            int baseCount = BinaryPrimitives.ReadUInt16BigEndian(header.AsSpan(2));
            long basesAt = BinaryPrimitives.ReadUInt32BigEndian(header.AsSpan(4));
            long layersAt = BinaryPrimitives.ReadUInt32BigEndian(header.AsSpan(8));
            int layerCount = BinaryPrimitives.ReadUInt16BigEndian(header.AsSpan(12));
            var paletteHeader = cpal(0, 14);
            int entries = BinaryPrimitives.ReadUInt16BigEndian(paletteHeader.AsSpan(2));
            int palettes = BinaryPrimitives.ReadUInt16BigEndian(paletteHeader.AsSpan(4));
            int records = BinaryPrimitives.ReadUInt16BigEndian(paletteHeader.AsSpan(6));
            long colorsAt = BinaryPrimitives.ReadUInt32BigEndian(paletteHeader.AsSpan(8));
            int first = BinaryPrimitives.ReadUInt16BigEndian(paletteHeader.AsSpan(12));
            if (baseCount == 0 || layerCount == 0 || palettes == 0 || entries == 0 || first + entries > records)
                return null;
            var colors = cpal(colorsAt + first * 4L, entries * 4);
            var palette = new CadColor[entries];
            for (var i = 0; i < entries; i++)
                palette[i] = CadColor.FromArgb(colors[i * 4 + 3], colors[i * 4 + 2], colors[i * 4 + 1], colors[i * 4]);
            return new PdfColorGlyphs(colr(basesAt, baseCount * 6), colr(layersAt, layerCount * 4), palette);
        }
        catch (InvalidDataException)
        {
            return null;
        }
    }

    /// <summary>
    /// The layers of <paramref name="glyph"/>, bottom first; null when it has none, or one names a colour the palette
    /// does not have.
    /// </summary>
    public PdfColorLayer[]? GetLayers(int glyph)
    {
        int low = 0, high = _bases.Length / 6 - 1;
        while (low <= high)
        {
            var mid = (low + high) >>> 1;
            var record = _bases.AsSpan(mid * 6, 6);
            var id = BinaryPrimitives.ReadUInt16BigEndian(record);
            if (glyph < id)
            {
                high = mid - 1;
            }
            else if (glyph > id)
            {
                low = mid + 1;
            }
            else
            {
                int firstLayer = BinaryPrimitives.ReadUInt16BigEndian(record[2..]);
                int count = BinaryPrimitives.ReadUInt16BigEndian(record[4..]);
                if (count == 0 || (firstLayer + count) * 4 > _layers.Length)
                    return null;
                var layers = new PdfColorLayer[count];
                for (var i = 0; i < count; i++)
                {
                    var layer = _layers.AsSpan((firstLayer + i) * 4, 4);
                    int index = BinaryPrimitives.ReadUInt16BigEndian(layer[2..]);
                    if (index != ForegroundIndex && index >= _palette.Length)
                        return null;
                    layers[i] = new PdfColorLayer(BinaryPrimitives.ReadUInt16BigEndian(layer),
                        index == ForegroundIndex ? null : _palette[index]);
                }
                return layers;
            }
        }
        return null;
    }
}
