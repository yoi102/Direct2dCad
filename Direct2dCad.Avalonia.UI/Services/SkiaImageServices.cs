using System.Runtime.InteropServices;
using Direct2dCad.AI.Contracts;
using Direct2dCad.Application.Platform;
using Direct2dCad.Application.Tools;
using Direct2dCad.IO.Imaging;
using Direct2dCad.Rendering.Skia;
using Direct2dCad.ViewModels.Services.Platform;
using SkiaSharp;

namespace Direct2dCad.Avalonia.Services;

/// <summary>Pure cross-platform SkiaSharp image import (desktop + browser WASM).</summary>
public class SkiaImageImportService : IImageImportService
{
    public CadImageImportData LoadFromFile(string path)
    {
        using var codec = SKCodec.Create(path) ?? throw new InvalidDataException("Unsupported or damaged image.");
        var origin = codec.EncodedOrigin;
        var swapsAxes = origin is SKEncodedOrigin.LeftTop or SKEncodedOrigin.RightTop or
            SKEncodedOrigin.RightBottom or SKEncodedOrigin.LeftBottom;
        CadImageImportLimits.EnsureWithinBudget(codec.Info.Width, codec.Info.Height);
        var orientedWidth = swapsAxes ? codec.Info.Height : codec.Info.Width;
        var orientedHeight = swapsAxes ? codec.Info.Width : codec.Info.Height;
        var (stride, byteCount) = CadImageImportLimits.EnsureWithinBudget(orientedWidth, orientedHeight);
        using var decoded = SKBitmap.Decode(codec) ?? throw new InvalidDataException("Unsupported or damaged image.");
        using var bitmap = new SKBitmap(new SKImageInfo(orientedWidth, orientedHeight, SKColorType.Bgra8888, SKAlphaType.Premul));
        using (var canvas = new SKCanvas(bitmap))
        {
            ApplyExifOrientation(canvas, origin, decoded.Width, decoded.Height);
            canvas.DrawBitmap(decoded, 0, 0);
        }
        if (bitmap.Width != orientedWidth || bitmap.Height != orientedHeight || bitmap.RowBytes != stride)
            throw new InvalidDataException("Unsupported or damaged image.");
        var pixels = new byte[byteCount];
        Marshal.Copy(bitmap.GetPixels(), pixels, 0, pixels.Length);
        return new(bitmap.Width, bitmap.Height, stride, Flip(pixels, stride, bitmap.Height), "image/bgra32", Path.GetFileName(path));
    }

    public virtual CadImageImportData? LoadFromClipboard() => null;

    public string CreatePngDataUrl(CadImageImportData image) =>
        "data:image/png;base64,"
            + Convert.ToBase64String(Png(Flip(image.Pixels, image.Stride, image.PixelHeight), image.PixelWidth, image.PixelHeight, image.Stride));

    internal static byte[] Flip(byte[] pixels, int stride, int height)
    {
        var result = new byte[pixels.Length];
        for (var y = 0; y < height; y++)
            Buffer.BlockCopy(pixels, y * stride, result, (height - y - 1) * stride, stride);
        return result;
    }

    internal static byte[] Png(byte[] pixels, int width, int height, int stride)
    {
        using var bitmap = new SKBitmap(new SKImageInfo(width, height, SKColorType.Bgra8888, SKAlphaType.Premul));
        for (var y = 0; y < height; y++)
            Marshal.Copy(pixels, y * stride, bitmap.GetPixels() + y * bitmap.RowBytes, width * 4);
        using var image = SKImage.FromBitmap(bitmap);
        using var encoded = image.Encode(SKEncodedImageFormat.Png, 100);
        return encoded.ToArray();
    }

