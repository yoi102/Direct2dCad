using Direct2dCad.Db.Geometry;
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
    internal static Direct2DVectorPage CreateVectorPage(
        CadPrintRequest request, CadRectD bounds, double width, double height, CadRectD printable, CadPaperScaling scaling, double percent = 100,
        int dpi = 96)
    {
        var placement = CadPrintPlacement.Calculate(bounds, printable, scaling, percent);
        var viewport = new CadViewport(); viewport.SetSize(width, height);
        viewport.SetView(
            placement.Scale, new CadPointD(placement.Output.MinX - bounds.MinX * placement.Scale, placement.Output.MinY + bounds.MaxY * placement.Scale));
        var options = new CadRenderOptions
        {
            ActiveLayoutId = request.IsModelSpace ? null : request.ActiveLayoutId,
            DrawGrid = false,
            DrawOrigin = false,
            DrawGripHandles = false,
            DrawLayoutGuides = false,
            KeepStrokeWidthScreenConstant = false,
            MinimumScreenStrokeWidth = 0,
            EnableGeometryRealizations = false,
            IsLevelOfDetailEnabled = false
        };
        var clip = new CadScreenRect(
            (int)Math.Ceiling(printable.MinX), (int)Math.Ceiling(printable.MinY), (int)Math.Floor(printable.Width), (int)Math.Floor(printable.Height));
        // OLE objects are rasterized at the print resolution, as WPF print does.
        return new(request.Document, viewport, options, request.OleDrawCallback, clip, oleRasterDpi: dpi);
    }
    public async Task<bool> PrintAsync(
        CadPrintRequest request,
        Action? onPrintStarted = null,
        Action<bool>? onBusyChanged = null,
        Action? onPrintCompleted = null,
        Action<CadPrintCompletion>? onPrintFinished = null,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        try
        {
            using var preview = new Views.WindowsPrintPreview(request);
            using var registration = cancellationToken.Register(() => global::Avalonia.Threading.Dispatcher.UIThread.Post(() => preview.Window.Close(false)));
            if (!await preview.Window.ShowDialog<bool>(windows.Window!))
            {
                cancellationToken.ThrowIfCancellationRequested();
                return false;
            }
            cancellationToken.ThrowIfCancellationRequested(); onPrintStarted?.Invoke(); onBusyChanged?.Invoke(true);
            await global::Avalonia.Threading.Dispatcher.UIThread.InvokeAsync(() => { }, global::Avalonia.Threading.DispatcherPriority.Background);
            using var page = CreateVectorPage(
                request, preview.Bounds, preview.PageWidth, preview.PageHeight, preview.Printable, preview.Scaling, preview.Percent, preview.Dpi);
            var printerName = preview.Printer.Name;
            var devMode = preview.Printer.Mode;
            var pageWidth = preview.PageWidth;
            var pageHeight = preview.PageHeight;
            var dpi = preview.Dpi;
            await RunOnStaThreadAsync(() =>
            {
                cancellationToken.ThrowIfCancellationRequested();
                VectorPrintBridge.Submit(page, printerName, request.DocumentName, devMode, pageWidth, pageHeight, dpi);
            });
            onPrintCompleted?.Invoke(); onPrintFinished?.Invoke(new(CadPrintCompletionStatus.Completed)); return true;
        }
        catch (OperationCanceledException) { onPrintFinished?.Invoke(new(CadPrintCompletionStatus.Cancelled)); throw; }
        catch (Exception ex) { onPrintFinished?.Invoke(new(CadPrintCompletionStatus.Failed, ex.Message)); throw; }
        finally { onBusyChanged?.Invoke(false); }
    }

    private static Task RunOnStaThreadAsync(Action operation)
    {
        var completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var thread = new Thread(() =>
        {
            try
            {
                operation();
                completion.SetResult();
            }
            catch (OperationCanceledException ex)
            {
                completion.SetCanceled(ex.CancellationToken);
            }
            catch (Exception ex)
            {
                completion.SetException(ex);
            }
        })
        {
            IsBackground = true,
            Name = "Direct2dCad Avalonia print worker"
        };
        if (OperatingSystem.IsWindows())
            thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        return completion.Task;
    }
}
