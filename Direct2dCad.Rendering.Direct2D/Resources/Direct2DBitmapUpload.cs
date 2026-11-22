using System.Runtime.InteropServices;
using Vortice.DCommon;
using Vortice.Direct2D1;
using Vortice.Mathematics;
using DXGIFormat = Vortice.DXGI.Format;

namespace Direct2dCad.Rendering.Direct2D.Resources;

/// <summary>
/// Uploads premultiplied BGRA pixels as a 96-DPI bitmap. Images larger than the device's maximum bitmap size
/// (16384 pixels a side on most hardware) are reduced to fit first: Direct2D refuses to create them, which
/// used to fail the whole frame. Callers size their drawing from the bitmap, not from the source pixels.
/// </summary>
internal static class Direct2DBitmapUpload
{
    public static ID2D1Bitmap Create(
        ID2D1DeviceContext context,
        ReadOnlyMemory<byte> pixels,
        int pixelWidth,
        int pixelHeight,
        int stride)
    {
        var maximum = (int)Math.Min(context.MaximumBitmapSize, int.MaxValue);
        if (pixelWidth <= maximum && pixelHeight <= maximum)
            return Upload(context, pixels, pixelWidth, pixelHeight, stride);

        var scale = (double)maximum / Math.Max(pixelWidth, pixelHeight);
        var width = Math.Clamp((int)Math.Floor(pixelWidth * scale), 1, maximum);
        var height = Math.Clamp((int)Math.Floor(pixelHeight * scale), 1, maximum);
        var reduced = Downsample(pixels.Span, pixelWidth, pixelHeight, stride, width, height);
        return Upload(context, reduced, width, height, width * 4);
    }

    /// <summary>
    /// Box filter: each target pixel is the average of the source pixels it covers, which is exact for
    /// premultiplied colour. The target must not be larger than the source in either direction.
    /// </summary>
    internal static byte[] Downsample(
        ReadOnlySpan<byte> source,
        int sourceWidth,
        int sourceHeight,
        int stride,
        int width,
        int height)
    {
        var result = new byte[checked(width * height * 4)];
        var sums = new long[width * 4];
        var columnStarts = new int[width + 1];
        for (var x = 0; x <= width; x++)
            columnStarts[x] = (int)((long)x * sourceWidth / width);

        for (var y = 0; y < height; y++)
        {
            var firstRow = (int)((long)y * sourceHeight / height);
            var endRow = (int)((long)(y + 1) * sourceHeight / height);
            Array.Clear(sums);
            for (var row = firstRow; row < endRow; row++)
            {
                var line = source.Slice(checked(row * stride), sourceWidth * 4);
                for (var x = 0; x < width; x++)
                {
                    var sum = x * 4;
                    for (var column = columnStarts[x]; column < columnStarts[x + 1]; column++)
                    {
                        var pixel = column * 4;
                        sums[sum] += line[pixel];
                        sums[sum + 1] += line[pixel + 1];
                        sums[sum + 2] += line[pixel + 2];
                        sums[sum + 3] += line[pixel + 3];
                    }
                }
            }

            var target = y * width * 4;
            for (var x = 0; x < width; x++)
            {
                var count = (long)(endRow - firstRow) * (columnStarts[x + 1] - columnStarts[x]);
                for (var channel = 0; channel < 4; channel++)
                    result[target + x * 4 + channel] = (byte)((sums[x * 4 + channel] + count / 2) / count);
            }
        }

        return result;
    }

    private static ID2D1Bitmap Upload(
        ID2D1DeviceContext context,
        ReadOnlyMemory<byte> pixels,
        int pixelWidth,
        int pixelHeight,
        int stride)
    {
        if (!MemoryMarshal.TryGetArray(pixels, out var segment) || segment.Array is null)
            throw new InvalidOperationException("Image pixel memory must be array-backed.");

        var handle = GCHandle.Alloc(segment.Array, GCHandleType.Pinned);
        try
        {
            return context.CreateBitmap(
                new SizeI(pixelWidth, pixelHeight),
                IntPtr.Add(handle.AddrOfPinnedObject(), segment.Offset),
                (uint)stride,
                new BitmapProperties1
                {
                    PixelFormat = new PixelFormat(DXGIFormat.B8G8R8A8_UNorm, AlphaMode.Premultiplied),
                    DpiX = 96.0f,
                    DpiY = 96.0f,
                    BitmapOptions = BitmapOptions.None
                });
        }
        finally
        {
            handle.Free();
        }
    }
}
