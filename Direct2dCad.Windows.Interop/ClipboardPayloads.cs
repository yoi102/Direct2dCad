using System.Buffers.Binary;
using System.Runtime.InteropServices;

namespace Direct2dCad.Windows.Interop;

/// <summary>Bottom-up, opaque BGRA pixels decoded from a CF_DIB clipboard bitmap.</summary>
public sealed record ClipboardBitmap(int Width, int Height, byte[] Pixels);

/// <summary>
/// Parses clipboard memory locked from an HGLOBAL. Every size field is untrusted data from another
/// process, so each one is checked against the bytes GlobalSize actually reports before it is read.
/// </summary>
public static class ClipboardPayloads
{
    private const int BitmapInfoHeaderSize = 40;
    private const int MaximumOpenAttempts = 5;

    public static ClipboardBitmap DecodeDib(ReadOnlySpan<byte> dib, long maximumPixels)
    {
        if (dib.Length < BitmapInfoHeaderSize) throw new InvalidDataException("Clipboard bitmap header is truncated.");
        var headerSize = BinaryPrimitives.ReadInt32LittleEndian(dib); var width = BinaryPrimitives.ReadInt32LittleEndian(dib[4..]);
        var signedHeight = BinaryPrimitives.ReadInt32LittleEndian(dib[8..]); var bits = BinaryPrimitives.ReadInt16LittleEndian(dib[14..]);
        var compression = BinaryPrimitives.ReadInt32LittleEndian(dib[16..]); var colors = BinaryPrimitives.ReadInt32LittleEndian(dib[32..]);
        if (headerSize < BitmapInfoHeaderSize || headerSize > dib.Length) throw new InvalidDataException("Clipboard bitmap header is truncated.");
        if (width <= 0 || signedHeight is 0 or int.MinValue || bits is not (24 or 32) || compression != 0 || colors < 0)
            throw new InvalidDataException("Unsupported clipboard bitmap format.");
        var height = Math.Abs(signedHeight);
        if ((long)width * height > maximumPixels) throw new InvalidDataException($"Clipboard image exceeds the {maximumPixels:N0}-pixel budget.");
        // A 24/32-bit DIB may still carry an optional color table between the header and the bits.
        var sourceStride = ((long)width * bits + 31) / 32 * 4; var offset = headerSize + (long)colors * 4;
        if (offset + sourceStride * height > dib.Length) throw new InvalidDataException("Clipboard bitmap pixels are truncated.");
        var source = dib.Slice((int)offset, checked((int)(sourceStride * height))); var stride = (int)sourceStride; var bytesPerPixel = bits / 8;
        var pixels = new byte[checked(width * height * 4)];
        for (var y = 0; y < height; y++)
        {
            var row = source.Slice((signedHeight < 0 ? height - 1 - y : y) * stride, width * bytesPerPixel);
            for (var x = 0; x < width; x++)
            {
                var s = x * bytesPerPixel;
                var d = (y * width + x) * 4;
                pixels[d] = row[s];
                pixels[d + 1] = row[s + 1];
                pixels[d + 2] = row[s + 2];
                pixels[d + 3] = 255;
            }
        }
        return new(width, height, pixels);
    }

    /// <summary>Reads CF_UNICODETEXT up to its terminator, or to the end of the block when the terminator is missing.</summary>
    public static string DecodeUnicodeText(ReadOnlySpan<byte> memory)
    {
        var chars = MemoryMarshal.Cast<byte, char>(memory[..(memory.Length & ~1)]);
        var end = chars.IndexOf('\0');
        return new string(end < 0 ? chars : chars[..end]);
    }

    /// <summary>OpenClipboard fails while another process holds the clipboard; retry briefly before giving up.</summary>
    public static bool TryOpen(Func<bool> open, Action<int>? wait = null)
    {
        ArgumentNullException.ThrowIfNull(open);
        for (var attempt = 1; ; attempt++)
        {
            if (open()) return true;
            if (attempt == MaximumOpenAttempts) return false;
            (wait ?? Thread.Sleep)(attempt * 10);
        }
    }
}
