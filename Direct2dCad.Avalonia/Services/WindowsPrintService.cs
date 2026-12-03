using System.Runtime.InteropServices;
using Direct2dCad.Db.Geometry;
using Direct2dCad.Desktop.Printing;
using Direct2dCad.Rendering;
using Direct2dCad.Rendering.Direct2D.Hosting;
using Direct2dCad.ViewModels.Services.Platform.Printing;

namespace Direct2dCad.Avalonia.Services;

internal sealed class WindowsPrintService(IMainWindowAccessor windows) : ICadPrintService
{
    private sealed record ScaleOption(CadPaperScaling Value, string Label) { public override string ToString() => Label; }
    internal static Direct2DRenderedFrame RenderPage(CadPrintRequest request, CadViewport viewport, CadRenderOptions options, int width, int height) =>
        Direct2DOffscreenRenderer.Render(
            request.Document,
            viewport,
            options.WithBackgroundColorOverride(Direct2dCad.Db.Cad.CadColor.White),
            width,
            height,
            request.OleDrawCallback);
    private static void Fit(CadViewport viewport, CadRectD bounds)
    {
        var zoom = Math.Min(viewport.ViewWidth / bounds.Width, viewport.ViewHeight / bounds.Height);
        viewport.SetView(zoom, new CadPointD(viewport.ViewWidth / 2 - bounds.Center.X * zoom, viewport.ViewHeight / 2 + bounds.Center.Y * zoom));
    }
    // The page both hosts print (see CadPrintPages).
    internal static Direct2DVectorPage CreateVectorPage(
        CadPrintRequest request, CadRectD bounds, double width, double height, CadRectD printable, CadPaperScaling scaling, double percent = 100,
        int dpi = 96) =>
        CadPrintPages.CreateVectorPage(request, bounds, width, height, printable, scaling, percent, dpi);
    public async Task<CadPrintResult> PrintAsync(
        CadPrintRequest request,
        Action? onPrintStarted = null,
        Action<bool>? onBusyChanged = null,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        using var preview = new Views.WindowsPrintPreview(request);
        using (cancellationToken.Register(() => global::Avalonia.Threading.Dispatcher.UIThread.Post(() => preview.Window.Close(false))))
        {
            if (!await preview.Window.ShowDialog<bool>(windows.Window!))
            {
                cancellationToken.ThrowIfCancellationRequested();
                return CadPrintResult.NotSubmitted;
            }
        }
        cancellationToken.ThrowIfCancellationRequested();
        onPrintStarted?.Invoke();
        // The busy overlay is modal: it covers recording the page and handing it over, not the job's own wait for its
        // final status (CadPrintJobs reports that through the result, as the WPF host does).
        onBusyChanged?.Invoke(true);
        try
        {
            await global::Avalonia.Threading.Dispatcher.UIThread.InvokeAsync(() => { }, global::Avalonia.Threading.DispatcherPriority.Background);
            // What the job needs, copied now: the preview and its DEVMODE close with this method; the job runs on.
            var bounds = preview.Bounds;
            var placement = CadPrintPlacement.Calculate(bounds, preview.Printable, preview.Scaling, preview.Percent);
            var (printerName, pageWidth, pageHeight, dpi) = (preview.Printer.Name, preview.PageWidth, preview.PageHeight, preview.Dpi);
            var mode = preview.Printer.Mode;
            var devMode = new byte[(ushort)Marshal.ReadInt16(mode, 68) + (ushort)Marshal.ReadInt16(mode, 70)];
            Marshal.Copy(mode, devMode, 0, devMode.Length);
            return await CadPrintJobs.StartAsync(onSubmitted =>
            {
                var jobMode = Marshal.AllocHGlobal(devMode.Length);
                try
                {
                    Marshal.Copy(devMode, 0, jobMode, devMode.Length);
                    using var page = CadPrintPages.CreateVectorPage(request, bounds, placement, pageWidth, pageHeight, dpi);
                    cancellationToken.ThrowIfCancellationRequested();
                    return VectorPrintBridge.Submit(page, printerName, request.DocumentName, jobMode, pageWidth, pageHeight, dpi, onSubmitted, cancellationToken);
                }
                finally { Marshal.FreeHGlobal(jobMode); }
            }, cancellationToken);
        }
        finally { onBusyChanged?.Invoke(false); }
    }
}
