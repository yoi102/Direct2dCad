using System.Runtime.InteropServices;
using Direct2dCad.Windows.Interop;
using Windows.Win32.Foundation;
using Windows.Win32.Storage.Xps.Printing;
using Windows.Win32.System.Com;

namespace Direct2dCad.Windows.IntegrationTests;

/// <summary>
/// VectorPrinting.Submit connects a PrintJobStatusSink to the print job's IPrintDocumentPackageStatusEvent connection
/// point and waits for the job's final status, so a job the print system fails or cancels after the page was handed
/// over is reported instead of lost. These tests call the sink through its COM interface as the print system does;
/// no print job is created.
/// </summary>
[Trait("Category", "WindowsIntegration")]
public sealed unsafe class PrintJobStatusTests
{
    // PrintDocumentPackageCompletion: 1 completed, 2 canceled, 3 failed. A job canceled in the queue may also arrive as
    // a failure with ERROR_CANCELLED or E_ABORT, which was reported as an error; a failure without a reason came with
    // English text ("The print job failed."), which the hosts now say in the UI language.
    [Theory]
    [InlineData(1, 0, PrintJobOutcome.Completed, null)]
    [InlineData(2, 0, PrintJobOutcome.Canceled, null)]
    [InlineData(3, unchecked((int)0x80070005), PrintJobOutcome.Failed, typeof(UnauthorizedAccessException))]
    [InlineData(3, 0, PrintJobOutcome.Failed, null)]
    [InlineData(3, unchecked((int)0x800704C7), PrintJobOutcome.Canceled, null)]
    [InlineData(3, unchecked((int)0x80004004), PrintJobOutcome.Canceled, null)]
    [System.Runtime.Versioning.SupportedOSPlatform("windows10.0")]
    public void StatusSinkWaitsForTheJobsFinalStatusAndReportsIt(int completion, int status, PrintJobOutcome expected, Type? failure)
    {
        using var sink = new PrintJobStatusSink();
        var unknown = (IUnknown*)NativeComWrappers.Instance.GetOrCreateComInterfaceForObject(sink, CreateComInterfaceFlags.None);
        var events = NativeComWrappers.Query<IPrintDocumentPackageStatusEvent>(unknown);
        try
        {
            // Progress while the job spools is not the end of it.
            var progress = new PrintDocumentPackageStatus { JobId = 7, CurrentPage = 1, Completion = PrintDocumentPackageCompletion.PrintDocumentPackageCompletion_InProgress };
            events->PackageStatusUpdated(&progress);
            Assert.False(sink.IsFinished);

            var final = new PrintDocumentPackageStatus { JobId = 7, Completion = (PrintDocumentPackageCompletion)completion, PackageStatus = (HRESULT)status };
            events->PackageStatusUpdated(&final);
            Assert.True(sink.IsFinished);
            // A later report does not replace the final one.
            var late = new PrintDocumentPackageStatus { JobId = 7, Completion = PrintDocumentPackageCompletion.PrintDocumentPackageCompletion_Completed };
            events->PackageStatusUpdated(&late);

            var result = sink.WaitForCompletion(TimeSpan.FromSeconds(10), CancellationToken.None);
            Assert.Equal(expected, result.Outcome);
            if (failure is null)
                Assert.Null(result.Failure);
            else
                Assert.IsType(failure, result.Failure, exactMatch: false);
        }
        finally
        {
            events->Release();
            unknown->Release();
        }
    }

