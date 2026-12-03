using Direct2dCad.Rendering.Direct2D.Hosting;
using Direct2dCad.ViewModels.Services.Platform.Printing;
using Direct2dCad.Windows.Interop;

namespace Direct2dCad.Avalonia.Services;

internal static class VectorPrintBridge
{
    public static void ExportXps(Direct2DVectorPage page, string path, double width, double height)
    {
        if (!OperatingSystem.IsWindowsVersionAtLeast(10)) throw new PlatformNotSupportedException("Vector printing requires Windows 10 or later.");
        VectorPrinting.ExportXps(page.DevicePointer, page.CommandListPointer, path, (float)width, (float)height);
    }

    /// <summary>
    /// Submits the page and returns the job's final status as the WPF host reports it (CadPrintService.ToCompletion):
    /// throws only when the page could not be handed over.
    /// </summary>
    public static CadPrintCompletion Submit(
        Direct2DVectorPage page, string printer, string jobName, nint devMode, double width, double height, int dpi, Action onSubmitted,
        CancellationToken cancellationToken)
    {
        if (!OperatingSystem.IsWindowsVersionAtLeast(10)) throw new PlatformNotSupportedException("Vector printing requires Windows 10 or later.");
        var result = VectorPrinting.Submit(
            page.DevicePointer, page.CommandListPointer, printer, jobName, devMode, (float)width, (float)height, Math.Clamp(dpi, 72, 1200),
            onSubmitted, cancellationToken: cancellationToken);
        return result.Outcome switch
        {
            PrintJobOutcome.Completed => new(CadPrintCompletionStatus.Completed),
            PrintJobOutcome.Canceled => new(CadPrintCompletionStatus.Cancelled),
            PrintJobOutcome.Unknown => new(CadPrintCompletionStatus.Unknown),
            _ => new(CadPrintCompletionStatus.Failed, result.Failure?.Message)
        };
    }
}
