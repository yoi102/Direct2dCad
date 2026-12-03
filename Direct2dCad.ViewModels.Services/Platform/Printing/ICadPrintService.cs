using Direct2dCad.Db;
using Direct2dCad.Db.Cad;
using Direct2dCad.Db.Geometry;
using Direct2dCad.Rendering;

namespace Direct2dCad.ViewModels.Services.Platform.Printing;

public interface ICadPrintService
{
    /// <summary>
    /// Shows the print preview and, when the user prints, hands the page to the print system. Completes once the page
    /// has been handed over (or the preview closed without printing): the busy indicator covers only that. The job's
    /// final status follows in <see cref="CadPrintResult.Completion"/>. Throws when the job could not be submitted, an
    /// <see cref="OperationCanceledException"/> when that was canceled.
    /// </summary>
    Task<CadPrintResult> PrintAsync(
        CadPrintRequest request,
        Action? onPrintStarted = null,
        Action<bool>? onBusyChanged = null,
        CancellationToken cancellationToken = default);
}

public enum CadPrintCompletionStatus
{
    /// <summary>The print system reported the job spooled (not that the paper is out).</summary>
    Completed,
    /// <summary>The job was canceled in the print queue.</summary>
    Cancelled,
    /// <summary>The print system reported the job failed.</summary>
    Failed,
    /// <summary>The job was submitted but no final status arrived in time; it may still print.</summary>
    Unknown
}

/// <summary>A submitted job's final status; <see cref="Error"/> is the print system's reason for a failure, if it gave one.</summary>
public sealed record CadPrintCompletion(CadPrintCompletionStatus Status, string? Error = null)
{
    public static async Task<CadPrintCompletion> ObserveAsync(Task writingCompletion)
    {
        try { await writingCompletion.ConfigureAwait(false); return new(CadPrintCompletionStatus.Completed); }
        catch (OperationCanceledException) { return new(CadPrintCompletionStatus.Cancelled); }
        catch (Exception ex) { return new(CadPrintCompletionStatus.Failed, ex.Message); }
    }
}

/// <summary>
/// What a print command did: nothing was submitted (the preview was closed without printing), or a job was handed to
/// the print system and <see cref="Completion"/> reports its final status (it completes and never faults).
/// </summary>
public sealed class CadPrintResult
{
    private CadPrintResult(Task<CadPrintCompletion>? completion) => Completion = completion;

    public static CadPrintResult NotSubmitted { get; } = new(null);

    public static CadPrintResult Submitted(Task<CadPrintCompletion> completion) =>
        new(completion ?? throw new ArgumentNullException(nameof(completion)));

    public bool IsSubmitted => Completion is not null;

    /// <summary>The submitted job's final status; null when nothing was submitted.</summary>
    public Task<CadPrintCompletion>? Completion { get; }
}

public sealed record CadPrintRequest(
    string DocumentName,
    CadDocument Document,
    CadRectD PaperBounds,
    LayoutId ActiveLayoutId,
    CadOleRenderCallback? OleDrawCallback = null)
{
    public bool IsModelSpace { get; init; }
    public CadRectD? CurrentViewBounds { get; init; }
}
