namespace Direct2dCad.ViewModels.Services.Platform;

public interface IFileDialogService
{
    string? SaveAsD2cad(string fileName);
    string? ChooseCompatibleCopyPath(string fileName) => SaveAsD2cad(fileName);
    string? OpenD2cadFile();
    string? OpenFile();
    string? OpenImageFile();
    string? OpenDxfFile() => null;
    string? ExportDxfFile(string fileName) => null;
    string? ExportSvgFile(string fileName) => null;
    string? ExportPdfFile(string fileName) => null;
    string? ExportPngFile(string fileName) => null;

    // Async entry points required by browser / WebAssembly hosts where file pickers are Promise-based.
    // Desktop implementations inherit these defaults and continue to work synchronously without changes.
    Task<string?> SaveAsD2cadAsync(string fileName) => Task.FromResult(SaveAsD2cad(fileName));
    Task<string?> ChooseCompatibleCopyPathAsync(string fileName) => Task.FromResult(ChooseCompatibleCopyPath(fileName));
    Task<string?> OpenD2cadFileAsync() => Task.FromResult(OpenD2cadFile());
    Task<string?> OpenFileAsync() => Task.FromResult(OpenFile());
    Task<string?> OpenImageFileAsync() => Task.FromResult(OpenImageFile());
    Task<string?> OpenDxfFileAsync() => Task.FromResult(OpenDxfFile());
    Task<string?> ExportDxfFileAsync(string fileName) => Task.FromResult(ExportDxfFile(fileName));
    Task<string?> ExportSvgFileAsync(string fileName) => Task.FromResult(ExportSvgFile(fileName));
    Task<string?> ExportPdfFileAsync(string fileName) => Task.FromResult(ExportPdfFile(fileName));
    Task<string?> ExportPngFileAsync(string fileName) => Task.FromResult(ExportPngFile(fileName));

    /// <summary>
    /// Called after a drawing or export file has been written to <paramref name="filePath"/> so browser or cloud
    /// hosts can trigger a download or remote sync. Desktop hosts treat this as a no-op.
    /// </summary>
    Task NotifyFileWrittenAsync(
        string filePath,
        string suggestedFileName,
        string mimeType,
        CancellationToken cancellationToken = default) => Task.CompletedTask;
}
