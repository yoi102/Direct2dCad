using AvalonDock.Core;
using Direct2dCad.IO;
using Direct2dCad.IO.Pdf;
using Direct2dCad.IO.Svg;
using Direct2dCad.Rendering;
using Direct2dCad.ViewModels.Services.Platform;
using Direct2dCad.ViewModels.Services.Platform.Printing;
using Direct2dCad.ViewModels.Toolboxes;
using Microsoft.Extensions.DependencyInjection;

namespace Direct2dCad.ViewModels.Tools;

internal sealed class CadToolWorkspace(
    IServiceProvider serviceProvider,
    IEditorTabFactory editorTabFactory,
    IDialogService dialogService,
    IActiveEditorContext activeEditorContext) : ICadToolWorkspace
{
    private readonly CadDocumentStorage _storage = new();
    private IDockLayoutService DockLayoutService =>
        serviceProvider.GetRequiredService<IDockLayoutService>();

    public bool SupportsViewCapture => serviceProvider.GetService<ICadViewCaptureService>() is not null;
    public bool SupportsPrinting => serviceProvider.GetService<ICadPrintService>() is not null;

    public async Task<CadToolImage> CaptureViewAsync(string documentId, int maximumSize, CancellationToken cancellationToken)
    {
        var renderer = serviceProvider.GetRequiredService<ICadViewCaptureService>();
        var tab = (EditorTabViewModel)GetRequiredDocument(documentId).Host;
        var vm = tab.CadDocumentViewModel;
        var editor = vm.CadEditor;
        var version = editor.DocumentChangeVersion;
        var owner = editor.ActiveOwnerBlockId;
        var layoutId = vm.ActiveLayoutId;
        var viewportId = vm.ActiveLayoutViewportId;
        var source = editor.Viewport;
        if (source.ViewWidth <= 0 || source.ViewHeight <= 0)
            throw new InvalidOperationException("The canvas has no view size. Activate the document before capturing.");
        var originalZoom = source.Zoom;
        var originalOffset = source.Offset;
        var originalWidth = source.ViewWidth;
        var originalHeight = source.ViewHeight;
        var ratio = maximumSize / Math.Max(1, Math.Max(source.ViewWidth, source.ViewHeight));
        var width = Math.Clamp((int)Math.Round(source.ViewWidth * ratio), 1, maximumSize);
        var height = Math.Clamp((int)Math.Round(source.ViewHeight * ratio), 1, maximumSize);
        var viewport = new CadViewport();
        viewport.SetSize(width, height);
        viewport.SetView(source.Zoom * ratio, new(source.Offset.X * ratio, source.Offset.Y * ratio));
        var options = new CadRenderOptions
        {
            ActiveOwnerBlockId = owner,
            ActiveLayoutId = layoutId,
            ActiveLayoutViewportId = viewportId,
            DrawGripHandles = false,
            DrawGrid = layoutId is null,
            DrawOrigin = layoutId is null,
            KeepStrokeWidthScreenConstant = layoutId is null
        };
        bool Current() => !vm.IsDisposed && ReferenceEquals(vm.CadEditor, editor) && editor.DocumentChangeVersion == version &&
            editor.ActiveOwnerBlockId == owner && vm.ActiveLayoutId == layoutId && vm.ActiveLayoutViewportId == viewportId &&
            source.Zoom == originalZoom && source.Offset == originalOffset && source.ViewWidth == originalWidth && source.ViewHeight == originalHeight;
        var callback = vm.CreatePrintRequest(tab.DocumentName).OleDrawCallback;
        var snapshot = await _storage.CreateIndependentSnapshotAsync(editor.Document,
            new(Current, async token => await Task.Delay(1, token)), cancellationToken);
        var result = await renderer.CaptureAsync(new(snapshot, viewport, options, width, height, callback), cancellationToken);
        if (!Current()) throw new InvalidOperationException("The drawing changed while capturing its view.");
        return result;
    }

    public bool SupportsPngExport => SupportsViewCapture;

    // Renders like Export PNG: the active layout's paper, or the visible content of the active space.
    public Task<byte[]> RenderPngExportAsync(string documentId, Direct2dCad.Db.Cad.CadDocument snapshot, CancellationToken cancellationToken)
    {
        var renderer = serviceProvider.GetRequiredService<ICadViewCaptureService>();
        var tab = (EditorTabViewModel)GetRequiredDocument(documentId).Host;
        var vm = tab.CadDocumentViewModel;
        var request = EditorTabViewModel.CreatePngExportRequest(
            snapshot, vm.ActiveLayoutId, vm.CadEditor.ActiveOwnerBlockId, vm.CreatePrintRequest(tab.DocumentName).OleDrawCallback);
        return renderer.RenderHighResPngAsync(request, cancellationToken);
    }

    // The options of Export SVG and Export PDF: the space the user is looking at, OLE content drawn by the OLE host.
    public CadSvgExportOptions CreateSvgExportOptions(string documentId) =>
        ((EditorTabViewModel)GetRequiredDocument(documentId).Host).CreateSvgExportOptions();

    public CadPdfExportOptions CreatePdfExportOptions(string documentId) =>
        ((EditorTabViewModel)GetRequiredDocument(documentId).Host).CreatePdfExportOptions();

    public async Task<CadToolPrintResult> PrintDocumentAsync(string documentId, CancellationToken cancellationToken)
    {
        var printer = serviceProvider.GetRequiredService<ICadPrintService>();
        var tab = (EditorTabViewModel)GetRequiredDocument(documentId).Host;
        var vm = tab.CadDocumentViewModel;
        var editor = vm.CadEditor;
        var version = editor.DocumentChangeVersion;
        var request = vm.CreatePrintRequest(tab.DocumentName);
        var snapshot = await _storage.CreateIndependentSnapshotAsync(editor.Document,
            new(() => !vm.IsDisposed && ReferenceEquals(editor, vm.CadEditor) && editor.DocumentChangeVersion == version,
                async token => await Task.Delay(1, token)), cancellationToken);
        cancellationToken.ThrowIfCancellationRequested();
        CadPrintResult result;
        try
        {
            result = await printer.PrintAsync(request with { Document = snapshot }, cancellationToken: cancellationToken);
        }
        // Canceled before anything was submitted by someone other than the caller (a driver's save prompt, say).
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return CadToolPrintResult.NotSubmitted;
        }
        if (result.Completion is not { } completion)
            return CadToolPrintResult.NotSubmitted;
        CadPrintCompletion outcome;
        try
        {
            // The host bounds this wait; the caller's cancel ends it too, and the job stays submitted.
            outcome = await completion.WaitAsync(cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return new(CadToolPrintStatus.Unknown);
        }
        return outcome.Status switch
        {
            CadPrintCompletionStatus.Completed => new(CadToolPrintStatus.Spooled),
            CadPrintCompletionStatus.Cancelled => new(CadToolPrintStatus.Cancelled),
            CadPrintCompletionStatus.Failed => new(CadToolPrintStatus.Failed, outcome.Error),
            _ => new(CadToolPrintStatus.Unknown)
        };
    }

    public IReadOnlyList<CadToolWorkspaceDocument> GetDocuments()
    {
        var dockLayoutService = DockLayoutService;
        var active = ResolveActiveEditor(dockLayoutService);
        return dockLayoutService.Documents
            .OfType<EditorTabViewModel>()
            .Select(tab => Describe(tab, ReferenceEquals(active, tab)))
            .ToArray();
    }

    public CadToolWorkspaceDocument? GetActiveDocument()
    {
        var dockLayoutService = DockLayoutService;
        return ResolveActiveEditor(dockLayoutService) is { } tab
            ? Describe(tab, isActive: true)
            : null;
    }

    public CadToolWorkspaceDocument GetRequiredDocument(string documentId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(documentId);
        var dockLayoutService = DockLayoutService;
        var tab = dockLayoutService.Documents
            .OfType<EditorTabViewModel>()
            .FirstOrDefault(candidate => string.Equals(candidate.ContentId, documentId, StringComparison.Ordinal));
        var active = ResolveActiveEditor(dockLayoutService);
        return tab is null
            ? throw new ArgumentException($"Open document not found: {documentId}", nameof(documentId))
            : Describe(tab, ReferenceEquals(active, tab));
    }

    public CadToolWorkspaceDocument CreateDocument(string? name)
    {
        // Refuse a bad name before a tab exists, so a failed call leaves no half-made document behind.
        if (!string.IsNullOrWhiteSpace(name) && EditorTabViewModel.DescribeInvalidDocumentName(name) is { } problem)
            throw new ArgumentException(problem);
        var dockLayoutService = DockLayoutService;
        var tab = dockLayoutService.OpenOrActivateDocument(
            _ => false,
            () => editorTabFactory.Create(created =>
            {
                if (!string.IsNullOrWhiteSpace(name) && !created.TryRenameDocument(name))
                    throw new InvalidOperationException("The new document could not be named.");
            }));

        dockLayoutService.ActiveDockable = tab;
        activeEditorContext.SetCurrent(tab);
        if (TryGetLiveMainViewModel() is { } mainViewModel)
            mainViewModel.AttachToolCreatedDocument(tab);
        else
            RefreshDocumentExplorer();
        return Describe(tab, isActive: true);
    }

    public CadToolWorkspaceDocument CreateDocument(string? name, string? template)
    {
        if (template is null) return CreateDocument(name);
        var tab = serviceProvider.GetRequiredService<MainViewModel>().CreateTemplateDocument(template, name);
        return Describe(tab, isActive: true);
    }

    public IReadOnlyList<CadToolRecoveryEntry> ListRecoveryCopies() =>
        serviceProvider.GetRequiredService<MainViewModel>().GetRecoveryCopiesForTools()
            .Select(entry => new CadToolRecoveryEntry(entry.SnapshotName, entry.DocumentId, entry.Name,
                entry.SourcePath, entry.SavedAt, entry.DocumentVersion)).ToArray();

    public async Task<CadToolWorkspaceDocument> OpenRecoveryCopyAsync(string recoveryId, CancellationToken cancellationToken)
    {
        var main = serviceProvider.GetRequiredService<MainViewModel>();
        var entry = main.GetRecoveryCopiesForTools().FirstOrDefault(entry => entry.SnapshotName == recoveryId)
            ?? throw new ArgumentException("Recovery copy was not found or belongs to a live session.");
        var tab = await main.OpenRecoveryCopyForToolsAsync(entry, cancellationToken);
        return Describe(tab, isActive: true);
    }

    public Task ClearRecoveryCopiesAsync(string? sourceDocumentId, CancellationToken cancellationToken) =>
        serviceProvider.GetRequiredService<MainViewModel>().ClearRecoveryCopiesForToolsAsync(sourceDocumentId, cancellationToken);

    public Task<bool> SaveCompatibleCopyAsync(string documentId, string filePath, CadToolSaveOptions options, CancellationToken cancellationToken) =>
        ((EditorTabViewModel)GetRequiredDocument(documentId).Host).SaveCompatibleCopyForToolAsync(filePath, options, cancellationToken);

    public System.Text.Json.JsonElement GetApplicationSettings() =>
        serviceProvider.GetRequiredService<MainViewModel>().GetApplicationSettingsForTools();

    public Task<System.Text.Json.JsonElement> SetApplicationSettingsAsync(
        System.Text.Json.JsonElement settings, bool reset, CancellationToken cancellationToken) =>
        serviceProvider.GetRequiredService<MainViewModel>().SetApplicationSettingsForToolsAsync(settings, reset);

    public async Task<CadToolWorkspaceDocument> OpenDocumentAsync(
        string filePath,
        CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(filePath);
        var dockLayoutService = DockLayoutService;
        var fullPath = Path.GetFullPath(filePath);
        var existing = dockLayoutService.Documents
            .OfType<EditorTabViewModel>()
            .FirstOrDefault(tab => string.Equals(tab.CurrentFilePath, fullPath, StringComparison.OrdinalIgnoreCase));
        if (existing is not null)
        {
            dockLayoutService.ActiveDockable = existing;
            activeEditorContext.SetCurrent(existing);
            if (TryGetLiveMainViewModel() is { } existingMain)
                existingMain.ActiveDockContent = existing;
            return Describe(existing, isActive: true);
        }

        Direct2dCad.Db.Cad.CadDocument document;
        using (dialogService.ShowProgressBarDialog())
            document = await _storage.LoadAsync(fullPath, cancellationToken);

        var tab = dockLayoutService.OpenOrActivateDocument(
            candidate => string.Equals(candidate.CurrentFilePath, fullPath, StringComparison.OrdinalIgnoreCase),
            () => editorTabFactory.Create(created => created.Load(document, fullPath)));
        dockLayoutService.ActiveDockable = tab;
        activeEditorContext.SetCurrent(tab);
        if (TryGetLiveMainViewModel() is { } mainViewModel)
            mainViewModel.AttachToolCreatedDocument(tab);
        else
            RefreshDocumentExplorer();
        return Describe(tab, isActive: true);
    }

    public bool ActivateDocument(string documentId)
    {
        var tab = (EditorTabViewModel)GetRequiredDocument(documentId).Host;
        DockLayoutService.ActiveDockable = tab;
        activeEditorContext.SetCurrent(tab);
        if (TryGetLiveMainViewModel() is { } mainViewModel)
            mainViewModel.ActiveDockContent = tab;
        return true;
    }

    public bool RenameDocument(string documentId, string name)
    {
        var tab = (EditorTabViewModel)GetRequiredDocument(documentId).Host;
        if (EditorTabViewModel.DescribeInvalidDocumentName(name) is { } problem)
            throw new ArgumentException(problem);
        if (tab.IsCompatibilityReadOnly)
            throw new InvalidOperationException(
                "This document is open read-only for compatibility. Use save_compatible_copy, then rename the copy.");
        var renamed = tab.TryRenameDocument(name);
        if (renamed)
            RefreshDocumentExplorer();
        return renamed;
    }

    public async Task<bool> SaveDocumentAsync(
        string documentId,
        string? filePath,
        CancellationToken cancellationToken)
    {
        var tab = (EditorTabViewModel)GetRequiredDocument(documentId).Host;
        return string.IsNullOrWhiteSpace(filePath)
            ? await tab.SaveForWorkspaceToolAsync(cancellationToken)
            : await tab.SaveToFileForWorkspaceToolAsync(Path.GetFullPath(filePath), cancellationToken);
    }

    public async Task<bool> CloseDocumentAsync(string documentId)
        => await CloseDocumentAsync(documentId, new(), CancellationToken.None);

    public Task<bool> SaveDocumentAsync(string documentId, string? filePath, CadToolSaveOptions options, CancellationToken cancellationToken) =>
        ((EditorTabViewModel)GetRequiredDocument(documentId).Host).SaveForToolAsync(filePath, options, cancellationToken);

    public async Task<bool> CloseDocumentAsync(string documentId, CadToolCloseOptions options, CancellationToken cancellationToken)
    {
        var tab = (EditorTabViewModel)GetRequiredDocument(documentId).Host;
        if (!await tab.ConfirmCloseForToolAsync(options, cancellationToken))
            return false;

        var dockLayoutService = DockLayoutService;
        var wasCurrent = ReferenceEquals(activeEditorContext.Current, tab);
        var mainViewModel = TryGetLiveMainViewModel();
        dockLayoutService.CloseDocument(tab);
        try
        {
            if (mainViewModel is not null)
                mainViewModel.DocumentClosedForTool(tab);
            else
                tab.Dispose();
        }
        finally
        {
            if (wasCurrent)
            {
                var next = dockLayoutService.ActiveDockable as EditorTabViewModel ??
                           dockLayoutService.Documents
                               .OfType<EditorTabViewModel>()
                               .LastOrDefault();
                activeEditorContext.SetCurrent(next);
            }
            if (mainViewModel is null)
                RefreshDocumentExplorer();
        }
        return true;
    }

    private EditorTabViewModel? ResolveActiveEditor(IDockLayoutService dockLayoutService)
    {
        if (dockLayoutService.ActiveDockable is EditorTabViewModel active)
        {
            activeEditorContext.SetCurrent(active);
            return active;
        }

        var remembered = activeEditorContext.Current;
        return remembered is not null && dockLayoutService.Documents.Any(
            document => ReferenceEquals(document, remembered))
            ? remembered
            : null;
    }

    private MainViewModel? TryGetLiveMainViewModel() =>
        (activeEditorContext as ActiveEditorContext)?.Host;

    private void RefreshDocumentExplorer()
    {
        DockLayoutService.GetAnchorable<DocumentExplorerToolboxViewModel>()?.RefreshDocuments();
    }

    private static CadToolWorkspaceDocument Describe(EditorTabViewModel tab, bool isActive) => new(
        tab.ContentId,
        tab.CadDocumentViewModel.CadEditor.Document.Id.Value,
        tab.DocumentName,
        tab.CurrentFilePath,
        tab.IsModified,
        isActive,
        tab);
}
