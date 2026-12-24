using Direct2dCad.Cloud.Contracts;
using Direct2dCad.Db.Cad;
using Direct2dCad.Db.Cad.Settings;
using Direct2dCad.Db.Geometry;
using Direct2dCad.IO;
using Direct2dCad.IO.Dxf;
using Direct2dCad.IO.Pdf;
using Direct2dCad.IO.Svg;
using Direct2dCad.Rendering;
using Direct2dCad.Rendering.Skia;
using Direct2dCad.Server.Storage;
using SkiaSharp;

namespace Direct2dCad.Server.Services;

public sealed class ServerCadRenderService(ICadBlobStore blobStore)
{
    private readonly CadDocumentStorage _storage = new();
    private readonly CadPdfExporter _pdfExporter = new();
    private readonly CadSvgExporter _svgExporter = new();
    private readonly CadDxfStorage _dxfStorage = new();

    public async Task<(int EntityCount, CadDocument Document)> InspectAndValidateD2cadAsync(
        byte[] d2cadBytes,
        CancellationToken ct = default)
    {
        if (d2cadBytes.Length == 0)
            throw new InvalidDataException("Drawing payload is empty.");

        using var ms = new MemoryStream(d2cadBytes, writable: false);
        var document = await _storage.LoadAsync(ms, ct);
        var count = CountLiveEntities(document);
        return (count, document);
    }

    public async Task<(byte[] Bytes, int EntityCount)> CreateEmptyDrawingBytesAsync(string name, CancellationToken ct = default)
    {
        var document = CadDocument.Create(string.IsNullOrWhiteSpace(name) ? "Drawing" : name.Trim());
        using var ms = new MemoryStream();
        await _storage.SaveAsync(document, ms, ct);
        return (ms.ToArray(), CountLiveEntities(document));
    }

    public async Task<(byte[] D2cadBytes, int EntityCount, int ImportedCount, IReadOnlyDictionary<string, int> Unsupported)>
        ImportDxfToD2cadAsync(byte[] dxfBytes, CadUnit? sourceUnit, CancellationToken ct = default)
    {
        if (dxfBytes.Length == 0)
            throw new InvalidDataException("DXF payload is empty.");

        var tempFile = Path.Combine(Path.GetTempPath(), $"d2dcad-import-{Guid.NewGuid():N}.dxf");
        try
        {
            await File.WriteAllBytesAsync(tempFile, dxfBytes, ct);
            var result = await _dxfStorage.ImportAsync(tempFile, sourceUnit ?? CadUnit.Millimeter, ct);
            using var ms = new MemoryStream();
            await _storage.SaveAsync(result.Document, ms, ct);
            return (ms.ToArray(), CountLiveEntities(result.Document), result.Imported, result.Unsupported);
        }
        finally
        {
            TryDeleteFile(tempFile);
        }
    }

    public async Task<byte[]> RenderThumbnailPngAsync(
        byte[] d2cadBytes,
        string blobSha256,
        int width,
        int height,
        bool darkTheme,
        CancellationToken ct = default)
    {
        width = Math.Clamp(width, 64, 2048);
        height = Math.Clamp(height, 64, 2048);
        var themeKey = darkTheme ? "dark" : "light";
        var cacheKey = $"thumb:{blobSha256}:{width}x{height}:{themeKey}";

        var cached = await blobStore.TryReadCacheAsync(cacheKey, ct);
        if (cached is not null)
            return cached;

        using var ms = new MemoryStream(d2cadBytes, writable: false);
        var document = await _storage.LoadAsync(ms, ct);
        var png = RenderDocumentToPng(document, width, height, darkTheme, drawGrid: false);

        await blobStore.PutCacheAsync(cacheKey, png, ct);
        return png;
    }

    public async Task<(byte[] Bytes, string ContentType, string FileName)> ExportAsync(
        byte[] d2cadBytes,
        string drawingName,
        CloudExportFormat format,
        int width,
        int height,
        bool darkTheme,
        CancellationToken ct = default)
    {
        var baseName = SanitizeFileStem(drawingName);
        if (format == CloudExportFormat.D2cad)
            return (d2cadBytes, "application/octet-stream", baseName + ".d2cad");

        using var input = new MemoryStream(d2cadBytes, writable: false);
        var document = await _storage.LoadAsync(input, ct);

        return format switch
        {
            CloudExportFormat.Pdf => ExportPdf(document, baseName, darkTheme, ct),
            CloudExportFormat.Svg => ExportSvg(document, baseName, darkTheme, ct),
            CloudExportFormat.Dxf => await ExportDxfAsync(document, baseName, ct),
            CloudExportFormat.Png => ExportPng(document, baseName, width, height, darkTheme),
            _ => throw new ArgumentOutOfRangeException(nameof(format), format, "Unsupported export format.")
        };
    }

    private (byte[] Bytes, string ContentType, string FileName) ExportPdf(
        CadDocument document,
        string baseName,
        bool darkTheme,
        CancellationToken ct)
    {
        using var output = new MemoryStream();
        _pdfExporter.Export(document, output, new CadPdfExportOptions(IncludeBackground: darkTheme), ct);
        return (output.ToArray(), "application/pdf", baseName + ".pdf");
    }

