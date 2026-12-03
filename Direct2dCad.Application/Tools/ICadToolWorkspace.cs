using Direct2dCad.Db;
using Direct2dCad.Db.Cad;
using Direct2dCad.IO.Pdf;
using Direct2dCad.IO.Svg;

namespace Direct2dCad.Application.Tools;

/// <summary>Host-owned document lifetime and long-operation boundary. No window or dock types cross this contract.</summary>
public interface ICadWorkspaceDocument
{
    ICadToolDocumentSession Session { get; }
    void Load(CadDocument document, string filePath);
    Task<T> RunAsync<T>(string message, Func<CancellationToken, Task<T>> operation, CancellationToken token = default);
}

public sealed record CadToolWorkspaceDocument(
    string DocumentId,
    Guid CadDocumentId,
    string Name,
    string FilePath,
    bool IsModified,
    bool IsActive,
    ICadWorkspaceDocument Host)
{
    public ICadToolDocumentSession Session => Host.Session;
}

public interface ICadToolWorkspace
{
    IReadOnlyList<CadToolWorkspaceDocument> GetDocuments();
    CadToolWorkspaceDocument? GetActiveDocument();
    CadToolWorkspaceDocument GetRequiredDocument(string documentId);
    CadToolWorkspaceDocument CreateDocument(string? name);
    Task<CadToolWorkspaceDocument> OpenDocumentAsync(string filePath, CancellationToken cancellationToken);
    bool ActivateDocument(string documentId);
    bool RenameDocument(string documentId, string name);
    Task<bool> SaveDocumentAsync(string documentId, string? filePath, CancellationToken cancellationToken);
    Task<bool> CloseDocumentAsync(string documentId);
    CadToolWorkspaceDocument CreateDocument(string? name, string? template) =>
        template is null ? CreateDocument(name) : throw new NotSupportedException("Engineering templates are unavailable in this host.");
    Task<bool> SaveDocumentAsync(string documentId, string? filePath, CadToolSaveOptions options, CancellationToken cancellationToken) =>
        options == new CadToolSaveOptions() ? SaveDocumentAsync(documentId, filePath, cancellationToken) :
            throw new NotSupportedException("Explicit save decisions are unavailable in this host.");
    Task<bool> CloseDocumentAsync(string documentId, CadToolCloseOptions options, CancellationToken cancellationToken) =>
        options == new CadToolCloseOptions() ? CloseDocumentAsync(documentId) :
            throw new NotSupportedException("Explicit close decisions are unavailable in this host.");
    IReadOnlyList<CadToolRecoveryEntry> ListRecoveryCopies() =>
        throw new NotSupportedException("Recovery copies are unavailable in this host.");
    Task<CadToolWorkspaceDocument> OpenRecoveryCopyAsync(string recoveryId, CancellationToken cancellationToken) =>
        throw new NotSupportedException("Recovery copies are unavailable in this host.");
    Task ClearRecoveryCopiesAsync(string? sourceDocumentId, CancellationToken cancellationToken) =>
        throw new NotSupportedException("Recovery copies are unavailable in this host.");
    Task<bool> SaveCompatibleCopyAsync(string documentId, string filePath, CadToolSaveOptions options, CancellationToken cancellationToken) =>
        throw new NotSupportedException("Compatible copies are unavailable in this host.");
    System.Text.Json.JsonElement GetApplicationSettings() =>
        throw new NotSupportedException("Application settings are unavailable in this host.");
    System.Text.Json.JsonElement SetApplicationSettings(System.Text.Json.JsonElement settings, bool reset) =>
        throw new NotSupportedException("Application settings are unavailable in this host.");
    /// <summary>
    /// Asynchronous form used by the tools, so a host can bind a changed MCP port before it saves the
    /// settings. Hosts without such work keep the synchronous method.
    /// </summary>
    Task<System.Text.Json.JsonElement> SetApplicationSettingsAsync(System.Text.Json.JsonElement settings, bool reset, CancellationToken cancellationToken) =>
        Task.FromResult(SetApplicationSettings(settings, reset));
    bool SupportsViewCapture => false;
    bool SupportsPrinting => false;
    Task<CadToolImage> CaptureViewAsync(string documentId, int maximumSize, CancellationToken cancellationToken) =>
        throw new NotSupportedException("View capture is unavailable in this host.");
    /// <summary>
    /// Opens the host's print preview for the document and, when the user prints, waits for the submitted job's final
    /// status (bounded by the host; canceling stops the wait, not the job).
    /// </summary>
    Task<CadToolPrintResult> PrintDocumentAsync(string documentId, CancellationToken cancellationToken) =>
        throw new NotSupportedException("Printing is unavailable in this host.");
    /// <summary>True when the host has a renderer for export_png; raster output needs one, unlike SVG and PDF.</summary>
    bool SupportsPngExport => false;
    /// <summary>
    /// Renders an export snapshot of the document's active space to PNG bytes, as the host's own Export PNG
    /// command does. The tool owns the destination checks and the file write.
    /// </summary>
    Task<byte[]> RenderPngExportAsync(string documentId, CadDocument snapshot, CancellationToken cancellationToken) =>
        throw new NotSupportedException("PNG export is unavailable in this host.");
    /// <summary>
    /// The options the host's Export SVG command writes the document with, so export_svg writes the same file: the
    /// active space (the active layout's sheet, else model space or the block being edited) and, in a host with an
    /// OLE server, the rasterizer that draws OLE content. Without one, OLE objects are exported as their frame and
    /// reported as losses.
    /// </summary>
    CadSvgExportOptions CreateSvgExportOptions(string documentId)
    {
        var (layoutId, owner) = ActiveExportSpace(GetRequiredDocument(documentId).Session);
        return new(LayoutId: layoutId) { OwnerBlockId = owner };
    }
    /// <summary>The options of the host's Export PDF command, as <see cref="CreateSvgExportOptions"/> describes.</summary>
    CadPdfExportOptions CreatePdfExportOptions(string documentId)
    {
        var (layoutId, owner) = ActiveExportSpace(GetRequiredDocument(documentId).Session);
        return new(LayoutId: layoutId) { OwnerBlockId = owner };
    }
    private static (LayoutId? LayoutId, BlockId OwnerBlockId) ActiveExportSpace(ICadToolDocumentSession session) =>
        (session.ActiveLayoutId, session.ActiveLayoutId is null ? session.CadEditor.ActiveOwnerBlockId : BlockId.ModelSpace);
}

