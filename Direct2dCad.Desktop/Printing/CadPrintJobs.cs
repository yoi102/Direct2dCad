using Direct2dCad.ViewModels.Services.Platform.Printing;

namespace Direct2dCad.Desktop.Printing;

/// <summary>
/// A print job as both desktop hosts run it, so that both report its outcome the same way: in two steps, once the page
/// is handed to the print system and once the job's final status is known.
/// </summary>
public static class CadPrintJobs
{
    /// <summary>
    /// Runs <paramref name="job"/> on a thread of its own (STA: OLE objects draw through it and the Direct2D print
    /// control needs it). The job records and submits the page, calls the action it is given once the page has been
    /// handed to the print system, and returns the job's final status. The returned task completes at that hand-over
    /// with a submitted <see cref="CadPrintResult"/> whose <see cref="CadPrintResult.Completion"/> follows the job; it
    /// is canceled when the job is canceled before the hand-over (by <paramref name="cancellationToken"/>, or in a
    /// driver's prompt) and faulted when the job fails before it.
    /// </summary>
    public static Task<CadPrintResult> StartAsync(Func<Action, CadPrintCompletion> job, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(job);
        var started = new TaskCompletionSource<CadPrintResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        var completion = new TaskCompletionSource<CadPrintCompletion>(TaskCreationOptions.RunContinuationsAsynchronously);
        void Submitted() => started.TrySetResult(CadPrintResult.Submitted(completion.Task));
        var thread = new Thread(() =>
        {
            CadPrintCompletion result;
            try
            {
                cancellationToken.ThrowIfCancellationRequested();
                result = job(Submitted);
            }
            // Before the hand-over nothing was submitted: a cancel is the command's cancel, a failure its error.
            catch (OperationCanceledException ex) when (!started.Task.IsCompleted)
            {
                started.TrySetCanceled(ex.CancellationToken);
                return;
            }
            catch (Exception ex) when (!started.Task.IsCompleted)
            {
                started.TrySetException(ex);
                return;
            }
            // After it the job is in the print system, and what happens to it is its outcome.
            catch (OperationCanceledException) { result = new(CadPrintCompletionStatus.Cancelled); }
            catch (Exception ex) { result = new(CadPrintCompletionStatus.Failed, ex.Message); }
            Submitted();
            completion.TrySetResult(result);
        })
        {
            IsBackground = true,
            Name = "Direct2dCad print job"
        };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        return started.Task;
    }
}