    // The wait for the job's final status had no limit: a status that never arrived (a spooler restart, a driver that
    // never raises it, a save prompt nobody answers) held the Avalonia window's busy overlay, the AI request, and WPF's
    // job thread with its page for good. It now ends at its timeout or when the caller cancels, and the job is
    // reported as submitted with an unknown outcome.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    [System.Runtime.Versioning.SupportedOSPlatform("windows10.0")]
    public void StatusWaitEndsAtItsTimeoutOrCancelWhenNoFinalStatusArrives(bool cancel)
    {
        using var sink = new PrintJobStatusSink();
        var unknown = (IUnknown*)NativeComWrappers.Instance.GetOrCreateComInterfaceForObject(sink, CreateComInterfaceFlags.None);
        var events = NativeComWrappers.Query<IPrintDocumentPackageStatusEvent>(unknown);
        using var cancellation = new CancellationTokenSource();
        PrintJobResult? result = null;
        var timeout = cancel ? TimeSpan.FromHours(1) : TimeSpan.FromMilliseconds(200);
        var waiting = new Thread(() => result = sink.WaitForCompletion(timeout, cancellation.Token)) { IsBackground = true };
        try
        {
            var progress = new PrintDocumentPackageStatus { JobId = 7, CurrentPage = 1, Completion = PrintDocumentPackageCompletion.PrintDocumentPackageCompletion_InProgress };
            events->PackageStatusUpdated(&progress);
            waiting.Start();
            if (cancel)
            {
                Thread.Sleep(100);
                cancellation.Cancel();
            }

            Assert.True(waiting.Join(TimeSpan.FromSeconds(10)), "The wait for the job's final status did not end.");
            Assert.Equal(PrintJobOutcome.Unknown, result?.Outcome);
            Assert.False(sink.IsFinished);
        }
        finally
        {
            // Never leave a waiting thread behind, whatever the wait did.
            var final = new PrintDocumentPackageStatus { JobId = 7, Completion = PrintDocumentPackageCompletion.PrintDocumentPackageCompletion_Completed };
            events->PackageStatusUpdated(&final);
            if (waiting.IsAlive)
                waiting.Join(TimeSpan.FromSeconds(10));
            events->Release();
            unknown->Release();
        }
    }

    // The event derives from IDispatch, whose slots CsWin32 leaves empty: a caller that asks for type information
    // must get an answer, not a call through a null pointer.
    [Fact]
    [System.Runtime.Versioning.SupportedOSPlatform("windows10.0")]
    public void StatusSinkAnswersItsIDispatchSlots()
    {
        using var sink = new PrintJobStatusSink();
        var unknown = (IUnknown*)NativeComWrappers.Instance.GetOrCreateComInterfaceForObject(sink, CreateComInterfaceFlags.None);
        var dispatch = NativeComWrappers.Query<IDispatch>(unknown);
        try
        {
            var vtable = *(nint**)dispatch;
            for (var slot = 0; slot < 8; slot++)
                Assert.NotEqual(0, vtable[slot]);
            uint count = 99;
            Assert.Equal(0, ((delegate* unmanaged[Stdcall]<IDispatch*, uint*, HRESULT>)vtable[3])(dispatch, &count).Value);
            Assert.Equal(0u, count);
            void* typeInfo = (void*)1;
            Assert.True(((delegate* unmanaged[Stdcall]<IDispatch*, uint, uint, void**, HRESULT>)vtable[4])(dispatch, 0, 0, &typeInfo).Failed);
            Assert.True(typeInfo is null);
        }
        finally
        {
            dispatch->Release();
            unknown->Release();
        }
    }

    [Fact]
    [System.Runtime.Versioning.SupportedOSPlatform("windows10.0")]
    public void StatusSinkToleratesLateCallbackAfterDispose()
    {
        var sink = new PrintJobStatusSink();
        var unknown = (IUnknown*)NativeComWrappers.Instance.GetOrCreateComInterfaceForObject(sink, CreateComInterfaceFlags.None);
        var events = NativeComWrappers.Query<IPrintDocumentPackageStatusEvent>(unknown);
        try
        {
            Assert.Equal(PrintJobOutcome.Unknown, sink.WaitForCompletion(TimeSpan.Zero, CancellationToken.None).Outcome);
            sink.Dispose();
            var late = new PrintDocumentPackageStatus { JobId = 9, Completion = PrintDocumentPackageCompletion.PrintDocumentPackageCompletion_Completed };
            events->PackageStatusUpdated(&late);
            Assert.True(sink.IsFinished);
            Assert.Equal(PrintJobOutcome.Completed, sink.WaitForCompletion(TimeSpan.Zero, CancellationToken.None).Outcome);
        }
        finally
        {
            events->Release();
            unknown->Release();
        }
    }
}