    private static void ApplyExifOrientation(SKCanvas canvas, SKEncodedOrigin origin, int sourceWidth, int sourceHeight)
    {
        switch (origin)
        {
            case SKEncodedOrigin.TopRight:
                canvas.Translate(sourceWidth, 0);
                canvas.Scale(-1, 1);
                break;
            case SKEncodedOrigin.BottomRight:
                canvas.Translate(sourceWidth, sourceHeight);
                canvas.RotateDegrees(180);
                break;
            case SKEncodedOrigin.BottomLeft:
                canvas.Translate(0, sourceHeight);
                canvas.Scale(1, -1);
                break;
            case SKEncodedOrigin.LeftTop:
                canvas.Translate(sourceHeight, 0);
                canvas.RotateDegrees(90);
                canvas.Scale(1, -1);
                canvas.Translate(0, -sourceHeight);
                break;
            case SKEncodedOrigin.RightTop:
                canvas.Translate(sourceHeight, 0);
                canvas.RotateDegrees(90);
                break;
            case SKEncodedOrigin.RightBottom:
                canvas.Translate(0, sourceWidth);
                canvas.RotateDegrees(270);
                canvas.Scale(1, -1);
                canvas.Translate(0, -sourceHeight);
                break;
            case SKEncodedOrigin.LeftBottom:
                canvas.Translate(0, sourceWidth);
                canvas.RotateDegrees(270);
                break;
        }
    }
}

/// <summary>Pure cross-platform SkiaSharp view capture and high-res PNG export.</summary>
public sealed class SkiaViewCaptureService : ICadViewCaptureService
{
    public Task<CadToolImage> CaptureAsync(CadViewCaptureRequest request, CancellationToken token)
    {
        if (request.Width is < 1 or > 1024 || request.Height is < 1 or > 1024)
            throw new ArgumentOutOfRangeException(nameof(request));
        token.ThrowIfCancellationRequested();

        var frame = SkiaOffscreenRenderer.Render(
            request.Document, request.Viewport, request.Options, request.Width, request.Height, request.OleDrawCallback);
        using var initial = new SKBitmap(new SKImageInfo(frame.PixelWidth, frame.PixelHeight, SKColorType.Bgra8888, SKAlphaType.Premul));
        for (var y = 0; y < frame.PixelHeight; y++)
            Marshal.Copy(frame.Pixels, y * frame.Stride, initial.GetPixels() + y * initial.RowBytes, frame.PixelWidth * 4);

        var current = initial;
        try
        {
            while (true)
            {
                token.ThrowIfCancellationRequested();
                using var image = SKImage.FromBitmap(current);
                using var encoded = image.Encode(SKEncodedImageFormat.Png, 100);
                if (encoded.Size <= AiToolResultContent.MaximumImageBytes)
                    return Task.FromResult(new CadToolImage(encoded.ToArray(), "image/png", current.Width, current.Height));

                var nextWidth = Math.Max(1, (int)Math.Round(current.Width * 0.75));
                var nextHeight = Math.Max(1, (int)Math.Round(current.Height * 0.75));
                if (nextWidth == current.Width && nextHeight == current.Height)
                    throw new InvalidOperationException("Captured image exceeds the provider image budget.");

                var scaled = new SKBitmap(new SKImageInfo(nextWidth, nextHeight, SKColorType.Bgra8888, SKAlphaType.Premul));
                using (var canvas = new SKCanvas(scaled))
                    canvas.DrawBitmap(current, new SKRect(0, 0, nextWidth, nextHeight));

                if (!ReferenceEquals(current, initial))
                    current.Dispose();
                current = scaled;
            }
        }
        finally
        {
            if (!ReferenceEquals(current, initial))
                current.Dispose();
        }
    }

    public Task<byte[]> RenderHighResPngAsync(CadViewCaptureRequest request, CancellationToken token)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (request.Width is < 1 or > 4096 || request.Height is < 1 or > 4096)
            throw new ArgumentOutOfRangeException(nameof(request));
        token.ThrowIfCancellationRequested();

        var frame = SkiaOffscreenRenderer.Render(
            request.Document, request.Viewport, request.Options, request.Width, request.Height, request.OleDrawCallback);
        token.ThrowIfCancellationRequested();
        return Task.FromResult(CadPngWriter.EncodeBgra32(
            frame.Pixels, frame.PixelWidth, frame.PixelHeight, frame.Stride, premultipliedAlpha: true));
    }
}

public class SkiaAiFileImportService(IImageImportService images) : IAiFileImportService
{
    public AiFileImportData Load(string path)
    {
        if (new[] { ".png", ".jpg", ".jpeg", ".bmp", ".gif", ".tif", ".tiff", ".webp" }
            .Contains(Path.GetExtension(path).ToLowerInvariant()))
        {
            var image = images.LoadFromFile(path);
            return new(image.SourceName, image.ContentType, DataUrl: images.CreatePngDataUrl(image));
        }
        return AiTextFileReader.Read(path);
    }

    public virtual IReadOnlyList<AiFileImportData> LoadFilesFromClipboard() => [];
}
