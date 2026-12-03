using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Windows.Win32.Foundation;
using Windows.Win32.Storage.Xps.Printing;
using Windows.Win32.System.Com;
using Windows.Win32.System.Variant;

namespace Direct2dCad.Windows.Interop;

/// <summary>
/// Receives a print job's document package status (IPrintDocumentPackageStatusEvent, the event the print job target
/// raises through its connection point) and records the final one: completed, canceled or failed. The print
/// system may call it on any thread.
/// </summary>
[System.Runtime.Versioning.SupportedOSPlatform("windows8.0")]
internal sealed unsafe class PrintJobStatusSink : IPrintDocumentPackageStatusEvent.Interface, IDisposable
{
    private const int NotImplemented = unchecked((int)0x80004001);
    private readonly ManualResetEvent _finished = new(false);
    private PrintDocumentPackageCompletion _completion;
    private HRESULT _status;

    /// <summary>The event's vtable: CsWin32 fills only PackageStatusUpdated, so the IDispatch slots are added here.</summary>
    internal static nint CreateVTable()
    {
        var generated = (nint*)VTableOf<IPrintDocumentPackageStatusEvent>();
        var vtable = (nint*)RuntimeHelpers.AllocateTypeAssociatedMemory(typeof(PrintJobStatusSink), sizeof(nint) * 8);
        for (var slot = 0; slot < 8; slot++)
            vtable[slot] = generated[slot];
        vtable[3] = (nint)(delegate* unmanaged[Stdcall]<void*, uint*, HRESULT>)&GetTypeInfoCount;
        vtable[4] = (nint)(delegate* unmanaged[Stdcall]<void*, uint, uint, void**, HRESULT>)&GetTypeInfo;
        vtable[5] = (nint)(delegate* unmanaged[Stdcall]<void*, Guid*, void*, uint, uint, int*, HRESULT>)&GetIDsOfNames;
        vtable[6] = (nint)(delegate* unmanaged[Stdcall]<void*, int, Guid*, uint, DISPATCH_FLAGS, DISPPARAMS*, VARIANT*, EXCEPINFO*, uint*, HRESULT>)&Invoke;
        return (nint)vtable;
    }

    private static IUnknown.Vtbl* VTableOf<T>() where T : unmanaged, global::Windows.Win32.IVTable => T.VTable;

    public HRESULT PackageStatusUpdated(PrintDocumentPackageStatus* packageStatus)
    {
        if (packageStatus is null)
            return (HRESULT)unchecked((int)0x80004003);
        if (packageStatus->Completion != PrintDocumentPackageCompletion.PrintDocumentPackageCompletion_InProgress && !_finished.WaitOne(0))
        {
            _completion = packageStatus->Completion;
            _status = packageStatus->PackageStatus;
            _finished.Set();
        }
        return (HRESULT)0;
    }

    /// <summary>Whether the job's final status has arrived.</summary>
    internal bool IsFinished => _finished.WaitOne(0);

    /// <summary>
    /// Waits for the job's final status, at most <paramref name="timeout"/> and only until
    /// <paramref name="cancellationToken"/> is canceled: a status that never arrives (a spooler restart, a driver that
    /// does not raise the event, a prompt nobody answers) must not hold the caller for good. The job is then
    /// <see cref="PrintJobOutcome.Unknown"/>; it stays in the print system either way.
    /// </summary>
    public PrintJobResult WaitForCompletion(TimeSpan timeout, CancellationToken cancellationToken)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(timeout, TimeSpan.Zero);
        WaitHandle[] handles = cancellationToken.CanBeCanceled ? [_finished, cancellationToken.WaitHandle] : [_finished];
        // WaitAny reports the lowest signalled index, so a status that has arrived wins over a cancellation.
        return WaitHandle.WaitAny(handles, timeout) == 0 ? ToResult(_completion, _status) : new(PrintJobOutcome.Unknown);
    }

    internal static PrintJobResult ToResult(PrintDocumentPackageCompletion completion, HRESULT status)
    {
        if (completion == PrintDocumentPackageCompletion.PrintDocumentPackageCompletion_Completed && status.Succeeded)
            return new(PrintJobOutcome.Completed);
        // A job canceled in the print queue (or in a driver's prompt) may also arrive as a failure with a cancel code.
        if (completion == PrintDocumentPackageCompletion.PrintDocumentPackageCompletion_Canceled || IsCancellation(status.Value))
            return new(PrintJobOutcome.Canceled);
        // The system's message for the job's HRESULT (out of paper, access denied...) when it has one; without one the
        // host says so in its own language.
        return new(PrintJobOutcome.Failed, status.Failed ? Marshal.GetExceptionForHR(status.Value) : null);
    }

    /// <summary>Whether an HRESULT says the user or the print system canceled the work (ERROR_CANCELLED, E_ABORT).</summary>
    internal static bool IsCancellation(int hresult) =>
        hresult is unchecked((int)0x800704C7) or unchecked((int)0x80004004);

    public void Dispose() => _finished.Dispose();

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
    private static HRESULT GetTypeInfoCount(void* self, uint* count)
    {
        if (count is null)
            return (HRESULT)unchecked((int)0x80004003);
        *count = 0;
        return (HRESULT)0;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
    private static HRESULT GetTypeInfo(void* self, uint index, uint locale, void** typeInfo)
    {
        if (typeInfo is not null)
            *typeInfo = null;
        return (HRESULT)NotImplemented;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
    private static HRESULT GetIDsOfNames(void* self, Guid* iid, void* names, uint count, uint locale, int* ids) => (HRESULT)NotImplemented;

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
    private static HRESULT Invoke(
        void* self, int member, Guid* iid, uint locale, DISPATCH_FLAGS flags, DISPPARAMS* parameters, VARIANT* result, EXCEPINFO* exception,
        uint* argumentError) => (HRESULT)NotImplemented;
}
