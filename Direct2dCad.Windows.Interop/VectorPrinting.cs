using Windows.Win32;
using Windows.Win32.Graphics.Direct2D;
using Windows.Win32.Graphics.Gdi;
using Windows.Win32.Graphics.Imaging;
using Windows.Win32.Graphics.Printing.PrintTicket;
using Windows.Win32.Storage.Xps.Printing;
using Windows.Win32.System.Com;

namespace Direct2dCad.Windows.Interop;

[System.Runtime.Versioning.SupportedOSPlatform("windows10.0")]
public static unsafe class VectorPrinting
{
    private static void PrintPage(nint device, nint commands, IPrintDocumentPackageTarget* target, float width, float height, float dpi)
    {
        if (device == 0 || commands == 0 || target is null || !float.IsFinite(width) || !float.IsFinite(height) || width <= 0 || height <= 0)
            throw new ArgumentOutOfRangeException(nameof(width));
        if (!float.IsFinite(dpi) || dpi <= 0)
            throw new ArgumentOutOfRangeException(nameof(dpi));
        var clsid = PInvoke.CLSID_WICImagingFactory; var iid = IWICImagingFactory.IID_Guid;
        IWICImagingFactory* wic = null; ID2D1PrintControl* control = null;
        try
        {
            PInvoke.CoCreateInstance(&clsid, null, CLSCTX.CLSCTX_INPROC_SERVER, &iid, (void**)&wic).ThrowOnFailure();
            D2D1_PRINT_CONTROL_PROPERTIES properties = new()
            {
                fontSubset = D2D1_PRINT_FONT_SUBSET_MODE.D2D1_PRINT_FONT_SUBSET_MODE_DEFAULT,
                rasterDPI = dpi,
                colorSpace = D2D1_COLOR_SPACE.D2D1_COLOR_SPACE_SRGB
            };
            ((ID2D1Device*)device)->CreatePrintControl(wic, target, &properties, &control);
            var added = false;
            try
            {
                control->AddPage((ID2D1CommandList*)commands, new() { width = width, height = height }, null, null, null);
                added = true;
            }
            finally
            {
                if (added)
                    control->Close().ThrowOnFailure();
                else
                    _ = control->Close();
            }
        }
        finally { if (control is not null) control->Release(); if (wic is not null) wic->Release(); }
    }
    public static void ExportXps(nint device, nint commands, string path, float width, float height)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        if (File.Exists(path)) throw new IOException("XPS output already exists.");
        using var managed = new XpsFileTarget(path);
        var target = NativeComWrappers.Create<IPrintDocumentPackageTarget>(managed);
        try { PrintPage(device, commands, target, width, height, 300); } finally { target->Release(); }
    }
    internal static IStream* CreatePrintTicket(string printer, nint devMode)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(printer);
        if (devMode == 0) return null;
        IStream* ticket = null;
        HPTPROVIDER provider = default;
        fixed (char* printerName = printer)
            PInvoke.PTOpenProvider(new(printerName), 1, &provider).ThrowOnFailure();
        try
        {
            PInvoke.CreateStreamOnHGlobal(default, true, &ticket).ThrowOnFailure();
            var mode = (DEVMODEW*)devMode;
            // The API consumes an opaque, driver-validated DEVMODE buffer. CsWin32's
            // metadata uses DEVMODEA*, but printing supplies the complete Unicode bytes.
            PInvoke.PTConvertDevModeToPrintTicket(provider,
                (uint)(mode->dmSize + mode->dmDriverExtra), (DEVMODEA*)mode,
                EPrintTicketScope.kPTJobScope, ticket).ThrowOnFailure();
            ticket->Seek(0, SeekOrigin.Begin, null);
            return ticket;
        }
        catch
        {
            if (ticket is not null) ticket->Release();
            throw;
        }
        finally
        {
            // Release the provider even on a conversion failure; do not mask that error.
            _ = PInvoke.PTCloseProvider(provider);
        }
    }
    /// <summary>
    /// How long <see cref="Submit"/> waits for a submitted job's final status by default. Spooling one recorded page
    /// takes seconds; a driver's own prompt (a save-as dialog) may take the user a while longer.
    /// </summary>
    public static readonly TimeSpan DefaultStatusTimeout = TimeSpan.FromMinutes(2);

    /// <summary>
    /// Prints the recorded page as a job on <paramref name="printer"/> with the driver settings in
    /// <paramref name="devMode"/>. Throws when the page could not be handed to the job, an
    /// <see cref="OperationCanceledException"/> when that was canceled (in a driver's prompt, say). Once it has been,
    /// <paramref name="onSubmitted"/> runs and the job's final status is awaited and returned: spooled (the print
    /// system reports the job's document package complete; not that the paper is out), canceled or failed, or
    /// <see cref="PrintJobOutcome.Unknown"/> when no final status arrived within <paramref name="statusTimeout"/>
    /// (<see cref="DefaultStatusTimeout"/> when null) or before <paramref name="cancellationToken"/> was canceled.
    /// </summary>
    public static PrintJobResult Submit(
        nint device, nint commands, string printer, string jobName, nint devMode, float width, float height, float dpi, Action? onSubmitted = null,
        TimeSpan? statusTimeout = null, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(printer);
        ArgumentNullException.ThrowIfNull(jobName);
        if (!float.IsFinite(dpi) || dpi <= 0)
            throw new ArgumentOutOfRangeException(nameof(dpi));
        var timeout = statusTimeout ?? DefaultStatusTimeout;
        ArgumentOutOfRangeException.ThrowIfLessThan(timeout, TimeSpan.Zero, nameof(statusTimeout));
        cancellationToken.ThrowIfCancellationRequested();
        // The job target calls its status event on the print system's own threads. A multithreaded apartment of
        // the job's own receives it directly whatever apartment the caller is in, and cannot deadlock with it.
        System.Runtime.ExceptionServices.ExceptionDispatchInfo? failure = null;
        PrintJobResult? result = null;
        var worker = new Thread(() =>
        {
            try
            {
                result = SubmitJob(
                    device, commands, printer, jobName, devMode, width, height, Math.Clamp(dpi, 72, 1200), onSubmitted, timeout, cancellationToken);
            }
            catch (Exception ex) { failure = System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(ex); }
        })
        {
            IsBackground = true,
            Name = "Direct2dCad vector print job"
        };
        worker.SetApartmentState(ApartmentState.MTA);
        worker.Start();
        worker.Join();
        failure?.Throw();
        return result!;
    }

    private static PrintJobResult SubmitJob(
        nint device, nint commands, string printer, string jobName, nint devMode, float width, float height, float dpi, Action? onSubmitted,
        TimeSpan statusTimeout, CancellationToken cancellationToken)
    {
        IStream* ticket = null; IPrintDocumentPackageTargetFactory* factory = null; IPrintDocumentPackageTarget* target = null;
        using var status = new PrintJobStatusSink();
        IConnectionPoint* connection = null; uint cookie = 0;
        try
        {
            try
            {
                fixed (char* printerName = printer, job = jobName)
                {
                    ticket = CreatePrintTicket(printer, devMode);
                    var clsid = typeof(PrintDocumentPackageTargetFactory).GUID; var iid = IPrintDocumentPackageTargetFactory.IID_Guid;
                    PInvoke.CoCreateInstance(&clsid, null, CLSCTX.CLSCTX_INPROC_SERVER, &iid, (void**)&factory).ThrowOnFailure();
                    factory->CreateDocumentPackageTargetForPrintJob(new(printerName), new(job), null, ticket, &target);
                    connection = AdviseStatus(target, status, &cookie);
                    try { PrintPage(device, commands, target, width, height, dpi); }
                    catch { _ = target->Cancel(); throw; }
                }
            }
            // A driver prompt the user canceled is a cancel, not a failure to report.
            catch (Exception ex) when (ex is not OperationCanceledException && PrintJobStatusSink.IsCancellation(ex.HResult))
            {
                throw new OperationCanceledException(ex.Message, ex);
            }
            onSubmitted?.Invoke();
            // Without the status event (it is optional) the closed print control is all there is to wait for.
            return connection is null ? new(PrintJobOutcome.Completed) : status.WaitForCompletion(statusTimeout, cancellationToken);
        }
        finally
        {
            if (connection is not null) { _ = connection->Unadvise(cookie); connection->Release(); }
            if (target is not null) target->Release(); if (factory is not null) factory->Release(); if (ticket is not null) ticket->Release();
        }
    }

    // Connects the status sink to the job target's IPrintDocumentPackageStatusEvent connection point, or returns null
    // when the target has none.
    private static IConnectionPoint* AdviseStatus(IPrintDocumentPackageTarget* target, PrintJobStatusSink status, uint* cookie)
    {
        var container = NativeComWrappers.TryQuery<IConnectionPointContainer>((IUnknown*)target);
        if (container is null)
            return null;
        IConnectionPoint* connection = null;
        try
        {
            var iid = IPrintDocumentPackageStatusEvent.IID_Guid;
            if (container->FindConnectionPoint(&iid, &connection).Failed || connection is null)
                return null;
            var sink = (IUnknown*)NativeComWrappers.Instance.GetOrCreateComInterfaceForObject(status, System.Runtime.InteropServices.CreateComInterfaceFlags.None);
            try
            {
                if (connection->Advise(sink, cookie).Succeeded)
                    return connection;
            }
            finally { sink->Release(); }
            connection->Release();
            return null;
        }
        finally { container->Release(); }
    }
}

/// <summary>A submitted print job's final status, as far as the print system reported it.</summary>
public enum PrintJobOutcome
{
    /// <summary>The print system reported the job's document package complete (spooled).</summary>
    Completed,
    /// <summary>The job was canceled in the print queue (or in a driver's prompt).</summary>
    Canceled,
    /// <summary>The print system reported the job failed.</summary>
    Failed,
    /// <summary>No final status arrived in time; the job may still print.</summary>
    Unknown
}

/// <summary>
/// A submitted print job's final status. <see cref="Failure"/> is the print system's error for a failed job, null when
/// it gave no reason.
/// </summary>
public sealed record PrintJobResult(PrintJobOutcome Outcome, Exception? Failure = null);