public sealed record CadToolImage(byte[] Data, string MimeType, int Width, int Height);

/// <summary>What became of a print_document request.</summary>
public enum CadToolPrintStatus
{
    /// <summary>The preview was closed (or the job canceled) before anything was submitted.</summary>
    NotSubmitted,
    /// <summary>Submitted, and the print system reported the job spooled (not that the paper is out).</summary>
    Spooled,
    /// <summary>Submitted, then canceled in the print queue.</summary>
    Cancelled,
    /// <summary>Submitted, then the print system reported the job failed.</summary>
    Failed,
    /// <summary>Submitted, but no final status arrived in time; the job may still print.</summary>
    Unknown
}

/// <summary>A print_document outcome; <see cref="Error"/> is the print system's reason for a failure, if it gave one.</summary>
public sealed record CadToolPrintResult(CadToolPrintStatus Status, string? Error = null)
{
    public static CadToolPrintResult NotSubmitted { get; } = new(CadToolPrintStatus.NotSubmitted);
    public bool Submitted => Status != CadToolPrintStatus.NotSubmitted;
}

public sealed record CadToolSaveOptions(bool Overwrite = false, string? ExpectedSha256 = null, bool Interactive = true);
public sealed record CadToolCloseOptions(string OnUnsaved = "ask", string? FilePath = null, bool Overwrite = false, string? ExpectedSha256 = null);
public sealed record CadToolRecoveryEntry(string RecoveryId, string SourceDocumentId, string Name, string SourcePath,
    DateTimeOffset SavedAt, long DocumentVersion);
