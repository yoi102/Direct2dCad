using Direct2dCad.IO;
using Direct2dCad.Lang;
using Direct2dCad.ViewModels.Services.Platform;
using Direct2dCad.ViewModels.Services.Platform.Notifications;

namespace Direct2dCad.ViewModels.Localization;

/// <summary>What the user was doing when an operation failed; it picks the dialog title and the advice.</summary>
internal enum CadFailedOperation
{
    SaveDrawing,
    SaveCopy,
    OpenDrawing,
    ImportDxf,
    ExportDxf,
    ExportSvg,
    ExportPdf,
    ExportPng,
    Print,
    InsertImage,
    PasteImage,
    SaveUserSettings,
    SaveWorkspaceSettings,
    ConfigureMcp,
    ShowMessage
}

/// <summary>
/// Turns an exception into a localized sentence that says what failed and what to do, followed by the technical
/// detail on its own line. Engine messages are English and stay as the detail only.
/// </summary>
internal static class CadErrorMessages
{
    public static string Title(CadFailedOperation operation) => CadUiText.Get(operation switch
    {
        CadFailedOperation.SaveDrawing => LangKeys.L10nErrorSaveTitle,
        CadFailedOperation.SaveCopy => LangKeys.SaveAs,
        CadFailedOperation.OpenDrawing => LangKeys.L10nErrorOpenTitle,
        CadFailedOperation.ImportDxf => LangKeys.ImportDxf,
        CadFailedOperation.ExportDxf => LangKeys.ExportDxf,
        CadFailedOperation.ExportSvg => LangKeys.ExportSvg,
        CadFailedOperation.ExportPdf => LangKeys.ExportPdf,
        CadFailedOperation.ExportPng => LangKeys.ExportPng,
        CadFailedOperation.Print => LangKeys.PrintFailed,
        CadFailedOperation.InsertImage => LangKeys.L10nErrorInsertImageTitle,
        CadFailedOperation.PasteImage => LangKeys.L10nErrorPasteImageTitle,
        CadFailedOperation.SaveWorkspaceSettings => LangKeys.L10nErrorWorkspaceSettingsTitle,
        _ => LangKeys.L10nErrorUserSettingsTitle
    });

    /// <summary>The advice sentence, then a "Details:" line with the exception text when it adds anything.</summary>
    public static string Describe(CadFailedOperation operation, Exception exception)
    {
        ArgumentNullException.ThrowIfNull(exception);
        var sentence = CadUiText.Get(SentenceKey(operation, exception));
        var detail = Detail(exception);
        return string.IsNullOrWhiteSpace(detail) || detail == sentence
            ? sentence
            : sentence + Environment.NewLine + Environment.NewLine + CadUiText.Format(LangKeys.L10nErrorDetailFormat, detail);
    }

    public static Task ShowAsync(IDialogService dialogs, CadFailedOperation operation, Exception exception)
    {
        // The running log (CadDiagnosticLog) keeps what the dialog only shows once, with the full exception.
        System.Diagnostics.Trace.TraceError($"{operation} failed: {exception}");
        return dialogs.ShowOrReplaceMessageDialogAsync(Describe(operation, exception), Title(operation));
    }

    private static bool Reads(CadFailedOperation operation) =>
        operation is CadFailedOperation.OpenDrawing or CadFailedOperation.ImportDxf or CadFailedOperation.InsertImage or CadFailedOperation.PasteImage;

    private static string SentenceKey(CadFailedOperation operation, Exception exception)
    {
        // A save conflict is an IOException too; it has its own advice.
        if (Find<CadFileConflictException>(exception) is not null) return LangKeys.L10nErrorFileConflict;
        if (Reads(operation) && Find<InvalidDataException>(exception) is not null)
            return operation == CadFailedOperation.ImportDxf ? LangKeys.L10nErrorInvalidDxf
                : operation == CadFailedOperation.OpenDrawing ? LangKeys.L10nErrorInvalidDrawing : OperationKey(operation);
        if (exception is UnauthorizedAccessException)
            return Reads(operation) ? LangKeys.L10nErrorReadAccessDenied : LangKeys.L10nErrorWriteAccessDenied;
        if (exception is IOException and not (FileNotFoundException or DirectoryNotFoundException or EndOfStreamException))
            return Reads(operation) ? LangKeys.L10nErrorReadFile : LangKeys.L10nErrorWriteFile;
        return OperationKey(operation);
    }

