using System.Runtime.InteropServices;
using Direct2dCad.AI.Contracts;
using Direct2dCad.Application.Tools;
using Direct2dCad.Rendering.Direct2D.Hosting;
using Direct2dCad.ViewModels.Services.Platform;
using SkiaSharp;
using Direct2dCad.Application.Platform;
using Direct2dCad.Windows.Interop;

namespace Direct2dCad.Avalonia.Services;

internal sealed class ImageImportService : IImageImportService
{
    public CadImageImportData LoadFromFile(string path)
    {
        // The codec reads only the header, so the declared size is checked before any pixels are decoded.
        using var codec = SKCodec.Create(path) ?? throw new InvalidDataException("Unsupported or damaged image.");
        var (stride, byteCount) = CadImageImportLimits.EnsureWithinBudget(codec.Info.Width, codec.Info.Height);
        using var decoded = SKBitmap.Decode(codec) ?? throw new InvalidDataException("Unsupported or damaged image.");
        using var bitmap = new SKBitmap(new SKImageInfo(decoded.Width, decoded.Height, SKColorType.Bgra8888, SKAlphaType.Premul));
        using (var canvas = new SKCanvas(bitmap)) canvas.DrawBitmap(decoded, 0, 0);
        if (bitmap.Width != codec.Info.Width || bitmap.Height != codec.Info.Height || bitmap.RowBytes != stride) throw new InvalidDataException("Unsupported or damaged image.");
        var pixels = new byte[byteCount]; Marshal.Copy(bitmap.GetPixels(), pixels, 0, pixels.Length);
        return new(bitmap.Width, bitmap.Height, stride, Flip(pixels, stride, bitmap.Height), "image/bgra32", Path.GetFileName(path));
    }
    public CadImageImportData? LoadFromClipboard()
    {
        if (!ClipboardTextService.Open()) return null;
        try
        {
            var handle = ClipboardTextService.GetClipboardData(8); if (handle == 0) return null;
            var bitmap = ClipboardTextService.ReadLocked(handle, dib => ClipboardPayloads.DecodeDib(dib, CadImageImportLimits.MaximumPixels));
            return bitmap is null ? null : new(bitmap.Width, bitmap.Height, bitmap.Width * 4, bitmap.Pixels, "image/bgra32", "Clipboard image");
        }
        finally { ClipboardTextService.CloseClipboard(); }
    }
    internal static byte[] Flip(byte[] pixels, int stride, int height) { var result = new byte[pixels.Length]; for (var y = 0; y < height; y++) Buffer.BlockCopy(pixels, y * stride, result, (height - y - 1) * stride, stride); return result; }
    internal static byte[] Png(byte[] pixels, int width, int height, int stride)
    {
        using var bitmap = new SKBitmap(new SKImageInfo(width, height, SKColorType.Bgra8888, SKAlphaType.Premul));
        for (var y = 0; y < height; y++) Marshal.Copy(pixels, y * stride, bitmap.GetPixels() + y * bitmap.RowBytes, width * 4);
        using var image = SKImage.FromBitmap(bitmap); using var encoded = image.Encode(SKEncodedImageFormat.Png, 100); return encoded.ToArray();
    }
    public string CreatePngDataUrl(CadImageImportData image) => "data:image/png;base64," + Convert.ToBase64String(Png(Flip(image.Pixels, image.Stride, image.PixelHeight), image.PixelWidth, image.PixelHeight, image.Stride));
}
internal sealed class ViewCaptureService : ICadViewCaptureService
{
    public Task<CadToolImage> CaptureAsync(CadViewCaptureRequest request, CancellationToken token)
    {
        if (request.Width is < 1 or > 1024 || request.Height is < 1 or > 1024) throw new ArgumentOutOfRangeException(nameof(request));
        token.ThrowIfCancellationRequested();
        var frame = Direct2DOffscreenRenderer.Render(request.Document, request.Viewport, request.Options, request.Width, request.Height, request.OleDrawCallback);
        var png = ImageImportService.Png(frame.Pixels, frame.PixelWidth, frame.PixelHeight, frame.Stride);
        if (png.Length > AiToolResultContent.MaximumImageBytes) throw new InvalidOperationException("Captured image exceeds the provider image budget.");
        return Task.FromResult(new CadToolImage(png, "image/png", frame.PixelWidth, frame.PixelHeight));
    }
}
internal sealed class AiFileImportService(IImageImportService images) : IAiFileImportService
{
    public AiFileImportData Load(string path) { if (new[] { ".png", ".jpg", ".jpeg", ".bmp", ".gif", ".tif", ".tiff", ".webp" }.Contains(Path.GetExtension(path).ToLowerInvariant())) { var image = images.LoadFromFile(path); return new(image.SourceName, image.ContentType, DataUrl: images.CreatePngDataUrl(image)); } return AiTextFileReader.Read(path); }
    public IReadOnlyList<AiFileImportData> LoadFilesFromClipboard()
    {
        var files = new List<AiFileImportData>(); if (!ClipboardTextService.Open()) return files;
        try { var drop = ClipboardTextService.GetClipboardData(15); if (drop == 0) return files; var count = DragQueryFileW(drop, uint.MaxValue, 0, 0); for (uint i = 0; i < count; i++) { var length = DragQueryFileW(drop, i, 0, 0); var buffer = Marshal.AllocHGlobal(checked((int)(length + 1) * 2)); try { DragQueryFileW(drop, i, buffer, length + 1); files.Add(Load(Marshal.PtrToStringUni(buffer)!)); } finally { Marshal.FreeHGlobal(buffer); } } }
        finally { ClipboardTextService.CloseClipboard(); } return files;
    }
    [DllImport("shell32.dll", ExactSpelling = true)] private static extern uint DragQueryFileW(nint drop, uint index, nint buffer, uint length);
}

