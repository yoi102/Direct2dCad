using System.IO;
using Direct2dCad.Db.Cad;
using Direct2dCad.Db.Data.Entities;
using Direct2dCad.Db.Geometry;
using Direct2dCad.IO;
using Direct2dCad.ViewModels.Services.Platform;
using Direct2dCad.ViewModels.Services.Platform.Printing;

namespace Direct2dCad.ViewModels.Tests;

public sealed class CadToolWorkspaceBehaviorTests
{
    [Fact]
    public async Task OpeningAFileCreatesAnActiveTabAndOpeningItAgainReusesIt()
    {
        var path = await WriteDrawingAsync("Opened");
        try
        {
            using var context = new MainWindowTestContext();
            var workspace = context.CreateToolWorkspace();

            var opened = await workspace.OpenDocumentAsync(path, default);

            Assert.True(opened.IsActive);
            Assert.Equal(Path.GetFullPath(path), opened.FilePath);
            Assert.Equal("Opened", opened.Name);
            Assert.False(opened.IsModified);
            var tab = Assert.IsType<EditorTabViewModel>(opened.Host);
            Assert.IsType<CadLine>(Assert.Single(tab.CadDocumentViewModel.CadEditor.Document.Entities.Values));
            Assert.Same(tab, context.ActiveEditor.Current);
            Assert.Equal(0, context.Dialogs.OpenProgressCount);

            context.AddDocument("Other");
            var again = await workspace.OpenDocumentAsync(path.ToUpperInvariant(), default);
            Assert.Same(tab, again.Host);
            Assert.True(again.IsActive);
            Assert.Equal(2, workspace.GetDocuments().Count);
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public async Task OpeningAMissingFileFailsWithoutLeavingATabOrAProgressDialog()
    {
        using var context = new MainWindowTestContext();
        var workspace = context.CreateToolWorkspace();
        var missing = Path.Combine(Path.GetTempPath(), "cad-missing-" + Guid.NewGuid() + ".d2cad");

        await Assert.ThrowsAnyAsync<Exception>(() => workspace.OpenDocumentAsync(missing, default));

        Assert.Empty(workspace.GetDocuments());
        Assert.Equal(0, context.Dialogs.OpenProgressCount);
        await Assert.ThrowsAsync<ArgumentException>(() => workspace.OpenDocumentAsync(" ", default));
    }

    [Fact]
    public async Task ActivationAndClosingKeepTheActiveDocumentConsistent()
    {
        using var context = new MainWindowTestContext();
        var workspace = context.CreateToolWorkspace();
        var first = workspace.CreateDocument("First");
        var second = workspace.CreateDocument("Second");
        Assert.Equal(second.DocumentId, workspace.GetActiveDocument()!.DocumentId);

        Assert.True(workspace.ActivateDocument(first.DocumentId));
        Assert.Equal(first.DocumentId, workspace.GetActiveDocument()!.DocumentId);
        Assert.Same(first.Host, context.ActiveEditor.Current);
        Assert.False(workspace.GetRequiredDocument(second.DocumentId).IsActive);

        // The active one closes; the remaining document becomes current.
        Assert.True(await workspace.CloseDocumentAsync(first.DocumentId, new("discard"), default));
        Assert.Equal(second.DocumentId, Assert.Single(workspace.GetDocuments()).DocumentId);
        Assert.Same(second.Host, context.ActiveEditor.Current);
        Assert.Same(second.Host, context.ViewModel.CurrentEditorTabViewModel);
        Assert.True(((EditorTabViewModel)first.Host).CadDocumentViewModel.IsDisposed);

        // Closing the last document clears MainViewModel.CurrentEditorTabViewModel too.
        Assert.True(await workspace.CloseDocumentAsync(second.DocumentId, new("discard"), default));
        Assert.Empty(workspace.GetDocuments());
        Assert.Null(context.ActiveEditor.Current);
        Assert.Null(context.ViewModel.CurrentEditorTabViewModel);

        Assert.Throws<ArgumentException>(() => workspace.GetRequiredDocument(first.DocumentId));
        Assert.Throws<ArgumentException>(() => workspace.ActivateDocument("missing"));
    }

    [Fact]
    public async Task CloseThatAsksAndIsCancelledKeepsTheDocument()
    {
        using var context = new MainWindowTestContext();
        var (tab, _) = context.AddDocument("Unsaved");
        context.Dialogs.CloseResult = UnsavedDocumentDialogResult.Cancel;
        var workspace = context.CreateToolWorkspace();

        Assert.False(await workspace.CloseDocumentAsync(tab.ContentId));

        Assert.Equal(1, context.Dialogs.CloseRequests);
        Assert.Same(tab, Assert.Single(workspace.GetDocuments()).Host);
        Assert.False(tab.CadDocumentViewModel.IsDisposed);
        await Assert.ThrowsAsync<ArgumentException>(() =>
            workspace.CloseDocumentAsync(tab.ContentId, new("maybe"), default));
    }

    [Fact]
    public void RenamingAReadOnlyCompatibilityDocumentIsRefused()
    {
        using var context = new MainWindowTestContext();
        var workspace = context.CreateToolWorkspace();
        var created = workspace.CreateDocument("Legacy");
        ((EditorTabViewModel)created.Host).CadDocumentViewModel.CadEditor.Document.SetCompatibilityReadOnly("Future sections");

        Assert.Throws<InvalidOperationException>(() => workspace.RenameDocument(created.DocumentId, "Renamed"));
        Assert.Equal("Legacy", workspace.GetRequiredDocument(created.DocumentId).Name);
    }

    [Fact]
    public async Task CaptureAndPrintNeedTheirServicesAndUseAnIndependentSnapshot()
    {
        using var context = new MainWindowTestContext();
        var bare = context.CreateToolWorkspace();
        Assert.False(bare.SupportsViewCapture);
        Assert.False(bare.SupportsPrinting);

        var capture = new RecordingCaptureService();
        var printer = new RecordingPrintService();
        var workspace = context.CreateToolWorkspace(capture, printer);
        Assert.True(workspace.SupportsViewCapture);
        Assert.True(workspace.SupportsPrinting);
        var created = workspace.CreateDocument("Captured");
        var vm = ((EditorTabViewModel)created.Host).CadDocumentViewModel;
        vm.CadEditor.AddLine(CadPointD.Origin, new CadPointD(10, 0));

        // Without a canvas size there is nothing to capture.
        await Assert.ThrowsAsync<InvalidOperationException>(() => workspace.CaptureViewAsync(created.DocumentId, 256, default));

        vm.SetViewportSize(800, 400);
        var image = await workspace.CaptureViewAsync(created.DocumentId, 256, default);
        Assert.Equal(256, image.Width);
        var request = Assert.Single(capture.Requests);
        Assert.Equal(256, request.Width);
        Assert.Equal(128, request.Height);
        Assert.NotSame(vm.CadEditor.Document, request.Document);
        Assert.False(request.Options.DrawGripHandles);

        Assert.True(await workspace.PrintDocumentAsync(created.DocumentId, default));
        var printed = Assert.Single(printer.Requests);
        Assert.NotSame(vm.CadEditor.Document, printed.Document);
        Assert.Single(printed.Document.Entities.Values);
    }

    [Fact]
    public async Task ADrawingChangedDuringCaptureIsReportedInsteadOfReturningAStaleImage()
    {
        using var context = new MainWindowTestContext();
        CadDocumentViewModel? vm = null;
        var capture = new RecordingCaptureService
        {
            // Simulates an edit that lands while the renderer is busy.
            OnCapture = () => vm!.CadEditor.AddLine(CadPointD.Origin, new CadPointD(5, 5))
        };
        var workspace = context.CreateToolWorkspace(capture);
        var created = workspace.CreateDocument("Busy");
        vm = ((EditorTabViewModel)created.Host).CadDocumentViewModel;
        vm.SetViewportSize(400, 400);

        await Assert.ThrowsAsync<InvalidOperationException>(() => workspace.CaptureViewAsync(created.DocumentId, 128, default));
    }

    private static async Task<string> WriteDrawingAsync(string name)
    {
        var path = Path.Combine(Path.GetTempPath(), "cad-workspace-" + Guid.NewGuid() + ".d2cad");
        var document = CadDocument.Create(name);
        document.AddLine(CadPointD.Origin, new CadPointD(10, 0));
        await new CadDocumentStorage().SaveAsync(document, path);
        return path;
    }

    private sealed class RecordingCaptureService : ICadViewCaptureService
    {
        public List<CadViewCaptureRequest> Requests { get; } = [];
        public Action? OnCapture { get; set; }

        public Task<CadToolImage> CaptureAsync(CadViewCaptureRequest request, CancellationToken cancellationToken)
        {
            Requests.Add(request);
            OnCapture?.Invoke();
            return Task.FromResult(new CadToolImage([1, 2, 3], "image/png", request.Width, request.Height));
        }
    }

    private sealed class RecordingPrintService : ICadPrintService
    {
        public List<CadPrintRequest> Requests { get; } = [];

        public Task<bool> PrintAsync(CadPrintRequest request, Action? onPrintStarted = null, Action<bool>? onBusyChanged = null,
            Action? onPrintCompleted = null, Action<CadPrintCompletion>? onPrintFinished = null,
            CancellationToken cancellationToken = default)
        {
            Requests.Add(request);
            return Task.FromResult(true);
        }
    }
}