    private static string OperationKey(CadFailedOperation operation) => operation switch
    {
        CadFailedOperation.SaveDrawing => LangKeys.L10nErrorSaveDrawing,
        CadFailedOperation.SaveCopy => LangKeys.L10nErrorSaveCopy,
        CadFailedOperation.OpenDrawing => LangKeys.L10nErrorOpenDrawing,
        CadFailedOperation.ImportDxf => LangKeys.L10nErrorImportDxf,
        CadFailedOperation.ExportDxf => LangKeys.L10nErrorExportDxf,
        // The title names the format; the DXF sentence told SVG, PDF and PNG users that a DXF file failed.
        CadFailedOperation.ExportSvg or CadFailedOperation.ExportPdf or CadFailedOperation.ExportPng => LangKeys.L10nErrorExportFile,
        CadFailedOperation.Print => LangKeys.L10nErrorPrint,
        CadFailedOperation.InsertImage => LangKeys.L10nErrorInsertImage,
        CadFailedOperation.PasteImage => LangKeys.L10nErrorPasteImage,
        CadFailedOperation.SaveUserSettings => LangKeys.L10nErrorSaveUserSettings,
        CadFailedOperation.SaveWorkspaceSettings => LangKeys.L10nErrorSaveWorkspaceSettings,
        CadFailedOperation.ConfigureMcp => LangKeys.L10nErrorMcpConfigure,
        _ => LangKeys.L10nErrorMessageNotShown
    };

    /// <summary>
    /// A serializer wraps the reader's own <see cref="InvalidDataException"/> in a generic "failed to deserialize"
    /// exception, so the innermost one says what is wrong.
    /// </summary>
    private static string Detail(Exception exception) =>
        (Find<InvalidDataException>(exception) ?? exception).Message.Trim();

    private static T? Find<T>(Exception exception) where T : Exception
    {
        T? found = null;
        for (var current = exception; current is not null; current = current.InnerException)
            if (current is T match) found = match;
        return found;
    }
}

/// <summary>Observes tasks nobody awaits, so a failure is logged instead of vanishing.</summary>
internal static class CadTaskObserver
{
    /// <summary>
    /// Calls <paramref name="report"/> when <paramref name="task"/> faults; cancellation is not a failure. The report
    /// runs on the synchronization context that called this method, when there is one, so it can touch UI state.
    /// </summary>
    public static void Observe(Task? task, Action<Exception> report)
    {
        ArgumentNullException.ThrowIfNull(report);
        if (task is null || task.IsCompletedSuccessfully || task.IsCanceled) return;
        var scheduler = SynchronizationContext.Current is null ? TaskScheduler.Default : TaskScheduler.FromCurrentSynchronizationContext();
        task.ContinueWith(static (faulted, state) =>
        {
            var exception = faulted.Exception!.InnerExceptions.Count == 1 ? faulted.Exception.InnerException! : faulted.Exception;
            try { ((Action<Exception>)state!)(exception); }
            catch (Exception reportFailure)
            {
                System.Diagnostics.Trace.TraceError($"Reporting a background failure failed: {reportFailure}{Environment.NewLine}Original failure: {exception}");
            }
        }, report, CancellationToken.None, TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously, scheduler);
    }

    /// <summary>Logs a failure to the Messages panel through the snackbar, which records errors there.</summary>
    public static Action<Exception> LogTo(ISnackbarService snackbar, CadFailedOperation operation) =>
        exception => snackbar.Enqueue(CadErrorMessages.Describe(operation, exception), neverConsiderToBeDuplicate: true,
            level: CadMessageLevel.Error);
}