    private (byte[] Bytes, string ContentType, string FileName) ExportSvg(
        CadDocument document,
        string baseName,
        bool darkTheme,
        CancellationToken ct)
    {
        using var output = new MemoryStream();
        _svgExporter.Export(document, output, new CadSvgExportOptions(IncludeBackground: darkTheme), ct);
        return (output.ToArray(), "image/svg+xml", baseName + ".svg");
    }

    private async Task<(byte[] Bytes, string ContentType, string FileName)> ExportDxfAsync(
        CadDocument document,
        string baseName,
        CancellationToken ct)
    {
        var tempPath = Path.Combine(Path.GetTempPath(), $"d2dcad-export-{Guid.NewGuid():N}.dxf");
        try
        {
            await _dxfStorage.ExportAsync(document, tempPath, allowLoss: true, token: ct);
            var bytes = await File.ReadAllBytesAsync(tempPath, ct);
            return (bytes, "application/dxf", baseName + ".dxf");
        }
        finally
        {
            TryDeleteFile(tempPath);
        }
    }

    private static (byte[] Bytes, string ContentType, string FileName) ExportPng(
        CadDocument document,
        string baseName,
        int width,
        int height,
        bool darkTheme)
    {
        var clampedW = Math.Clamp(width, 64, 4096);
        var clampedH = Math.Clamp(height, 64, 4096);
        var png = RenderDocumentToPng(document, clampedW, clampedH, darkTheme, drawGrid: false);
        return (png, "image/png", baseName + ".png");
    }

    private static byte[] RenderDocumentToPng(
        CadDocument document,
        int width,
        int height,
        bool darkTheme,
        bool drawGrid)
    {
        var viewport = CreateFittedViewport(document, width, height);
        var options = new CadRenderOptions
        {
            DrawGrid = drawGrid,
            DrawOrigin = false,
            DrawGripHandles = false,
            DrawLayoutGuides = false,
            IsAntialiasingEnabled = true,
            IsTextAntialiasingEnabled = true,
            BackgroundColorOverride = darkTheme
                ? CadColor.FromRgb(26, 28, 34)
                : CadColor.FromRgb(250, 250, 252)
        };

        var frame = SkiaOffscreenRenderer.Render(document, viewport, options, width, height);
        var info = new SKImageInfo(frame.PixelWidth, frame.PixelHeight, SKColorType.Bgra8888, SKAlphaType.Premul);
        using var data = SKData.CreateCopy(frame.Pixels);
        using var image = SKImage.FromPixels(info, data, frame.Stride)
            ?? throw new InvalidOperationException("Failed to create Skia image from rendered CAD frame.");
        using var encoded = image.Encode(SKEncodedImageFormat.Png, 90)
            ?? throw new InvalidOperationException("Failed to encode CAD frame as PNG.");
        return encoded.ToArray();
    }

    private static CadViewport CreateFittedViewport(CadDocument document, int width, int height)
    {
        var bounds = CadRectD.Empty;
        foreach (var entity in document.Entities.Values)
        {
            if (entity.IsErased || entity.OwnerBlockId != Direct2dCad.Db.BlockId.ModelSpace)
                continue;
            var entityBounds = entity.Bounds;
            if (!entityBounds.IsEmpty &&
                double.IsFinite(entityBounds.MinX) && double.IsFinite(entityBounds.MinY) &&
                double.IsFinite(entityBounds.MaxX) && double.IsFinite(entityBounds.MaxY))
            {
                bounds = bounds
                    .ExpandToInclude(new CadPointD(entityBounds.MinX, entityBounds.MinY))
                    .ExpandToInclude(new CadPointD(entityBounds.MaxX, entityBounds.MaxY));
            }
        }

        if (bounds.IsEmpty)
            bounds = CadRectD.FromXYWH(-100, -75, 200, 150);

        var spanX = Math.Max(bounds.Width, 1.0);
        var spanY = Math.Max(bounds.Height, 1.0);
        var zoom = Math.Clamp(Math.Min(width * 0.84 / spanX, height * 0.84 / spanY), 1e-4, 1e4);
        var cx = (bounds.MinX + bounds.MaxX) * 0.5;
        var cy = (bounds.MinY + bounds.MaxY) * 0.5;

        var viewport = new CadViewport();
        viewport.SetSize(width, height);
        viewport.SetView(zoom, new CadPointD(width * 0.5 - cx * zoom, height * 0.5 + cy * zoom));
        return viewport;
    }

    private static int CountLiveEntities(CadDocument document)
    {
        var count = 0;
        foreach (var entity in document.Entities.Values)
        {
            if (!entity.IsErased)
                count++;
        }
        return count;
    }

    private static string SanitizeFileStem(string name)
    {
        var stem = Path.GetFileNameWithoutExtension(string.IsNullOrWhiteSpace(name) ? "drawing" : name.Trim());
        foreach (var ch in Path.GetInvalidFileNameChars())
            stem = stem.Replace(ch, '_');
        return string.IsNullOrWhiteSpace(stem) ? "drawing" : stem;
    }

    private static void TryDeleteFile(string path)
    {
        try
        {
            if (File.Exists(path))
                File.Delete(path);
        }
        catch
        {
            // Best-effort temp cleanup.
        }
    }
}
