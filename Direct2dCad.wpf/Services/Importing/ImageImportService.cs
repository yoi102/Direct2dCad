using System.IO;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Direct2dCad.ViewModels.Services.Platform;

namespace Direct2dCad.wpf.Services.Importing;

internal sealed class ImageImportService : IImageImportService
{
    public CadImageImportData LoadFromFile(string filePath)
    {
        if (string.IsNullOrWhiteSpace(filePath))
            throw new ArgumentException("File path cannot be empty.", nameof(filePath));

        // Decode lazily from the open stream: the frame size comes from the header, so an
        // oversized image is rejected before its pixels are decoded.
        using var stream = File.OpenRead(filePath);
        var decoder = BitmapDecoder.Create(
            stream,
            BitmapCreateOptions.PreservePixelFormat,
            BitmapCacheOption.None);
        var frame = decoder.Frames.Count > 0
            ? decoder.Frames[0]
            : throw new InvalidDataException("Image file contains no frames.");
        CadImageImportLimits.EnsureWithinBudget(frame.PixelWidth, frame.PixelHeight);
        var oriented = ApplyExifOrientation(frame);

        return CreateImportData(
            oriented,
            ResolveRawImageContentType(filePath),
            Path.GetFileName(filePath));
    }

    private static BitmapSource ApplyExifOrientation(BitmapFrame frame)
    {
        var orientation = ReadExifOrientation(frame);
        if (orientation is < 2 or > 8)
            return frame;

        if (orientation is 5 or 6 or 7 or 8)
            CadImageImportLimits.EnsureWithinBudget(frame.PixelHeight, frame.PixelWidth);

        var transform = orientation switch
        {
            2 => (Transform)new ScaleTransform(-1, 1),
            3 => new RotateTransform(180),
            4 => new ScaleTransform(1, -1),
            5 => CreateGroup(new ScaleTransform(1, -1), new RotateTransform(90)),
            6 => new RotateTransform(90),
            7 => CreateGroup(new ScaleTransform(1, -1), new RotateTransform(270)),
            8 => new RotateTransform(270),
            _ => Transform.Identity
        };
        var transformed = new TransformedBitmap(frame, transform);
        transformed.Freeze();
        return transformed;
    }

    private static TransformGroup CreateGroup(Transform first, Transform second)
    {
        var group = new TransformGroup();
        group.Children.Add(first);
        group.Children.Add(second);
        group.Freeze();
        return group;
    }

    private static ushort ReadExifOrientation(BitmapFrame frame)
    {
        if (frame.Metadata is not BitmapMetadata metadata)
            return 1;

        foreach (var query in new[] { "/app1/ifd/{ushort=274}", "/ifd/{ushort=274}", "/xmp/tiff:Orientation" })
        {
            try
            {
                if (!metadata.ContainsQuery(query))
                    continue;
                var value = metadata.GetQuery(query);
                if (value is ushort u)
                    return u;
                if (value is short s && s > 0)
                    return (ushort)s;
                if (value is int i && i is >= 1 and <= 8)
                    return (ushort)i;
                if (value is string text && ushort.TryParse(text, out var parsed))
                    return parsed;
            }
            catch
            {
                // Some decoders advertise metadata objects that throw on unsupported query paths.
            }
        }

        return 1;
    }

    public CadImageImportData? LoadFromClipboard()
    {
        if (!Clipboard.ContainsImage())
            return null;

        var image = Clipboard.GetImage();
        return image is null
            ? null
            : CreateImportData(image, "image/bgra32", "Clipboard Image");
    }

    public string CreatePngDataUrl(CadImageImportData image)
    {
        ArgumentNullException.ThrowIfNull(image);

        var topDownPixels = FlipRows(image.Pixels, image.Stride, image.PixelHeight);
        var bitmap = BitmapSource.Create(
            image.PixelWidth,
            image.PixelHeight,
            96,
            96,
            PixelFormats.Pbgra32,
            null,
            topDownPixels,
            image.Stride);
        bitmap.Freeze();

        using var stream = new MemoryStream();
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(bitmap));
        encoder.Save(stream);
        return $"data:image/png;base64,{Convert.ToBase64String(stream.ToArray())}";
    }

    private static CadImageImportData CreateImportData(
        BitmapSource source,
        string contentType,
        string sourceName)
    {
        var converted = source.Format == PixelFormats.Pbgra32
            ? source
            : new FormatConvertedBitmap(source, PixelFormats.Pbgra32, null, 0);

        var width = converted.PixelWidth;
        var height = converted.PixelHeight;
        var (stride, byteCount) = CadImageImportLimits.EnsureWithinBudget(width, height);
        var pixels = new byte[byteCount];
        converted.CopyPixels(pixels, stride, 0);

        return new CadImageImportData(
            width,
            height,
            stride,
            FlipRows(pixels, stride, height),
            contentType,
            sourceName);
    }

    private static byte[] FlipRows(byte[] pixels, int stride, int height)
    {
        var flipped = new byte[pixels.Length];
        for (var y = 0; y < height; y++)
        {
            Buffer.BlockCopy(
                pixels,
                y * stride,
                flipped,
                (height - 1 - y) * stride,
                stride);
        }

        return flipped;
    }

    private static string ResolveRawImageContentType(string filePath)
    {
        return Path.GetExtension(filePath).ToLowerInvariant() switch
        {
            ".jpg" or ".jpeg" => "image/bgra32;source=image/jpeg",
            ".bmp" => "image/bgra32;source=image/bmp",
            ".gif" => "image/bgra32;source=image/gif",
            ".tif" or ".tiff" => "image/bgra32;source=image/tiff",
            ".webp" => "image/bgra32;source=image/webp",
            _ => "image/bgra32;source=image/png"
        };
    }
}
