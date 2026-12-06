using System.IO;
using System.Printing;
using System.Printing.Interop;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using Direct2dCad.Db.Geometry;
using Direct2dCad.Desktop.Printing;
using Direct2dCad.Lang.Strings;
using Direct2dCad.Rendering.Direct2D.Hosting;
using Direct2dCad.ViewModels.Services.Platform.Printing;
using Direct2dCad.Windows.Interop;
using Direct2dCad.wpf.Views.Dialogs;

namespace Direct2dCad.wpf.Services.Printing;

/// <summary>
/// WPF printing: the preview dialog validates the chosen printer settings into a PrintTicket, and the page is the
/// shared Direct2D print page (CadPrintPages), previewed from the same recording and submitted through the Direct2D
/// print control (VectorPrinting) with that ticket's DEVMODE, as the Avalonia host prints.
/// </summary>
public sealed class CadPrintService : ICadPrintService
{
    internal const int DefaultRenderDpi = 300;
    internal const int MinimumRenderDpi = 72;
    internal const int MaximumRenderDpi = 1200;
    private const double DefaultPageWidth = 816.0;
    private const double DefaultPageHeight = 1056.0;

    public async Task<CadPrintResult> PrintAsync(
        CadPrintRequest request,
        Action? onPrintStarted = null,
        Action<bool>? onBusyChanged = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        cancellationToken.ThrowIfCancellationRequested();

        var renderBounds = ResolveRenderBounds(request);
        var preparation = await RunWithBusyIndicatorAsync(
            () => PreparePreview(request, renderBounds),
            onBusyChanged);
        var initialOrientation = CadPrintPages.PrefersLandscape(renderBounds)
            ? PageOrientation.Landscape
            : PageOrientation.Portrait;
        var previewDialog = new CadPrintPreviewDialog(
            preparation.Preview,
            request.DocumentName,
            preparation.Printers,
            initialOrientation,
            request)
        {
            Owner = System.Windows.Application.Current?.MainWindow
        };
        cancellationToken.ThrowIfCancellationRequested();
        using var cancellation = cancellationToken.Register(() => previewDialog.Dispatcher.BeginInvoke(new Action(() =>
        {
            if (previewDialog.IsVisible) previewDialog.Close();
        })));
        if (previewDialog.ShowDialog() != true || previewDialog.Selection is null)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return CadPrintResult.NotSubmitted;
        }

