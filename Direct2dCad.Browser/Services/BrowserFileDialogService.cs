using System.Runtime.Versioning;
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

        var file = picked[0];
        var safeName = SanitizeFileName(file.Name, "drawing.d2cad");
        var folder = Path.Combine(UploadsRoot, Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(folder);
        var target = Path.Combine(folder, safeName);

        await using var source = await file.OpenReadAsync();
        await using var destination = File.Create(target);
        await source.CopyToAsync(destination);
        return target;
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
        var raw = string.IsNullOrWhiteSpace(name) ? fallback : Path.GetFileName(name.Trim());
        foreach (var invalid in Path.GetInvalidFileNameChars())
            raw = raw.Replace(invalid, '_');
        return string.IsNullOrWhiteSpace(raw) ? fallback : raw;
    }
}
