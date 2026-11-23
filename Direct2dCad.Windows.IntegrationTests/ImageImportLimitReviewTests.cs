using System.Buffers.Binary;
using System.IO.Compression;
using System.Text;
using Direct2dCad.wpf.Services.Importing;

namespace Direct2dCad.Windows.IntegrationTests;

/// <summary>
/// A small PNG can declare a huge size. The WPF import (UI paste/insert and MCP import_image)
/// must reject it from the header, before decoding, with the shared 64M-pixel budget.
/// </summary>
public sealed class ImageImportLimitReviewTests
{
    [Fact]
    [Trait("Category", "WindowsIntegration")]
    public void OversizedPngIsRejectedFromItsHeaderBeforeDecoding()
    {
        var path = WritePng(9000, 8000, includePixels: false);
        try
        {
            var before = GC.GetAllocatedBytesForCurrentThread();
            var error = Assert.Throws<InvalidDataException>(() => new ImageImportService().LoadFromFile(path));
            Assert.Contains("too large", error.Message);
            Assert.True(GC.GetAllocatedBytesForCurrentThread() - before < 16 * 1024 * 1024);
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    [Trait("Category", "WindowsIntegration")]
    public void ImageWithinTheBudgetStillImports()
    {
        var path = WritePng(3, 2, includePixels: true);
        try
        {
            var image = new ImageImportService().LoadFromFile(path);
            Assert.Equal(3, image.PixelWidth);
            Assert.Equal(2, image.PixelHeight);
            Assert.Equal(12, image.Stride);
            Assert.Equal(24, image.Pixels.Length);
            Assert.All(Enumerable.Range(0, 6), pixel => Assert.Equal(255, image.Pixels[pixel * 4 + 3]));
        }
        finally
        {
            File.Delete(path);
        }
    }

    private static string WritePng(int width, int height, bool includePixels)
    {
        var path = Path.Combine(Path.GetTempPath(), $"Direct2dCad-import-{Guid.NewGuid():N}.png");
        using var file = File.Create(path);
        file.Write([0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A]);
        var header = new byte[13];
        BinaryPrimitives.WriteInt32BigEndian(header, width);
        BinaryPrimitives.WriteInt32BigEndian(header.AsSpan(4), height);
        header[8] = 8; // bit depth
        header[9] = 6; // RGBA
        WriteChunk(file, "IHDR", header);
        using var pixels = new MemoryStream();
        if (includePixels)
        {
            using var zlib = new ZLibStream(pixels, CompressionLevel.Optimal, leaveOpen: true);
            for (var y = 0; y < height; y++)
            {
                zlib.WriteByte(0); // no filter
                for (var x = 0; x < width; x++) zlib.Write([200, 100, 50, 255]);
            }
        }
        else
        {
            pixels.Write([0x78, 0x9C]); // a zlib header and nothing else: the declared size is all there is
        }
        WriteChunk(file, "IDAT", pixels.ToArray());
        WriteChunk(file, "IEND", []);
        return path;
    }

    private static void WriteChunk(Stream stream, string type, byte[] data)
    {
        Span<byte> length = stackalloc byte[4];
        BinaryPrimitives.WriteInt32BigEndian(length, data.Length);
        stream.Write(length);
        var typeAndData = Encoding.ASCII.GetBytes(type).Concat(data).ToArray();
        stream.Write(typeAndData);
        BinaryPrimitives.WriteUInt32BigEndian(length, Crc32(typeAndData));
        stream.Write(length);
    }

    private static uint Crc32(byte[] data)
    {
        var crc = 0xFFFFFFFFu;
        foreach (var value in data)
        {
            crc ^= value;
            for (var bit = 0; bit < 8; bit++) crc = (crc & 1) != 0 ? (crc >> 1) ^ 0xEDB88320u : crc >> 1;
        }
        return ~crc;
    }
}
