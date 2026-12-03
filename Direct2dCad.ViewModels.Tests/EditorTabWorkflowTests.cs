using System.IO;
using Direct2dCad.Client.Common.Settings;
using Direct2dCad.Db;
using Direct2dCad.Db.Cad;
using Direct2dCad.Db.Cad.Settings;
using Direct2dCad.Db.Data.Entities;
using Direct2dCad.Db.Geometry;
using Direct2dCad.Lang.Strings;
using Direct2dCad.ViewModels.Enums;
using Direct2dCad.ViewModels.Services.Platform;
using Direct2dCad.ViewModels.Services.Platform.Notifications;
using Direct2dCad.ViewModels.Services.Platform.Printing;

namespace Direct2dCad.ViewModels.Tests;

public sealed class EditorTabWorkflowTests
{
    [Fact]
    public async Task EditsSaveAndUndoPastTheSavePointDriveTheDirtyState()
    {
        using var context = new CadToolboxTestContext();
        var dialogs = new RecordingDialogService();
        var writer = new RecordingDocumentWriter();
        using var tab = context.CreateEditorTab(dialogs, new RecordingFileDialogs(), writer);
        var path = Path.Combine(Path.GetTempPath(), "cad-tab-" + Guid.NewGuid() + ".d2cad");

        Assert.True(await tab.SaveToFileForWorkspaceToolAsync(path, default));
        Assert.False(tab.IsModified);
        Assert.Equal(path, tab.CurrentFilePath);

        tab.CadDocumentViewModel.CadEditor.AddLine(CadPointD.Origin, new CadPointD(10, 0));
        Assert.True(tab.IsModified);
        Assert.True(tab.UndoCommand.CanExecute(null));
        tab.UndoCommand.Execute(null);
        Assert.False(tab.IsModified);
        Assert.True(tab.RedoCommand.CanExecute(null));
        tab.RedoCommand.Execute(null);
        Assert.True(tab.IsModified);

        // Saving to the known path needs no file dialog.
        await tab.SaveFileCommand.ExecuteAsync(null);
        Assert.False(tab.IsModified);
        Assert.Equal(2, writer.Writes);
        Assert.True(await tab.ConfirmCloseAsync());
        Assert.Equal(0, dialogs.CloseRequests);
    }

    [Fact]
    public async Task ClosingAModifiedSavedDocumentAsksOnceAndSavesToItsOwnPath()
    {
        using var context = new CadToolboxTestContext();
        var dialogs = new RecordingDialogService { CloseResult = UnsavedDocumentDialogResult.Save };
        var files = new RecordingFileDialogs();
        var writer = new RecordingDocumentWriter();
        using var tab = context.CreateEditorTab(dialogs, files, writer);
        var path = Path.Combine(Path.GetTempPath(), "cad-tab-" + Guid.NewGuid() + ".d2cad");
        Assert.True(await tab.SaveToFileForWorkspaceToolAsync(path, default));
        tab.CadDocumentViewModel.CadEditor.AddLine(CadPointD.Origin, new CadPointD(10, 0));

        Assert.True(await tab.ConfirmCloseAsync());

        Assert.Equal(1, dialogs.CloseRequests);
        Assert.Equal(2, writer.Writes);
        Assert.False(tab.IsModified);
        Assert.Equal(path, tab.CurrentFilePath);
    }

    [Fact]
    public async Task SaveAsThatIsCancelledOrFailsKeepsTheDocumentDirty()
    {
        using var context = new CadToolboxTestContext();
        var dialogs = new RecordingDialogService();
        var files = new RecordingFileDialogs();
        var writer = new RecordingDocumentWriter();
        using var tab = context.CreateEditorTab(dialogs, files, writer);

        await tab.SaveAsFileCommand.ExecuteAsync(null);
        Assert.True(tab.IsModified);
        Assert.Equal(0, writer.Writes);
        Assert.Empty(dialogs.Errors);

        files.SavePath = Path.Combine(Path.GetTempPath(), "cad-tab-" + Guid.NewGuid() + ".d2cad");
        writer.Failure = new IOException("disk full");
        await tab.SaveAsFileCommand.ExecuteAsync(null);
        Assert.True(tab.IsModified);
        Assert.Empty(tab.CurrentFilePath);
        Assert.EndsWith("disk full", Assert.Single(dialogs.Errors));
        Assert.Equal(0, dialogs.OpenProgressCount);
    }

