using System.Buffers.Binary;
using System.IO.Compression;
using Direct2dCad.IO.Export;

namespace Direct2dCad.IO.Imaging;

/// <summary>
/// Zero-dependency, NativeAOT-safe PNG encoder for 32-bit BGRA/PBGRA offscreen frames.
/// </summary>
public static class CadPngWriter
{
    private static readonly byte[] Signature = [0x89, (byte)'P', (byte)'N', (byte)'G', 0x0D, 0x0A, 0x1A, 0x0A];
    private static readonly uint[] CrcTable = BuildCrcTable();

    public static byte[] EncodeBgra32(
        ReadOnlySpan<byte> bgraPixels,
        int width,
        int height,
        int stride,
        bool premultipliedAlpha = true,
        bool bottomUp = false)
    {
        using var stream = new MemoryStream((int)Math.Clamp((long)width * height, 1024, 64L * 1024 * 1024));
        WriteBgra32(stream, bgraPixels, width, height, stride, premultipliedAlpha, bottomUp);
        return stream.ToArray();
    }

    public static void WriteBgra32(
        Stream output,
        ReadOnlySpan<byte> bgraPixels,
        int width,
        int height,
        int stride,
        bool premultipliedAlpha = true,
        bool bottomUp = false)
    {
        ArgumentNullException.ThrowIfNull(output);
        if (width <= 0)
            throw new ArgumentOutOfRangeException(nameof(width));
        if (height <= 0)
            throw new ArgumentOutOfRangeException(nameof(height));
        var rowBytes = checked(width * 4);
        if (stride < rowBytes)
            throw new ArgumentOutOfRangeException(nameof(stride));
        if (bgraPixels.Length < checked((height - 1) * stride + rowBytes))
            throw new ArgumentException("Pixel buffer is smaller than the declared image dimensions.", nameof(bgraPixels));

        output.Write(Signature);

        // IHDR: 8-bit truecolor with alpha (color type 6)
        Span<byte> ihdr = stackalloc byte[13];
        BinaryPrimitives.WriteInt32BigEndian(ihdr[0..4], width);
        BinaryPrimitives.WriteInt32BigEndian(ihdr[4..8], height);
        ihdr[8] = 8;  // bit depth
        ihdr[9] = 6;  // RGBA
        ihdr[10] = 0; // deflate
        ihdr[11] = 0; // adaptive filter
        ihdr[12] = 0; // non-interlaced
        WriteChunk(output, "IHDR"u8, ihdr);

        // IDAT: zlib-compressed scanlines with Sub filter (1)
        byte[] compressed;
        using (var idatBuffer = new MemoryStream((int)Math.Clamp((long)rowBytes * height / 4, 1024, 64L * 1024 * 1024)))
        {
            using (var zlib = new ZLibStream(idatBuffer, CompressionLevel.Fastest, leaveOpen: true))
            {
                var rgbaRow = new byte[rowBytes];
                var filtered = new byte[rowBytes + 1];
                filtered[0] = 1; // PNG Sub filter

                for (var y = 0; y < height; y++)
                {
                    // Bottom-up rows (CadImage pixels) are written top row first, as PNG stores them.
                    var srcRow = bgraPixels.Slice((bottomUp ? height - 1 - y : y) * stride, rowBytes);
                    for (var x = 0; x < rowBytes; x += 4)
                    {
                        var b = srcRow[x];
                        var g = srcRow[x + 1];
                        var r = srcRow[x + 2];
                        var a = srcRow[x + 3];
                        if (premultipliedAlpha && a is > 0 and < 255)
                        {
                            r = (byte)Math.Min(255, (r * 255 + (a >> 1)) / a);
                            g = (byte)Math.Min(255, (g * 255 + (a >> 1)) / a);
                            b = (byte)Math.Min(255, (b * 255 + (a >> 1)) / a);
                        }
                        rgbaRow[x] = r;
                        rgbaRow[x + 1] = g;
                        rgbaRow[x + 2] = b;
                        rgbaRow[x + 3] = a;
                    }

                    // Sub filter: pixel[i] - pixel[i - 4]
                    for (var i = 0; i < 4; i++)
                        filtered[i + 1] = rgbaRow[i];
                    for (var i = 4; i < rowBytes; i++)
                        filtered[i + 1] = unchecked((byte)(rgbaRow[i] - rgbaRow[i - 4]));

                    zlib.Write(filtered, 0, filtered.Length);
                }
            }
            compressed = idatBuffer.ToArray();
        }
        WriteChunk(output, "IDAT"u8, compressed);
        WriteChunk(output, "IEND"u8, []);
    }

    public static Task WriteFileAtomicallyAsync(
        string destinationPath,
        byte[] pngBytes,
        CadFileRevision? expectedDestination = null,
        CancellationToken token = default)
    {
        ArgumentNullException.ThrowIfNull(pngBytes);
        return CadExportGeometryHelper.WriteAtomicallyAsync(
            destinationPath,
            stream => stream.Write(pngBytes, 0, pngBytes.Length),
            expectedDestination,
            token);
    }

    private static void WriteChunk(Stream output, ReadOnlySpan<byte> chunkType, ReadOnlySpan<byte> data)
    {
        Span<byte> lenBytes = stackalloc byte[4];
        BinaryPrimitives.WriteInt32BigEndian(lenBytes, data.Length);
        output.Write(lenBytes);
        output.Write(chunkType);
        if (!data.IsEmpty)
            output.Write(data);

        var crc = UpdateCrc(0xFFFFFFFFu, chunkType);
        crc = UpdateCrc(crc, data) ^ 0xFFFFFFFFu;
        Span<byte> crcBytes = stackalloc byte[4];
        BinaryPrimitives.WriteUInt32BigEndian(crcBytes, crc);
        output.Write(crcBytes);
    }

    private static uint[] BuildCrcTable()
    {
        var table = new uint[256];
        for (uint n = 0; n < 256; n++)
        {
            var c = n;
            for (var k = 0; k < 8; k++)
                c = (c & 1) != 0 ? 0xEDB88320u ^ (c >> 1) : c >> 1;
            table[n] = c;
        }
        return table;
    }

    private static uint UpdateCrc(uint crc, ReadOnlySpan<byte> bytes)
    {
        foreach (var b in bytes)
            crc = CrcTable[(crc ^ b) & 0xFF] ^ (crc >> 8);
        return crc;
    }
}