        cancellationToken.ThrowIfCancellationRequested();
        onPrintStarted?.Invoke();
        // The busy indicator covers recording the page and handing it over, not the job's own wait for its status.
        return await RunTaskWithBusyIndicatorAsync(
            () => StartPrintJobAsync(
                request,
                previewDialog.Selection, cancellationToken),
            onBusyChanged);
    }

    private static CadPrintPreparation PreparePreview(
        CadPrintRequest request,
        CadRectD renderBounds)
    {
        var printers = GetInstalledPrinters();
        if (printers.Count == 0)
        {
            throw new InvalidOperationException(Strings.NoPrintersAvailable);
        }

        return new CadPrintPreparation(
            printers,
            CreatePreviewImage(request));
    }

    private static async Task<T> RunWithBusyIndicatorAsync<T>(
        Func<T> operation,
        Action<bool>? onBusyChanged)
    {
        onBusyChanged?.Invoke(true);
        try
        {
            // Give the existing progress dialog a render pass before starting the
            // printer/Direct2D work on a dedicated STA worker.
            await Dispatcher.Yield(DispatcherPriority.Background);
            return await RunOnStaThreadAsync(operation);
        }
        finally
        {
            onBusyChanged?.Invoke(false);
        }
    }

    private static async Task<T> RunTaskWithBusyIndicatorAsync<T>(
        Func<Task<T>> operation,
        Action<bool>? onBusyChanged)
    {
        onBusyChanged?.Invoke(true);
        try
        {
            await Dispatcher.Yield(DispatcherPriority.Background);
            return await operation();
        }
        finally
        {
            onBusyChanged?.Invoke(false);
        }
    }

    internal static Task<T> RunOnStaThreadAsync<T>(Func<T> operation)
    {
        ArgumentNullException.ThrowIfNull(operation);
        var completion = new TaskCompletionSource<T>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var thread = new Thread(() =>
        {
            try
            {
                completion.SetResult(operation());
            }
            catch (Exception ex)
            {
                completion.SetException(ex);
            }
        })
        {
            IsBackground = true,
            Name = "Direct2dCad print worker"
        };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        return completion.Task;
    }

    /// <summary>
    /// Records the shared print page and submits it (through <paramref name="submit"/>, by default
    /// <see cref="VectorPrinting.Submit"/>) as the Avalonia host does (<see cref="CadPrintJobs"/>). The returned task
    /// completes once the page is handed to the print job (the busy indicator covers that); the result's completion
    /// follows when the print system reports the job spooled, canceled or failed, or when it has not within
    /// <see cref="VectorPrinting.DefaultStatusTimeout"/>.
    /// </summary>
    internal static Task<CadPrintResult> StartPrintJobAsync(
        CadPrintRequest request,
        CadPrintPreviewSelection selection,
        CancellationToken cancellationToken,
        CadPrintPageSubmitter? submit = null)
    {
        submit ??= SubmitPage;
        return CadPrintJobs.StartAsync(onSubmitted =>
        {
            var job = CreateJobSettings(selection);
            var devMode = Marshal.AllocHGlobal(job.DevMode.Length);
            try
            {
                Marshal.Copy(job.DevMode, 0, devMode, job.DevMode.Length);
                using var page = CadPrintPages.CreateVectorPage(
                    request, ResolveRange(request, selection),
                    selection.Placement ?? throw new InvalidOperationException("Missing print placement."),
                    selection.PageWidth, selection.PageHeight, job.Dpi);
                cancellationToken.ThrowIfCancellationRequested();
                return submit(page, job, request.DocumentName, devMode, selection.PageWidth, selection.PageHeight, onSubmitted, cancellationToken);
            }
            finally
            {
                Marshal.FreeHGlobal(devMode);
            }
        }, cancellationToken);
    }

    private static CadPrintCompletion SubmitPage(
        Direct2DVectorPage page, CadPrintJobSettings job, string jobName, nint devMode, double width, double height, Action onSubmitted,
        CancellationToken cancellationToken)
    {
        if (!OperatingSystem.IsWindowsVersionAtLeast(10))
            throw new PlatformNotSupportedException("Vector printing requires Windows 10 or later.");
        return ToCompletion(VectorPrinting.Submit(
            page.DevicePointer, page.CommandListPointer, job.PrinterName, jobName, devMode, (float)width, (float)height, job.Dpi, onSubmitted,
            cancellationToken: cancellationToken));
    }

    /// <summary>The job's final status as the commands report it (the Avalonia host's VectorPrintBridge maps it alike).</summary>
    internal static CadPrintCompletion ToCompletion(PrintJobResult result) => result.Outcome switch
    {
        PrintJobOutcome.Completed => new(CadPrintCompletionStatus.Completed),
        PrintJobOutcome.Canceled => new(CadPrintCompletionStatus.Cancelled),
        PrintJobOutcome.Unknown => new(CadPrintCompletionStatus.Unknown),
        _ => new(CadPrintCompletionStatus.Failed, result.Failure?.Message)
    };

    /// <summary>
    /// What the validated ticket asks of the driver: the printer's full name, the ticket as a DEVMODE (paper,
    /// orientation, copies and the driver's own settings; VectorPrinting turns it back into the job's ticket) and
    /// the resolution the page is printed at.
    /// </summary>
    internal static CadPrintJobSettings CreateJobSettings(CadPrintPreviewSelection selection)
    {
        using var server = new LocalPrintServer();
        using var queue = server.GetPrintQueue(selection.QueueName);
        using var ticketStream = new MemoryStream(
            selection.ValidatedTicket ?? throw new InvalidOperationException("Print preview must be validated first."));
        var ticket = new PrintTicket(ticketStream);
        using var converter = new PrintTicketConverter(queue.FullName, PrintTicketConverter.MaxPrintSchemaVersion);
        var devMode = converter.ConvertPrintTicketToDevMode(ticket, BaseDevModeType.UserDefault, PrintTicketScope.JobScope);
        return new(queue.FullName, devMode, ResolvePrintDpi(ticket, selection.RenderDpi));
    }

    /// <summary>The ticket's page resolution (the driver may not offer the one asked for), else the one asked for.</summary>
    internal static int ResolvePrintDpi(PrintTicket ticket, int requestedDpi)
    {
        var resolution = ticket.PageResolution;
        var dpi = Math.Max(resolution?.X ?? 0, resolution?.Y ?? 0);
        return Math.Clamp(dpi > 0 ? dpi : requestedDpi, MinimumRenderDpi, MaximumRenderDpi);
    }

    private static IReadOnlyList<CadPrinterChoice> GetInstalledPrinters()
    {
        using var printServer = new LocalPrintServer();
        string? defaultQueueName = null;
        try
        {
            using var defaultQueue = LocalPrintServer.GetDefaultPrintQueue();
            defaultQueueName = defaultQueue.Name;
        }
        catch (PrintSystemException)
        {
            // A default printer is optional; the first available queue is used.
        }

        var printers = new List<CadPrinterChoice>();
        using var queues = printServer.GetPrintQueues();
        foreach (var queue in queues)
        {
            using (queue)
            {
                try
                {
                    var defaultTicket = ResolveBaselineTicket(null, queue.UserPrintTicket, queue.DefaultPrintTicket);
                    var capabilities = queue.GetPrintCapabilities(defaultTicket);
                    var paperSizes = CreatePaperSizeChoices(capabilities, defaultTicket);
                    if (paperSizes.Count == 0)
                        continue;

                    printers.Add(new CadPrinterChoice(
                        queue.Name,
                        queue.FullName,
                        string.Equals(queue.Name, defaultQueueName, StringComparison.OrdinalIgnoreCase),
                        paperSizes));
                }
                catch (PrintSystemException)
                {
                    // An unavailable/offline queue must not block the other printers.
                }
            }
        }

        return printers
            .OrderByDescending(printer => printer.IsDefault)
            .ThenBy(printer => printer.DisplayName, StringComparer.CurrentCultureIgnoreCase)
            .ToArray();
    }

    private static IReadOnlyList<CadPaperSizeChoice> CreatePaperSizeChoices(
        PrintCapabilities capabilities,
        PrintTicket defaultTicket)
    {
        var defaultSize = defaultTicket.PageMediaSize;
        return capabilities.PageMediaSizeCapability
            .Where(size => size.Width is > 0 && size.Height is > 0)
            .Select(size => new CadPaperSizeChoice(
                size,
                FormatPaperSize(size),
                size.Width!.Value,
                size.Height!.Value,
                IsSamePaperSize(size, defaultSize)))
            .DistinctBy(size => (size.MediaSize.PageMediaSizeName, size.Width, size.Height))
            .ToArray();
    }

    internal static bool IsSamePaperSize(PageMediaSize candidate, PageMediaSize? expected)
    {
        if (expected is null)
            return false;
        if (candidate.PageMediaSizeName is not null && candidate.PageMediaSizeName == expected.PageMediaSizeName)
            return true;

        return candidate.Width is { } candidateWidth &&
               candidate.Height is { } candidateHeight &&
               expected.Width is { } expectedWidth &&
               expected.Height is { } expectedHeight &&
               Math.Abs(candidateWidth - expectedWidth) < 0.5 &&
               Math.Abs(candidateHeight - expectedHeight) < 0.5;
    }

    /// <summary>
    /// The paper list the preview shows once the printer driver's own dialog chose <paramref name="chosen"/>, and the
    /// paper it selects: the printer's matching size, else an entry for the driver's custom size after the printer's
    /// sizes. The list used to keep showing the previous paper while the custom one printed, and choosing that paper
    /// again changed nothing; a printer size chosen afterwards now prints that size instead.
    /// </summary>
    internal static (IReadOnlyList<CadPaperSizeChoice> Papers, CadPaperSizeChoice Selected) ListDriverPaper(
        IReadOnlyList<CadPaperSizeChoice> papers, PageMediaSize chosen)
    {
        if (papers.FirstOrDefault(paper => IsSamePaperSize(paper.MediaSize, chosen)) is { } listed)
            return (papers, listed);

        var custom = new CadPaperSizeChoice(
            chosen, FormatPaperSize(chosen, Strings.CustomPaperSize), chosen.Width ?? 0, chosen.Height ?? 0, IsDefault: false)
        {
            IsDriverCustom = true
        };
        return ([.. papers, custom], custom);
    }

    private static string FormatPaperSize(PageMediaSize size, string? name = null)
    {
        name ??= size.PageMediaSizeName?.ToString() ?? Strings.CustomPaperSize;
        if (size.Width is not { } width || size.Height is not { } height)
            return name;

        const double millimetersPerDip = 25.4 / 96.0;
        return $"{name}  ({width * millimetersPerDip:0.#} × {height * millimetersPerDip:0.#} mm)";
    }

    /// <summary>
    /// The preview shown until a printer and paper are validated: the sheet (or the model range) at its actual size,
    /// drawn by the shared print page at <see cref="CadPrintPages.PreviewDpi"/>.
    /// </summary>
    internal static ImageSource CreatePreviewImage(CadPrintRequest request)
    {
        var bounds = request.PaperBounds;
        var area = CadRectD.FromXYWH(0, 0, bounds.Width * CadPrintPlacement.DipsPerMillimeter, bounds.Height * CadPrintPlacement.DipsPerMillimeter);
        var placement = CadPrintPlacement.Calculate(bounds, area, CadPaperScaling.ActualSize);
        return CreateBitmap(CadPrintPages.RenderPreview(request, bounds, placement, area));
    }

    private static BitmapSource CreateBitmap(Direct2DRenderedFrame frame)
    {
        var bitmap = BitmapSource.Create(
            frame.PixelWidth, frame.PixelHeight, 96, 96, PixelFormats.Pbgra32, null, frame.Pixels, frame.Stride);
        bitmap.Freeze();
        return bitmap;
    }

    /// <summary>The range the selection prints: the current view when chosen (model space), else the request's own.</summary>
    internal static CadRectD ResolveRange(CadPrintRequest request, CadPrintPreviewSelection selection) =>
        request.IsModelSpace && selection.UseCurrentView && request.CurrentViewBounds is { } bounds ? bounds : request.PaperBounds;

    /// <summary>
    /// The ticket a printer's settings start from: the driver settings the user confirmed in the driver's own dialog
    /// (<paramref name="driverTicket"/>), else the user's printing preferences for the queue, else its defaults.
    /// </summary>
    internal static PrintTicket ResolveBaselineTicket(byte[]? driverTicket, PrintTicket? userTicket, PrintTicket? defaultTicket)
    {
        if (driverTicket is not null)
        {
            using var stream = new MemoryStream(driverTicket, writable: false);
            return new PrintTicket(stream);
        }
        return userTicket ?? defaultTicket ?? new PrintTicket();
    }

    // The selection's paper, orientation, copies and resolution over its baseline, as the queue's driver accepts them.
    private static PrintTicket ValidateTicket(PrintQueue queue, CadPrintPreviewSelection selection)
    {
        var baseline = ResolveBaselineTicket(selection.DriverTicket, queue.UserPrintTicket, queue.DefaultPrintTicket);
        var requested = baseline.Clone();
        if (!selection.PreserveDriverMediaSize)
            requested.PageMediaSize = selection.MediaSize;
        requested.PageOrientation = selection.Orientation;
        requested.CopyCount = selection.Copies;
        if (!selection.PreserveDriverResolution)
            requested.PageResolution = new PageResolution(selection.RenderDpi, selection.RenderDpi);
        return queue.MergeAndValidatePrintTicket(baseline, requested).ValidatedPrintTicket;
    }

    /// <summary>
    /// Validates the selection against its printer and draws the page it prints. The preview is drawn again only when
    /// the page itself changed: copies and the print resolution do not change it (the preview has its own,
    /// <see cref="CadPrintPages.PreviewDpi"/>), so <paramref name="previous"/>'s image is kept. A preview that cannot
    /// be drawn does not stop printing: the result carries its error instead of an image.
    /// </summary>
    internal static Task<CadValidatedPrintPreview> ValidatePreviewAsync(
        CadPrintRequest request, CadPrintPreviewSelection selection, CadValidatedPrintPreview? previous = null,
        Func<CadPrintRequest, CadRectD, CadPrintPreviewSelection, ImageSource>? renderPreview = null) =>
        RunOnStaThreadAsync(() =>
    {
        using var server = new LocalPrintServer(); using var queue = server.GetPrintQueue(selection.QueueName);
        var ticket = ValidateTicket(queue, selection);
        var caps = queue.GetPrintCapabilities(ticket); var area = caps.PageImageableArea;
        var (width, height) = OrientPage(
            PositiveOrFallback(ticket.PageMediaSize?.Width ?? double.NaN, DefaultPageWidth),
            PositiveOrFallback(ticket.PageMediaSize?.Height ?? double.NaN, DefaultPageHeight),
            ticket.PageOrientation);
        var printable = CadRectD.FromXYWH(PositiveOrZero(area?.OriginWidth ?? 0), PositiveOrZero(area?.OriginHeight ?? 0),
            PositiveOrFallback(area?.ExtentWidth ?? double.NaN, width), PositiveOrFallback(area?.ExtentHeight ?? double.NaN, height));
        var range = ResolveRange(request, selection);
        var placement = CadPrintPlacement.Calculate(range, printable, selection.Scaling, selection.Percent);
        using var bytes = new MemoryStream(); ticket.GetXmlStream().CopyTo(bytes);
        var validated = selection with { ValidatedTicket = bytes.ToArray(), Placement = placement, PageWidth = width, PageHeight = height };
        if (previous?.Image is not null && ShowsSamePage(previous.Selection, validated))
            return previous with { Selection = validated };
        try
        {
            return new CadValidatedPrintPreview(validated, (renderPreview ?? CreatePagePreview)(request, range, validated));
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            return new CadValidatedPrintPreview(validated, null, ex.Message);
        }
    });

    /// <summary>
    /// The page a ticket's paper and orientation print on. Landscape turns a tall sheet on its side; a sheet that is
    /// already wide is taken as one the driver reported turned. Portrait prints the paper as the driver gives it, so
    /// a wide custom or "rotated" paper stays wide: it used to be turned upright, and the page was laid out across the
    /// wrong way.
    /// </summary>
    internal static (double Width, double Height) OrientPage(double width, double height, PageOrientation? orientation) =>
        orientation is PageOrientation.Landscape or PageOrientation.ReverseLandscape && height > width
            ? (height, width)
            : (width, height);

    // Whether two validated selections print the same page (the preview's inputs other than the request).
    private static bool ShowsSamePage(CadPrintPreviewSelection first, CadPrintPreviewSelection second) =>
        first.UseCurrentView == second.UseCurrentView && first.Placement == second.Placement &&
        first.PageWidth.Equals(second.PageWidth) && first.PageHeight.Equals(second.PageHeight);

    /// <summary>
    /// Opens the printer driver's own settings (its printing preferences, as the Avalonia preview's printer settings
    /// button does) for the selection's printer, starting from the selection, and returns what the user confirmed, or
    /// null when they canceled. The dialog edits the job's DEVMODE: PrintTicketConverter turns the selection's
    /// validated ticket into it and the confirmed one back into a ticket, which the next validation starts from and
    /// <see cref="CreateJobSettings"/> turns into the job's DEVMODE again.
    /// </summary>
    internal static CadPrinterDriverChoice? EditDriverSettings(CadPrintPreviewSelection selection, nint owner, CadPrinterDriverDialog? dialog = null)
    {
        dialog ??= PrinterDriverSettings.Edit;
        using var server = new LocalPrintServer();
        using var queue = server.GetPrintQueue(selection.QueueName);
        var ticket = ValidateTicket(queue, selection);
        using var converter = new PrintTicketConverter(queue.FullName, PrintTicketConverter.MaxPrintSchemaVersion);
        var devMode = converter.ConvertPrintTicketToDevMode(ticket, BaseDevModeType.UserDefault, PrintTicketScope.JobScope);
        if (dialog(owner, queue.FullName, devMode) is not { } edited)
            return null;
        var chosen = converter.ConvertDevModeToPrintTicket(edited, PrintTicketScope.JobScope);
        using var bytes = new MemoryStream();
        chosen.GetXmlStream().CopyTo(bytes);
        var resolution = Math.Max(chosen.PageResolution?.X ?? 0, chosen.PageResolution?.Y ?? 0);
        return new(bytes.ToArray(), chosen.PageMediaSize, chosen.PageOrientation, chosen.CopyCount, resolution > 0 ? resolution : null);
    }

    /// <summary>
    /// The selection with the driver's choices: its ticket becomes the baseline, and the paper, orientation, copies and
    /// resolution the dialog shows follow it (they are applied over the baseline, so they would otherwise undo it).
    /// </summary>
    internal static CadPrintPreviewSelection ApplyDriverChoice(CadPrintPreviewSelection selection, CadPrinterDriverChoice choice) =>
        selection with
        {
            DriverTicket = choice.Ticket,
            MediaSize = choice.MediaSize ?? selection.MediaSize,
            Orientation = choice.Orientation is PageOrientation.Landscape or PageOrientation.Portrait ? choice.Orientation.Value : selection.Orientation,
            Copies = choice.Copies is { } copies && copies > 0 ? Math.Clamp(copies, 1, 999) : selection.Copies,
            RenderDpi = choice.Dpi is { } dpi ? Math.Clamp(dpi, MinimumRenderDpi, MaximumRenderDpi) : selection.RenderDpi,
            PreserveDriverResolution = choice.Dpi is null,
            ValidatedTicket = null,
            Placement = null
        };

    /// <summary>
    /// The validated page as the preview shows it: the shared print page's pixels over the paper,
    /// tinted where the printable area clips it, with the paper's edge and the printable area outlined on top.
    /// </summary>
    internal static ImageSource CreatePagePreview(CadPrintRequest request, CadRectD range, CadPrintPreviewSelection selection)
    {
        var placement = selection.Placement ?? throw new InvalidOperationException("Missing print placement.");
        var page = new Rect(0, 0, selection.PageWidth, selection.PageHeight);
        var printable = ToRect(placement.Printable);
        var pixels = CreateBitmap(CadPrintPages.RenderPreview(
            request, range, placement, CadRectD.FromXYWH(page.X, page.Y, page.Width, page.Height)));
        var drawing = new DrawingGroup();
        using (var context = drawing.Open())
        {
            context.DrawImage(pixels, page);
            var outside = Geometry.Combine(new RectangleGeometry(page), new RectangleGeometry(printable), GeometryCombineMode.Exclude, null);
            context.DrawGeometry(new SolidColorBrush(Color.FromArgb(45, 205, 92, 92)), null, outside);
            context.DrawRectangle(null, new Pen(Brushes.SlateGray, .6), page);
            context.DrawRectangle(null, new Pen(Brushes.IndianRed, .8) { DashStyle = DashStyles.Dash }, printable);
        }
        drawing.Freeze();
        var image = new DrawingImage(drawing);
        image.Freeze();
        return image;
    }

    private static Rect ToRect(CadRectD bounds) => new(bounds.MinX, bounds.MinY, bounds.Width, bounds.Height);

    private static CadRectD ResolveRenderBounds(CadPrintRequest request)
    {
        request.Document.GetLayout(request.ActiveLayoutId);
        if (request.PaperBounds.IsEmpty ||
            !double.IsFinite(request.PaperBounds.Width) ||
            !double.IsFinite(request.PaperBounds.Height))
        {
            throw new InvalidOperationException("The active layout has invalid paper bounds.");
        }

        return request.PaperBounds;
    }

    private static double PositiveOrFallback(double value, double fallback) =>
        value > 0 && double.IsFinite(value) ? value : fallback;

    private static double PositiveOrZero(double value) =>
        value >= 0 && double.IsFinite(value) ? value : 0.0;

    private sealed record CadPrintPreparation(
        IReadOnlyList<CadPrinterChoice> Printers,
        ImageSource Preview);
}

internal sealed record CadPrintJobSettings(string PrinterName, byte[] DevMode, int Dpi);

/// <summary>
/// Hands a recorded page to a print job; calls <c>onSubmitted</c> once it has, and returns the job's final status
/// (waiting for it until <c>cancellationToken</c> is canceled at most).
/// </summary>
internal delegate CadPrintCompletion CadPrintPageSubmitter(
    Direct2DVectorPage page, CadPrintJobSettings job, string jobName, nint devMode, double width, double height, Action onSubmitted,
    CancellationToken cancellationToken);

/// <summary>Shows a printer driver's settings for a DEVMODE; returns the one the user confirmed, or null when canceled.</summary>
internal delegate byte[]? CadPrinterDriverDialog(nint owner, string printer, byte[] devMode);

/// <summary>What the user confirmed in a printer driver's settings: its ticket (XML) and what the preview dialog shows of it.</summary>
internal sealed record CadPrinterDriverChoice(byte[] Ticket, PageMediaSize? MediaSize, PageOrientation? Orientation, int? Copies, int? Dpi);