    [Fact]
    public void RenamingTheDocumentMarksItModifiedAndRefusesBadNames()
    {
        using var context = new CadToolboxTestContext();
        using var tab = context.CreateEditorTab(new RecordingDialogService(), new RecordingFileDialogs(), new RecordingDocumentWriter());
        tab.Load(CadDocument.Create("Plan"), Path.Combine(Path.GetTempPath(), "plan.d2cad"));
        Assert.False(tab.IsModified);

        Assert.True(tab.TryRenameDocument("  Plan  "));
        Assert.False(tab.IsModified);
        Assert.False(tab.TryRenameDocument("   "));
        Assert.False(tab.TryRenameDocument("a|b"));
        Assert.Equal("Plan", tab.DocumentName);

        Assert.True(tab.TryRenameDocument("Section"));
        Assert.Equal("Section", tab.DocumentName);
        Assert.Equal("Section", tab.Title);
        Assert.True(tab.IsModified);

        tab.CadDocumentViewModel.CadEditor.Document.SetCompatibilityReadOnly("Future sections");
        Assert.False(tab.TryRenameDocument("Elevation"));
        Assert.Equal("Section", tab.DocumentName);
    }

    [Fact]
    public async Task CreateBlockFromSelectionUsesTheDialogChoiceAndSelectsTheNewReference()
    {
        using var context = new CadToolboxTestContext();
        var dialogs = new RecordingDialogService();
        using var tab = context.CreateEditorTab(dialogs, new RecordingFileDialogs(), new RecordingDocumentWriter());
        var vm = tab.CadDocumentViewModel;
        var document = vm.CadEditor.Document;
        document.CreateBlockDefinition("Block 1", CadPointD.Origin);
        var line = document.AddLine(CadPointD.Origin, new CadPointD(10, 0));
        var circle = document.AddCircle(new CadPointD(20, 0), 5);
        vm.SelectEntities([line.Id, circle.Id]);
        context.Publish();
        Assert.True(tab.CreateBlockFromSelectionCommand.CanExecute(null));

        // Cancelling the dialog changes nothing.
        var history = vm.CadEditor.CreateDocumentHistorySnapshot();
        await tab.CreateBlockFromSelectionCommand.ExecuteAsync(null);
        Assert.True(vm.CadEditor.DocumentHistoryEquals(history));
        var request = Assert.Single(dialogs.CreateBlockRequests);
        Assert.Equal("Block 2", request.SuggestedName);
        Assert.Equal(2, request.SelectedEntityCount);
        Assert.Equal(new CadPointD(12.5, 0), request.SuggestedBasePoint);
        Assert.Contains("Block 1", request.UnavailableNames);

        dialogs.CreateBlockResult = new CreateBlockDialogResult("Door", new CadPointD(1, 2));
        await tab.CreateBlockFromSelectionCommand.ExecuteAsync(null);

        var reference = Assert.IsType<CadBlockReference>(document.GetEntity(Assert.Single(vm.CadEditor.Selection.EntityIds)));
        var block = document.GetBlock(reference.DefinitionBlockId);
        Assert.Equal("Door", block.Name);
        Assert.Equal(new CadPointD(1, 2), block.BasePoint);
        Assert.Equal(2, block.EntityIds.Count);

        tab.UndoCommand.Execute(null);
        Assert.False(document.Blocks.ContainsKey(reference.DefinitionBlockId));
        Assert.Equal(BlockId.ModelSpace, line.OwnerBlockId);
    }

