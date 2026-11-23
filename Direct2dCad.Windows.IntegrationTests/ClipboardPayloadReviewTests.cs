using System.Buffers.Binary;
using System.Text;
using Direct2dCad.Windows.Interop;

namespace Direct2dCad.Windows.IntegrationTests;

/// <summary>
/// The Avalonia host reads CF_DIB and CF_UNICODETEXT straight from another process's HGLOBAL.
/// The parsers only see the bytes GlobalSize reports, so a lying header must be rejected.
/// </summary>
public sealed class ClipboardPayloadReviewTests
{
    private const long Budget = 64L * 1024 * 1024;

    [Fact]
    public void BottomUpAndTopDownDibsDecodeToTheSameBottomUpPixels()
    {
        var bottomUp = ClipboardPayloads.DecodeDib(Dib(2, 2, 24, [[10, 20, 30, 11, 21, 31], [12, 22, 32, 13, 23, 33]]), Budget);
        var topDown = ClipboardPayloads.DecodeDib(Dib(2, -2, 24, [[12, 22, 32, 13, 23, 33], [10, 20, 30, 11, 21, 31]]), Budget);
        Assert.Equal(2, bottomUp.Width);
        Assert.Equal(2, bottomUp.Height);
        Assert.Equal(new byte[] { 10, 20, 30, 255, 11, 21, 31, 255, 12, 22, 32, 255, 13, 23, 33, 255 }, bottomUp.Pixels);
        Assert.Equal(bottomUp.Pixels, topDown.Pixels);
    }

    [Fact]
    public void HeaderClaimingMorePixelsThanTheBlockHoldsIsRejected()
    {
        // A 40-byte header that claims 8000 x 4000 pixels, as a crafted clipboard owner could.
        var dib = Header(8000, 4000, 32);
        var error = Assert.Throws<InvalidDataException>(() => ClipboardPayloads.DecodeDib(dib, Budget));
        Assert.Contains("truncated", error.Message);
    }

    [Fact]
    public void TruncatedPixelRowsAreRejected()
    {
        var dib = Dib(4, 4, 32, Enumerable.Repeat(new byte[16], 4).ToArray());
        Assert.Throws<InvalidDataException>(() => ClipboardPayloads.DecodeDib(dib.AsSpan(..^1), Budget));
        Assert.Throws<InvalidDataException>(() => ClipboardPayloads.DecodeDib(dib.AsSpan(..20), Budget));
    }

    [Fact]
    public void HeaderSizePastTheBlockAndHugeImagesAreRejected()
    {
        var dib = Header(1, 1, 32, headerSize: 4096);
        Assert.Throws<InvalidDataException>(() => ClipboardPayloads.DecodeDib(dib, Budget));
        var error = Assert.Throws<InvalidDataException>(() => ClipboardPayloads.DecodeDib(Header(30000, 30000, 32), Budget));
        Assert.Contains("budget", error.Message);
        Assert.Throws<InvalidDataException>(() => ClipboardPayloads.DecodeDib(Header(1, int.MinValue, 32), Budget));
    }

    [Fact]
    public void UnicodeTextStopsAtTheTerminatorOrTheEndOfTheBlock()
    {
        Assert.Equal("CAD", ClipboardPayloads.DecodeUnicodeText(Encoding.Unicode.GetBytes("CAD\0garbage")));
        // No terminator: read only what the block holds instead of scanning past it.
        Assert.Equal("open", ClipboardPayloads.DecodeUnicodeText(Encoding.Unicode.GetBytes("open")));
        Assert.Equal("ab", ClipboardPayloads.DecodeUnicodeText([.. Encoding.Unicode.GetBytes("ab"), 0x41]));
        Assert.Equal("", ClipboardPayloads.DecodeUnicodeText([]));
    }

    [Fact]
    public void BusyClipboardIsRetriedBrieflyBeforeGivingUp()
    {
        var attempts = 0;
        var waits = new List<int>();
        Assert.True(ClipboardPayloads.TryOpen(() => ++attempts == 3, waits.Add));
        Assert.Equal(3, attempts);
        Assert.Equal([10, 20], waits);

        attempts = 0;
        waits.Clear();
        Assert.False(ClipboardPayloads.TryOpen(() => { attempts++; return false; }, waits.Add));
        Assert.Equal(5, attempts);
        Assert.True(waits.Sum() < 200);
    }

    private static byte[] Header(int width, int height, short bits, int headerSize = 40)
    {
        var header = new byte[40];
        BinaryPrimitives.WriteInt32LittleEndian(header, headerSize);
        BinaryPrimitives.WriteInt32LittleEndian(header.AsSpan(4), width);
        BinaryPrimitives.WriteInt32LittleEndian(header.AsSpan(8), height);
        BinaryPrimitives.WriteInt16LittleEndian(header.AsSpan(12), 1);
        BinaryPrimitives.WriteInt16LittleEndian(header.AsSpan(14), bits);
        return header;
    }

    // Rows are given in stored order and padded to four bytes.
    private static byte[] Dib(int width, int height, short bits, byte[][] rows)
    {
        var stride = (width * bits + 31) / 32 * 4;
        var dib = new byte[40 + stride * rows.Length];
        Header(width, height, bits).CopyTo(dib, 0);
        for (var y = 0; y < rows.Length; y++) rows[y].CopyTo(dib, 40 + y * stride);
        return dib;
    }
}
