using System.Runtime.Versioning;
using Direct2dCad.IO.Pdf;
using Direct2dCad.ViewModels.Services.Platform.Printing;

namespace Direct2dCad.Browser.Services;

/// <summary>
/// Vector PDF print service for the browser: generates an exact vector PDF via <see cref="CadPdfExporter"/>
/// and opens it in a new browser tab (or downloads it) for native browser printing.
/// </summary>
[SupportedOSPlatform("browser")]
internal sealed class BrowserPrintService : ICadPrintService
{
    public Task<CadPrintResult> PrintAsync(
        CadPrintRequest request,
        Action? onPrintStarted = null,
        Action<bool>? onBusyChanged = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        cancellationToken.ThrowIfCancellationRequested();

        onBusyChanged?.Invoke(true);
        try
        {
            onPrintStarted?.Invoke();
            using var stream = new MemoryStream();
            var options = new CadPdfExportOptions(
                LayoutId: request.IsModelSpace ? null : request.ActiveLayoutId,
                ExportAllLayouts: false,
                IncludeBackground: false);
            new CadPdfExporter().Export(request.Document, stream, options, cancellationToken);

            var fileName = string.IsNullOrWhiteSpace(request.DocumentName)
                ? "drawing.pdf"
                : (request.DocumentName.EndsWith(".pdf", StringComparison.OrdinalIgnoreCase)
                    ? request.DocumentName
                    : request.DocumentName + ".pdf");
            BrowserInterop.OpenPdfInTab(stream.ToArray(), fileName);
            return Task.FromResult(CadPrintResult.Submitted(
                Task.FromResult(new CadPrintCompletion(CadPrintCompletionStatus.Completed))));
        }
        finally
        {
            onBusyChanged?.Invoke(false);
        }
    }
}