    [Fact]
    public async Task CreateBlockWithATakenNameReportsTheErrorAndChangesNothing()
    {
        using var context = new CadToolboxTestContext();
        var dialogs = new RecordingDialogService { CreateBlockResult = new CreateBlockDialogResult("Taken", CadPointD.Origin) };
        using var tab = context.CreateEditorTab(dialogs, new RecordingFileDialogs(), new RecordingDocumentWriter());
        var vm = tab.CadDocumentViewModel;
        vm.CadEditor.Document.CreateBlockDefinition("Taken", CadPointD.Origin);
        var line = vm.CadEditor.Document.AddLine(CadPointD.Origin, new CadPointD(10, 0));
        vm.SelectEntities([line.Id]);
        var history = vm.CadEditor.CreateDocumentHistorySnapshot();

        await tab.CreateBlockFromSelectionCommand.ExecuteAsync(null);

        Assert.True(vm.CadEditor.DocumentHistoryEquals(history));
        Assert.Equal(BlockId.ModelSpace, line.OwnerBlockId);
        Assert.Equal(CadMessageLevel.Error, context.Platform.SnackbarMessages[^1].Level);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task PrintSubmitsAnIndependentSnapshotAndReportsTheOutcome(bool printed)
    {
        using var context = new CadToolboxTestContext();
        var dialogs = new RecordingDialogService();
        var printer = new RecordingPrintService { Result = printed };
        using var tab = context.CreateEditorTab(dialogs, new RecordingFileDialogs(), new RecordingDocumentWriter(), printer);
        tab.CadDocumentViewModel.SetViewportSize(800, 600);
        tab.CadDocumentViewModel.CadEditor.AddLine(CadPointD.Origin, new CadPointD(10, 0));

        await tab.PrintCommand.ExecuteAsync(null);

        var request = Assert.Single(printer.Requests);
        Assert.NotSame(tab.CadDocumentViewModel.CadEditor.Document, request.Document);
        Assert.Single(request.Document.Entities.Values);
        Assert.Equal(printed, context.Platform.SnackbarMessages.Any(message => Equals(message.Content, Strings.PrintSubmitted)));
        Assert.Empty(dialogs.Errors);
        Assert.Equal(0, dialogs.OpenProgressCount);
    }

    [Fact]
    public async Task APrintFailureIsShownAndTheProgressDialogIsClosed()
    {
        using var context = new CadToolboxTestContext();
        var dialogs = new RecordingDialogService();
        var printer = new RecordingPrintService { Failure = new InvalidOperationException("No printer") };
        using var tab = context.CreateEditorTab(dialogs, new RecordingFileDialogs(), new RecordingDocumentWriter(), printer);
        tab.CadDocumentViewModel.SetViewportSize(800, 600);

        await tab.PrintCommand.ExecuteAsync(null);

        Assert.EndsWith("No printer", Assert.Single(dialogs.Errors));
        Assert.Equal(0, dialogs.OpenProgressCount);
    }

    // A print canceled before anything was submitted (a driver's save prompt the user closed) is the user's choice:
    // the WPF job faulted with the cancel and the tab showed it in an error dialog.
    [Fact]
    public async Task APrintCanceledBeforeSubmittingIsReportedAsCanceledNotAsAnError()
    {
        using var context = new CadToolboxTestContext();
        var dialogs = new RecordingDialogService();
        var printer = new RecordingPrintService { Failure = new OperationCanceledException("The operation was canceled by the user.") };
        using var tab = context.CreateEditorTab(dialogs, new RecordingFileDialogs(), new RecordingDocumentWriter(), printer);
        tab.CadDocumentViewModel.SetViewportSize(800, 600);

        await tab.PrintCommand.ExecuteAsync(null);

        Assert.Empty(dialogs.Errors);
        Assert.Equal(0, dialogs.OpenProgressCount);
        Assert.Contains(context.Platform.SnackbarMessages, message => Equals(message.Content, Strings.PrintCancelled));
    }

    // Both hosts report a submitted job's outcome through the result, once, after "submitted": a queue cancel is a
    // print cancel (it showed the AI panel's "Cancelled"), a failure without a reason is said in the UI language (it
    // showed the print system's English fallback), and a job whose status never came is said to be unknown.
    [Theory]
    [InlineData(CadPrintCompletionStatus.Completed, null)]
    [InlineData(CadPrintCompletionStatus.Cancelled, null)]
    [InlineData(CadPrintCompletionStatus.Failed, null)]
    [InlineData(CadPrintCompletionStatus.Failed, "Out of paper")]
    [InlineData(CadPrintCompletionStatus.Unknown, null)]
    public async Task ASubmittedJobsOutcomeIsReportedOnceAfterTheSubmission(CadPrintCompletionStatus status, string? error)
    {
        using var context = new CadToolboxTestContext();
        var dialogs = new RecordingDialogService();
        var printer = new RecordingPrintService { Outcome = new(status, error) };
        using var tab = context.CreateEditorTab(dialogs, new RecordingFileDialogs(), new RecordingDocumentWriter(), printer);
        tab.CadDocumentViewModel.SetViewportSize(800, 600);

        await tab.PrintCommand.ExecuteAsync(null);

        var expected = status switch
        {
            CadPrintCompletionStatus.Completed => Strings.PrintCompleted,
            CadPrintCompletionStatus.Cancelled => Strings.PrintCancelled,
            CadPrintCompletionStatus.Unknown => Strings.PrintOutcomeUnknown,
            _ => error is null ? Strings.PrintFailedNoReason : $"{Strings.PrintFailed}: {error}"
        };
        var messages = context.Platform.SnackbarMessages.Select(message => message.Content as string)
            .SkipWhile(message => message != Strings.PrintStarted).ToList();
        Assert.Equal(new string?[] { Strings.PrintStarted, Strings.PrintSubmitted, expected }, messages);
        Assert.DoesNotContain(Strings.AiCancelled, messages);
        Assert.Empty(dialogs.Errors);
    }

    [Fact]
    public void ToolbarViewSettingsAreUndoableDocumentEdits()
    {
        using var context = new CadToolboxTestContext();
        using var tab = context.CreateEditorTab(new RecordingDialogService(), new RecordingFileDialogs(), new RecordingDocumentWriter());
        var document = tab.CadDocumentViewModel.CadEditor.Document;
        var gridType = tab.ViewModelCadGridType == ViewModelCadGridType.Lines ? ViewModelCadGridType.Dots : ViewModelCadGridType.Lines;

        tab.ViewModelCadGridType = gridType;
        tab.ViewModelCadOriginSize = 30;
        tab.ViewModelCadOriginX = 12;

        Assert.Equal((CadGridType)gridType, document.ViewSettings.Grid.Type);
        Assert.Equal(30, document.ViewSettings.Origin.Size);
        Assert.Equal(12, document.ViewSettings.Origin.Position.X);

        tab.UndoCommand.Execute(null);
        tab.UndoCommand.Execute(null);
        tab.UndoCommand.Execute(null);
        Assert.NotEqual((CadGridType)gridType, document.ViewSettings.Grid.Type);
        Assert.NotEqual(gridType, tab.ViewModelCadGridType);
        Assert.Equal(18, tab.ViewModelCadOriginSize);
        Assert.Equal(0, tab.ViewModelCadOriginX);
    }

    [Theory]
    [InlineData("size")]
    [InlineData("stroke")]
    [InlineData("color")]
    public void InvalidOriginToolbarInputLeavesTheDocumentUnchanged(string field)
    {
        using var context = new CadToolboxTestContext();
        using var tab = context.CreateEditorTab(new RecordingDialogService(), new RecordingFileDialogs(), new RecordingDocumentWriter());
        var origin = tab.CadDocumentViewModel.CadEditor.Document.ViewSettings.Origin;
        var (size, stroke, color) = (origin.Size, origin.StrokeWidth, origin.Color);
        var history = tab.CadDocumentViewModel.CadEditor.CreateDocumentHistorySnapshot();

        switch (field)
        {
            case "size": tab.ViewModelCadOriginSize = -4; break;
            case "stroke": tab.ViewModelCadOriginStrokeWidth = double.NaN; break;
            case "color": tab.ViewModelCadOriginColorText = "not a colour"; break;
        }

        Assert.True(tab.CadDocumentViewModel.CadEditor.DocumentHistoryEquals(history));
        Assert.Equal(size, origin.Size);
        Assert.Equal(stroke, origin.StrokeWidth);
        Assert.Equal(color, origin.Color);
    }

    [Fact]
    public void ToolbarUserSettingsAreSavedAndAnIncompleteColourIsNotSaved()
    {
        using var context = new CadToolboxTestContext();
        var settings = new RecordingSettingsStore();
        using var tab = CreateTab(context, settings);

        tab.IsAntialiasingEnabled = !tab.IsAntialiasingEnabled;
        var saved = Assert.Single(settings.Saved);
        Assert.Equal(tab.IsAntialiasingEnabled, saved.Rendering.IsAntialiasingEnabled);

        tab.SelectedEntityColorText = "#12";
        Assert.Single(settings.Saved);

        tab.SelectedEntityColorText = "#FF102030";
        Assert.Equal(CadColor.FromArgb(0xFF, 0x10, 0x20, 0x30), settings.Saved[^1].Interaction.SelectedEntityStrokeColor);
    }

    [Fact]
    public void RadialMenuActionsRunTheMatchingCommands()
    {
        using var context = new CadToolboxTestContext();
        using var tab = context.CreateEditorTab(new RecordingDialogService(), new RecordingFileDialogs(), new RecordingDocumentWriter());
        var vm = tab.CadDocumentViewModel;
        vm.SetViewportSize(800, 600);
        var line = vm.CadEditor.Document.GetEntity(vm.CadEditor.AddLine(CadPointD.Origin, new CadPointD(10, 0)));
        context.Publish();

        tab.ExecuteRadialMenuActionCommand.Execute(CadRadialMenuAction.Line);
        Assert.Equal(CadCanvasToolMode.Line, vm.CadCanvasToolMode);
        Assert.Equal(CadCanvasToolMode.Line, tab.CadCanvasToolMode);
        tab.ExecuteRadialMenuActionCommand.Execute(CadRadialMenuAction.CancelCurrentInteraction);

        tab.ExecuteRadialMenuActionCommand.Execute(CadRadialMenuAction.SelectAll);
        context.Publish();
        Assert.Equal([line.Id], vm.CadEditor.Selection.EntityIds);
        tab.ExecuteRadialMenuActionCommand.Execute(CadRadialMenuAction.CopySelection);
        tab.ExecuteRadialMenuActionCommand.Execute(CadRadialMenuAction.DeleteSelection);
        Assert.True(line.IsErased);
        tab.ExecuteRadialMenuActionCommand.Execute(CadRadialMenuAction.Undo);
        Assert.False(line.IsErased);
        tab.ExecuteRadialMenuActionCommand.Execute(CadRadialMenuAction.Redo);
        Assert.True(line.IsErased);
        tab.ExecuteRadialMenuActionCommand.Execute(CadRadialMenuAction.Paste);
        Assert.True(vm.IsPastePreviewActive);
        tab.ExecuteRadialMenuActionCommand.Execute(CadRadialMenuAction.CancelCurrentInteraction);
        Assert.False(vm.IsPastePreviewActive);

        // An unknown tool name is ignored rather than switching tools.
        tab.SetCadCanvasToolModeCommand.Execute("NoSuchTool");
        Assert.Equal(CadCanvasToolMode.Select, vm.CadCanvasToolMode);
    }

    [Fact]
    public void DisposingTheTabDoesNotOverwritePersistedUserSettingsAndDisposesTheDocument()
    {
        using var context = new CadToolboxTestContext();
        var settings = new RecordingSettingsStore();
        var tab = CreateTab(context, settings);
        settings.Initial.General.IsDarkTheme = true;

        tab.Dispose();
        tab.Dispose();

        Assert.True(tab.CadDocumentViewModel.IsDisposed);
        Assert.Empty(settings.Saved);
        Assert.True(settings.Initial.General.IsDarkTheme);
        Assert.False(tab.PrintCommand.CanExecute(null));
    }

    private static EditorTabViewModel CreateTab(CadToolboxTestContext context, RecordingSettingsStore settings) =>
        new(context.Document, settings, new RecordingWorkspaceStore(), null!, new RecordingFileDialogs(), new RecordingDialogService(),
            context.GetService<ISnackbarService>(), null!,
            context.GetService<MessagePipe.ISubscriber<Services.Events.CadDocumentViewSettingsChangedMessage>>(),
            context.GetService<MessagePipe.ISubscriber<Services.Events.CadSelectionFilterChangedMessage>>(),
            context.GetService<MessagePipe.ISubscriber<Services.Events.CadDocumentInteractionStateChangedMessage>>(),
            context.GetService<MessagePipe.IPublisher<Services.Events.EditorTabDocumentSummaryChangedMessage>>(),
            new RecordingDocumentWriter());

    private sealed class RecordingPrintService : ICadPrintService
    {
        public bool Result { get; set; } = true;
        public CadPrintCompletion Outcome { get; set; } = new(CadPrintCompletionStatus.Completed);
        public Exception? Failure { get; set; }
        public List<CadPrintRequest> Requests { get; } = [];

        public Task<CadPrintResult> PrintAsync(CadPrintRequest request, Action? onPrintStarted = null, Action<bool>? onBusyChanged = null,
            CancellationToken cancellationToken = default)
        {
            Requests.Add(request);
            onBusyChanged?.Invoke(true);
            if (Failure is not null)
                return Task.FromException<CadPrintResult>(Failure);
            onPrintStarted?.Invoke();
            onBusyChanged?.Invoke(false);
            return Task.FromResult(Result ? CadPrintResult.Submitted(Task.FromResult(Outcome)) : CadPrintResult.NotSubmitted);
        }
    }
}
