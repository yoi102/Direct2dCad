using System.Runtime.Versioning;
using Direct2dCad.Avalonia;
using Direct2dCad.Avalonia.Services;
using Direct2dCad.ViewModels.Services.Platform;
using global::Avalonia.Platform.Storage;

namespace Direct2dCad.Browser.Services;

/// <summary>
/// Browser file dialog service backed by Avalonia's HTML5 <see cref="IStorageProvider"/> for opening local files
/// into the WASM virtual filesystem and Blob downloads for saving/exporting drawings.
/// </summary>
[SupportedOSPlatform("browser")]
internal sealed class BrowserFileDialogService(ICadHostAccessor host, CloudWorkspaceService cloud) : IFileDialogService
{
    private static readonly string WorkspaceRoot = Path.Combine(Path.GetTempPath(), "direct2dcad-web");
    private static readonly string UploadsRoot = Path.Combine(WorkspaceRoot, "uploads");
    private static readonly string ExportsRoot = Path.Combine(WorkspaceRoot, "exports");
    private const long MaximumStagedBytes = 600L * 1024 * 1024;

    public string? SaveAsD2cad(string fileName) => AllocateExportPath(fileName, ".d2cad");
    public string? ChooseCompatibleCopyPath(string fileName) => AllocateExportPath(fileName, ".d2cad");
    public string? OpenD2cadFile() => null;
    public string? OpenFile() => null;
    public string? OpenImageFile() => null;
    public string? OpenDxfFile() => null;
    public string? ExportDxfFile(string fileName) => AllocateExportPath(fileName, ".dxf");
    public string? ExportSvgFile(string fileName) => AllocateExportPath(fileName, ".svg");
    public string? ExportPdfFile(string fileName) => AllocateExportPath(fileName, ".pdf");
    public string? ExportPngFile(string fileName) => AllocateExportPath(fileName, ".png");

    public Task<string?> SaveAsD2cadAsync(string fileName) => Task.FromResult<string?>(AllocateExportPath(fileName, ".d2cad"));
    public Task<string?> ChooseCompatibleCopyPathAsync(string fileName) => Task.FromResult<string?>(AllocateExportPath(fileName, ".d2cad"));
    public Task<string?> ExportDxfFileAsync(string fileName) => Task.FromResult<string?>(AllocateExportPath(fileName, ".dxf"));
    public Task<string?> ExportSvgFileAsync(string fileName) => Task.FromResult<string?>(AllocateExportPath(fileName, ".svg"));
    public Task<string?> ExportPdfFileAsync(string fileName) => Task.FromResult<string?>(AllocateExportPath(fileName, ".pdf"));
    public Task<string?> ExportPngFileAsync(string fileName) => Task.FromResult<string?>(AllocateExportPath(fileName, ".png"));

    public Task<string?> OpenD2cadFileAsync() => PickAndStageAsync("Open Drawing", new FilePickerFileType("Direct2dCad Drawing") { Patterns = ["*.d2cad"] });
    public Task<string?> OpenDxfFileAsync() => PickAndStageAsync("Import DXF", new FilePickerFileType("DXF Drawing") { Patterns = ["*.dxf"] });
    public Task<string?> OpenImageFileAsync() => PickAndStageAsync("Insert Image", new FilePickerFileType("Image") { Patterns = ["*.png", "*.jpg", "*.jpeg", "*.bmp", "*.gif", "*.webp"] });
    public Task<string?> OpenFileAsync() => PickAndStageAsync("Open File", FilePickerFileTypes.All);

    public async Task NotifyFileWrittenAsync(
        string filePath,
        string suggestedFileName,
        string mimeType,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(filePath) || !File.Exists(filePath))
            return;
        if (await cloud.TrySyncSavedFileAsync(filePath, cancellationToken))
            return;
        var bytes = await File.ReadAllBytesAsync(filePath, cancellationToken);
        var downloadName = string.IsNullOrWhiteSpace(suggestedFileName) ? Path.GetFileName(filePath) : suggestedFileName;
        BrowserInterop.DownloadFile(downloadName, mimeType, bytes);
    }

    public Task<string?> StageDroppedFileAsync(ICadDroppedFile file, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(file);
        return StageStreamAsync(file.Name, file.OpenReadAsync, cancellationToken);
    }

    public Task<string?> StageStorageFileAsync(IStorageFile file, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(file);
        return StageStreamAsync(file.Name, file.OpenReadAsync, cancellationToken);
    }

    private static async Task<string?> StageStreamAsync(
        string? fileName,
        Func<Task<Stream>> openReadAsync,
        CancellationToken cancellationToken)
    {
        var safeName = SanitizeFileName(fileName, "drawing.d2cad");
        var folder = Path.Combine(UploadsRoot, Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(folder);
        var target = Path.Combine(folder, safeName);

        try
        {
            await using var source = await openReadAsync();
            if (source.CanSeek && source.Length > MaximumStagedBytes)
                throw new InvalidDataException("File exceeds the maximum supported size.");

            await using var destination = File.Create(target);
            var buffer = new byte[81920];
            long totalRead = 0;
            while (true)
            {
                var read = await source.ReadAsync(buffer, cancellationToken);
                if (read == 0)
                    break;
                totalRead += read;
                if (totalRead > MaximumStagedBytes)
                    throw new InvalidDataException("File exceeds the maximum supported size.");
                await destination.WriteAsync(buffer.AsMemory(0, read), cancellationToken);
            }
            return target;
        }
        catch
        {
            try
            {
                if (File.Exists(target))
                    File.Delete(target);
            }
            catch { /* Best-effort cleanup. */ }
            throw;
        }
    }

    private async Task<string?> PickAndStageAsync(string title, FilePickerFileType filter)
    {
        var storage = host.TopLevel?.StorageProvider;
        if (storage is null || !storage.CanOpen)
            return null;

        var picked = await storage.OpenFilePickerAsync(new FilePickerOpenOptions
        {
            Title = title,
            AllowMultiple = false,
            FileTypeFilter = [filter, FilePickerFileTypes.All]
        });
        if (picked.Count == 0)
            return null;

        using var file = picked[0];
        return await StageStorageFileAsync(file);
    }

    private static string AllocateExportPath(string fileName, string extension)
    {
        Directory.CreateDirectory(ExportsRoot);
        var safeName = SanitizeFileName(fileName, "Untitled" + extension);
        if (!safeName.EndsWith(extension, StringComparison.OrdinalIgnoreCase))
            safeName += extension;
        var target = Path.Combine(ExportsRoot, safeName);
        if (File.Exists(target))
        {
            try { File.Delete(target); }
            catch { /* Overwrite on next write. */ }
        }
        return target;
    }

    private static string SanitizeFileName(string? name, string fallback)
    {
        var trimmed = name?.Trim() ?? string.Empty;
        var lastSep = trimmed.LastIndexOfAny(['/', '\\']);
        var raw = lastSep >= 0 ? trimmed[(lastSep + 1)..] : trimmed;
        if (string.IsNullOrWhiteSpace(raw) || raw is "." or "..")
            return fallback;
        foreach (var invalid in Path.GetInvalidFileNameChars())
            raw = raw.Replace(invalid, '_');
        raw = raw.Replace(':', '_');
        return string.IsNullOrWhiteSpace(raw) || raw is "." or ".." ? fallback : raw;
    }
}
