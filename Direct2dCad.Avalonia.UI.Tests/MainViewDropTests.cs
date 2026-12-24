using System.Text;
using AvalonDock.Core;
using AvalonDock.Mvvm;
using Direct2dCad.Agent;
using Direct2dCad.Agent.Codex;
using Direct2dCad.AI.Contracts;
using Direct2dCad.AI.LmStudio;
using Direct2dCad.Application.Platform;
using Direct2dCad.Avalonia.Services;
using Direct2dCad.Client.Common.Settings;
using Direct2dCad.CommandLine;
using Direct2dCad.Db;
using Direct2dCad.Db.Cad;
using Direct2dCad.Db.Data.Entities;
using Direct2dCad.Db.Geometry;
using Direct2dCad.IO;
using Direct2dCad.Rendering;
using Direct2dCad.Rendering.Skia;
using Direct2dCad.ViewModels;
using Direct2dCad.ViewModels.Services.Events;
using Direct2dCad.ViewModels.Services.Platform;
using Direct2dCad.ViewModels.Services.Platform.Notifications;
using Direct2dCad.ViewModels.Services.Platform.Printing;
using Direct2dCad.ViewModels.Services.Platform.Updates;
using Direct2dCad.ViewModels.Start;
using Direct2dCad.ViewModels.Toolboxes;
using global::Avalonia.Controls;
using global::Avalonia.Input;
using global::Avalonia.Interactivity;
using global::Avalonia.Media;
using global::Avalonia.Platform.Storage;
using global::Avalonia.Threading;
using Microsoft.Extensions.DependencyInjection;

namespace Direct2dCad.Avalonia.UI.Tests;

[Collection(AvaloniaUiCollection.Name)]
public sealed class MainViewDropTests(AvaloniaHeadlessFixture headless)
{
    [Fact]
    public void InspectDroppedItemsDesktopModeKeepsValidLocalPathsOnly()
    {
        var tempDir = Path.GetTempPath();
        var drawing = Path.Combine(tempDir, "plan.d2cad");
        var dxf = Path.Combine(tempDir, "site.dxf");
        ICadDroppedFile[] items =
        [
            new FakeDroppedFile("photo.png", new Uri(Path.Combine(tempDir, "photo.png")), Path.Combine(tempDir, "photo.png")),
            new FakeDroppedFile("plan.d2cad", new Uri(drawing), drawing),
            new FakeDroppedFile("remote.d2cad", new Uri("file://server/share/remote.d2cad"), @"\\server\share\remote.d2cad"),
            new FakeDroppedFile("browser.d2cad", new Uri("browser.d2cad", UriKind.Relative), null),
            new FakeDroppedFile("site.dxf", new Uri(dxf), dxf),
            new FakeDroppedFile("PLAN.D2CAD", new Uri(drawing.ToUpperInvariant()), drawing.ToUpperInvariant())
        ];

        var desktop = MainView.InspectDroppedItems(items, advertisesFileFormat: true, allowStagedFiles: false);
        Assert.False(desktop.HasOpaqueFileDrag);
        Assert.Equal([Path.GetFullPath(drawing), Path.GetFullPath(dxf)], desktop.Entries.Select(e => e.LocalPath));
        Assert.All(desktop.Entries, e => Assert.Null(e.StagedFile));

        var desktopOpaque = MainView.InspectDroppedItems([], advertisesFileFormat: true, allowStagedFiles: false);
        Assert.False(desktopOpaque.HasOpaqueFileDrag);
        Assert.Empty(desktopOpaque.Entries);
    }

    [Fact]
    public void InspectDroppedItemsBrowserModeAcceptsStreamOnlyCadFilesAndOpaqueDragOver()
    {
        var dragOver = MainView.InspectDroppedItems([], advertisesFileFormat: true, allowStagedFiles: true);
        Assert.True(dragOver.HasOpaqueFileDrag);
        Assert.Empty(dragOver.Entries);

        var drawing = new FakeDroppedFile("plan.d2cad", new Uri("plan.d2cad", UriKind.Relative), null, [1, 2, 3]);
        var ignoredImage = new FakeDroppedFile("photo.png", new Uri("photo.png", UriKind.Relative), null, [4, 5]);
        var uncRejected = new FakeDroppedFile("remote.d2cad", new Uri("file://server/share/remote.d2cad"), @"\\server\share\remote.d2cad", [6, 7]);
        var rawFileUriRejected = new FakeDroppedFile("unparseable.d2cad", new Uri("file://server/share/unparseable.d2cad"), null, [6, 7]);
        var dxf = new FakeDroppedFile("site.DXF", new Uri("site.DXF", UriKind.Relative), null, [8, 9]);

        var drop = MainView.InspectDroppedItems(
            [ignoredImage, drawing, uncRejected, rawFileUriRejected, dxf],
            advertisesFileFormat: true,
            allowStagedFiles: true);

        Assert.False(drop.HasOpaqueFileDrag);
        Assert.Equal(2, drop.Entries.Count);
        Assert.Same(drawing, drop.Entries[0].StagedFile);
        Assert.Same(dxf, drop.Entries[1].StagedFile);
        Assert.All(drop.Entries, e => Assert.Null(e.LocalPath));
    }

    [Fact]
    public Task MainViewHandlesBrowserDragOverAndStagedFileDropEndToEnd() =>
        headless.DispatchAsync(async () =>
        {
            var tempRoot = Path.Combine(Path.GetTempPath(), "d2dcad-drop-ui-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(tempRoot);
            try
            {
                var sourceDoc = CadDocument.Create("DroppedPlan");
                sourceDoc.AddCircle(new CadPointD(10, 20), 15);
                byte[] drawingBytes;
                using (var ms = new MemoryStream())
                {
                    await new CadDocumentStorage().SaveAsync(sourceDoc, ms);
                    drawingBytes = ms.ToArray();
                }
                var dxfBytes = Encoding.UTF8.GetBytes(
                    "0\nSECTION\n2\nHEADER\n9\n$ACADVER\n1\nAC1015\n9\n$INSUNITS\n70\n4\n0\nENDSEC\n" +
                    "0\nSECTION\n2\nENTITIES\n0\nLINE\n8\n0\n10\n0\n20\n0\n30\n0\n11\n50\n21\n25\n31\n0\n0\nENDSEC\n0\nEOF\n");

                await using var scope = BuildMainViewServices(out var host, out var snackbar);
                var main = scope.GetRequiredService<MainViewModel>();
                var stagedNames = new List<string>();

                var mainView = new MainView(
                    main,
                    snackbar,
                    scope.GetRequiredService<IToolboxLayoutSettingsStore>(),
                    scope.GetRequiredService<IDialogService>(),
                    new MainViewHostOptions
                    {
                        AllowFloatingDockWindows = false,
                        ShowWindowCaptionReserve = false,
                        ShowTopmostToggle = false,
                        EnableRecoveryCapture = false,
                        EnableUpdateCheck = false,
                        StageDroppedFileAsync = async (file, ct) =>
                        {
                            stagedNames.Add(file.Name);
                            var target = Path.Combine(tempRoot, Guid.NewGuid().ToString("N")[..8] + "-" + file.Name);
                            await using var input = await file.OpenReadAsync();
                            await using var output = File.Create(target);
                            await input.CopyToAsync(output, ct);
                            return target;
                        }
                    });
                host.AttachView(mainView);

                var window = new Window { Width = 1080, Height = 720, Content = mainView };
                window.Show();
                mainView.OnHostOpened();
                try
                {
                    await DrainUiAsync();

                    // Transparent background keeps gaps inside MainView hit-testable for OS drops.
                    Assert.Equal(Brushes.Transparent, mainView.Background);
                    Assert.True(DragDrop.GetAllowDrop(mainView));

                    // 1. Opaque HTML5 dragenter/dragover advertises Files without exposing File handles yet,
                    //    and bubbles from child controls inside MainView up to MainView's Bubble handlers.
                    var welcomeSurface = mainView.FindControl<Border>("WelcomePage")!;
                    var dragEnterArgs = CreateDragArgs(DragDrop.DragEnterEvent, new FakeDataTransfer([], advertiseFileFormat: true), welcomeSurface);
                    welcomeSurface.RaiseEvent(dragEnterArgs);
                    Assert.True(dragEnterArgs.Handled);
                    Assert.Equal(DragDropEffects.Copy, dragEnterArgs.DragEffects);

                    var dragOverArgs = CreateDragArgs(DragDrop.DragOverEvent, new FakeDataTransfer([], advertiseFileFormat: true), welcomeSurface);
                    welcomeSurface.RaiseEvent(dragOverArgs);
                    Assert.True(dragOverArgs.Handled);
                    Assert.Equal(DragDropEffects.Copy, dragOverArgs.DragEffects);

                    // 2. Non-file drags (e.g. text or internal layer drags) pass through untouched.
                    var nonFileArgs = CreateDragArgs(DragDrop.DragOverEvent, new FakeDataTransfer([], advertiseFileFormat: false), mainView);
                    mainView.RaiseEvent(nonFileArgs);
                    Assert.False(nonFileArgs.Handled);

                    // 2b. Unsupported file drags (e.g. .png) report DragDropEffects.None rather than leaving Copy active.
                    var localPhotoPath = Path.Combine(tempRoot, "ignored.png");
                    await File.WriteAllBytesAsync(localPhotoPath, [1, 2, 3, 4]);
                    var localPhotoStorage = await window.StorageProvider.TryGetFileFromPathAsync(localPhotoPath);
                    Assert.NotNull(localPhotoStorage);
                    var unsupportedOver = new DragEventArgs(DragDrop.DragOverEvent, new FakeDataTransfer([localPhotoStorage!]), mainView, new global::Avalonia.Point(100, 100), KeyModifiers.None)
                    {
                        DragEffects = DragDropEffects.Copy
                    };
                    mainView.RaiseEvent(unsupportedOver);
                    Assert.True(unsupportedOver.Handled);
                    Assert.Equal(DragDropEffects.None, unsupportedOver.DragEffects);

                    // 3. Real local file drop through Avalonia's StorageProvider & DropEvent opens the drawing.
                    var localDrawingPath = Path.Combine(tempRoot, "local-desktop.d2cad");
                    await File.WriteAllBytesAsync(localDrawingPath, drawingBytes);
                    var localStorageFile = await window.StorageProvider.TryGetFileFromPathAsync(localDrawingPath);
                    Assert.NotNull(localStorageFile);
                    var localDropArgs = CreateDragArgs(DragDrop.DropEvent, new FakeDataTransfer([localStorageFile!]), mainView);
                    mainView.RaiseEvent(localDropArgs);
                    Assert.True(localDropArgs.Handled);
                    await WaitForConditionAsync(() => main.LayoutService.Documents.OfType<EditorTabViewModel>().Count() == 1);
                    Assert.Equal(localDrawingPath, main.LayoutService.Documents.OfType<EditorTabViewModel>().Single().CurrentFilePath);

                    // 4. Sandboxed stream-only browser drop stages only .d2cad/.dxf, opens both, and disposes handles.
                    var ignoredPhoto = new FakeDroppedFile("photo.png", new Uri("photo.png", UriKind.Relative), null, [1, 2, 3]);
                    var droppedDrawing = new FakeDroppedFile("dropped.d2cad", new Uri("dropped.d2cad", UriKind.Relative), null, drawingBytes);
                    var droppedDxf = new FakeDroppedFile("dropped.dxf", new Uri("dropped.dxf", UriKind.Relative), null, dxfBytes);

                    var inspection = MainView.InspectDroppedItems(
                        [ignoredPhoto, droppedDrawing, droppedDxf],
                        advertisesFileFormat: true,
                        allowStagedFiles: true);
                    await mainView.OpenDroppedEntriesAsync(inspection.Entries);

                    Assert.Equal(["dropped.d2cad", "dropped.dxf"], stagedNames);
                    Assert.True(droppedDrawing.Disposed);
                    Assert.True(droppedDxf.Disposed);

                    var tabs = main.LayoutService.Documents.OfType<EditorTabViewModel>().ToArray();
                    Assert.Equal(3, tabs.Length);
                    Assert.EndsWith("dropped.d2cad", tabs[1].CurrentFilePath, StringComparison.OrdinalIgnoreCase);
                    Assert.IsType<CadCircle>(Assert.Single(tabs[1].CadDocumentViewModel.CadEditor.Document.Entities.Values));
                    Assert.Equal(string.Empty, tabs[2].CurrentFilePath);
                    Assert.IsType<CadLine>(Assert.Single(tabs[2].CadDocumentViewModel.CadEditor.Document.Entities.Values));

                    // 5. While a modal dialog is open, DragOver reports None and Drop disposes without opening.
                    mainView.RootDialogHost.DialogContent = new TextBlock { Text = "Modal" };
                    mainView.RootDialogHost.IsOpen = true;
                    var blockedOver = CreateDragArgs(DragDrop.DragOverEvent, new FakeDataTransfer([], advertiseFileFormat: true), mainView);
                    mainView.RaiseEvent(blockedOver);
                    Assert.True(blockedOver.Handled);
                    Assert.Equal(DragDropEffects.None, blockedOver.DragEffects);

                    var blockedFile = new FakeDroppedFile("blocked.d2cad", new Uri("blocked.d2cad", UriKind.Relative), null, drawingBytes);
                    var blockedInspection = MainView.InspectDroppedItems([blockedFile], advertisesFileFormat: true, allowStagedFiles: true);
                    await mainView.OpenDroppedEntriesAsync(blockedInspection.Entries);
                    Assert.True(blockedFile.Disposed);
                    Assert.Equal(3, main.LayoutService.Documents.OfType<EditorTabViewModel>().Count());
                }
                finally
                {
                    mainView.RootDialogHost.IsOpen = false;
                    mainView.Shutdown();
                    window.Close();
                }
            }
            finally
            {
                if (Directory.Exists(tempRoot))
                    Directory.Delete(tempRoot, recursive: true);
            }
        });

    private static DragEventArgs CreateDragArgs(RoutedEvent<DragEventArgs> routedEvent, IDataTransfer data, Interactive target) =>
        new(routedEvent, data, target, new global::Avalonia.Point(100, 100), KeyModifiers.None)
        {
            DragEffects = DragDropEffects.None
        };

    private static async Task WaitForConditionAsync(Func<bool> predicate)
    {
        for (var i = 0; i < 80; i++)
        {
            Dispatcher.UIThread.RunJobs();
            if (predicate())
                return;
            await Task.Delay(25);
        }
        Dispatcher.UIThread.RunJobs();
        Assert.True(predicate(), "Timed out waiting for dropped files to open.");
    }

    private static async Task DrainUiAsync()
    {
        for (var i = 0; i < 4; i++)
        {
            Dispatcher.UIThread.RunJobs();
            await Task.Delay(15);
        }
        Dispatcher.UIThread.RunJobs();
    }

    private static ServiceProvider BuildMainViewServices(out CadHostAccessor host, out SnackbarService snackbar)
    {
        host = new CadHostAccessor();
        var services = new ServiceCollection();
        services.AddViewModels();
        services.AddCadMessagePipe();
        services.AddSingleton(CadRenderResourceBudget.Shared);
        services.AddSingleton<ICadRenderSessionFactory, SkiaCadRenderSessionFactory>();
        services.AddSingleton<IUserSettingsStore, MemoryUserSettingsStore>();
        services.AddSingleton<IWorkspaceSettingsStore, MemoryWorkspaceSettingsStore>();
        services.AddSingleton<IToolboxLayoutSettingsStore, MemoryToolboxLayoutSettingsStore>();
        services.AddSingleton<IAiAssistantSettingsStore, MemoryAiAssistantSettingsStore>();
        services.AddSingleton<IRecentFilesStore, MemoryRecentFilesStore>();
        services.AddSingleton<ICadUpdateCheckService, NullUpdateCheckService>();
        services.AddSingleton<ICadMessageLog, CadMessageLog>();
        services.AddSingleton<ICadCommandLineService, CadCommandLineService>();
        services.AddSingleton<ICadMcpService, NullMcpService>();
        services.AddSingleton(_ => new HttpClient());
        services.AddSingleton<IAiChatClient, LmStudioChatClient>();
        services.AddSingleton<ICodexAgentClient, NullCodexClient>();
        services.AddSingleton<ICadHostAccessor>(host);
        services.AddSingleton<SnackbarService>();
        services.AddSingleton<ISnackbarService>(sp => sp.GetRequiredService<SnackbarService>());
        services.AddSingleton<IApplicationCultureService, CultureService>();
        services.AddSingleton<IApplicationThemeService, ThemeService>();
        services.AddSingleton<IFileDialogService, NullFileDialogService>();
        services.AddSingleton<IFileLocationService, NullFileLocationService>();
        services.AddSingleton<IImageImportService, SkiaImageImportService>();
        services.AddSingleton<ICadViewCaptureService, SkiaViewCaptureService>();
        services.AddSingleton<IAiFileImportService, SkiaAiFileImportService>();
        services.AddSingleton<IClipboardTextService, NullClipboardService>();
        services.AddSingleton<IOleHostService, NullOleService>();
        services.AddSingleton<ICadPrintService, NullPrintService>();
        services.AddSingleton<IDialogService, DialogService>();
        services.AddSingleton<ISystemFontCatalog, FontCatalog>();
        services.AddSingleton<IAccessibilityAnnouncer, AccessibilityAnnouncer>();
        services.AddSingleton<IToolboxIconProvider, IconProvider>();

        var toolboxes = new TestToolboxRegistrar(services);
        CadToolboxCatalog.Register(toolboxes);
        services.AddSingleton<IDockLayoutService>(sp => new DockLayoutService(toolboxes.Resolve(sp)));
        services.AddSingleton<SideToggleManager>();

        var provider = services.BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = true });
        TestIoc.Use(provider);
        snackbar = provider.GetRequiredService<SnackbarService>();
        return provider;
    }

    private sealed class FakeDataTransfer : IDataTransfer
    {
        private readonly IReadOnlyList<DataFormat> _formats;
        private readonly IReadOnlyList<IDataTransferItem> _items;

        public FakeDataTransfer(IReadOnlyList<IStorageItem> files, bool advertiseFileFormat = false)
        {
            _formats = files.Count > 0 || advertiseFileFormat ? [DataFormat.File] : [];
            _items = files.Count > 0
                ? [.. files.Select(file => (IDataTransferItem)new FakeFileItem(file))]
                : advertiseFileFormat ? [new FakeFileItem(null)] : [];
        }

        public IReadOnlyList<DataFormat> Formats => _formats;
        public IReadOnlyList<IDataTransferItem> Items => _items;
        public void Dispose() { }

        private sealed class FakeFileItem(IStorageItem? file) : IDataTransferItem
        {
            public IReadOnlyList<DataFormat> Formats => [DataFormat.File];
            public object? TryGetRaw(DataFormat format) => format == DataFormat.File ? file : null;
        }
    }

    private sealed class FakeDroppedFile(string name, Uri? path, string? localPath, byte[]? bytes = null) : ICadDroppedFile
    {
        public bool Disposed { get; private set; }
        public string Name { get; } = name;
        public Uri? Path { get; } = path;
        public string? TryGetLocalPath() => localPath;
        public Task<Stream> OpenReadAsync() => Task.FromResult<Stream>(new MemoryStream(bytes ?? [], writable: false));
        public void Dispose() => Disposed = true;
    }

    private sealed class TestToolboxRegistrar(IServiceCollection services) : ICadToolboxRegistrar
    {
        private readonly List<Func<IServiceProvider, IToolbox>> _resolvers = [];

        public void Add<[System.Diagnostics.CodeAnalysis.DynamicallyAccessedMembers(
            System.Diagnostics.CodeAnalysis.DynamicallyAccessedMemberTypes.PublicConstructors)] TToolbox>()
            where TToolbox : CadToolboxViewModelBase
        {
            services.AddSingleton<TToolbox>();
            _resolvers.Add(sp => sp.GetRequiredService<TToolbox>());
        }

        public IToolbox[] Resolve(IServiceProvider sp) => [.. _resolvers.Select(resolve => resolve(sp))];
    }

    private sealed class MemoryUserSettingsStore : IUserSettingsStore
    {
        private CadUserSettings _settings = new();
        public CadUserSettings Load() => _settings;
        public void Save(CadUserSettings settings) => _settings = settings;
    }

    private sealed class MemoryWorkspaceSettingsStore : IWorkspaceSettingsStore
    {
        public CadDocumentWorkspaceSettings LoadDocument(string documentFilePath) => new();
        public void SaveDocument(string documentFilePath, CadDocumentWorkspaceSettings settings) { }
    }

    private sealed class MemoryToolboxLayoutSettingsStore : IToolboxLayoutSettingsStore
    {
        public CadToolboxState? Load(string contentId) => null;
        public void Save(IEnumerable<KeyValuePair<string, CadToolboxState>> toolboxes) { }
    }

    private sealed class MemoryAiAssistantSettingsStore : IAiAssistantSettingsStore
    {
        private AiAssistantSettings _settings = new();
        public AiAssistantSettings Load() => _settings;
        public void Save(AiAssistantSettings settings) => _settings = settings;
    }

    private sealed class MemoryRecentFilesStore : IRecentFilesStore
    {
        private IReadOnlyList<string> _files = [];
        public IReadOnlyList<string> Load() => _files;
        public void Save(IReadOnlyList<string> files) => _files = files;
    }

    private sealed class NullUpdateCheckService : ICadUpdateCheckService
    {
        public bool IsDisabled => true;
        public string CurrentVersion => "0.2.2";
        public Task<CadUpdateCheckResult?> CheckIfDueAsync(CancellationToken cancellationToken = default) => Task.FromResult<CadUpdateCheckResult?>(null);
        public Task<CadUpdateCheckResult> CheckNowAsync(CancellationToken cancellationToken = default) => Task.FromResult(new CadUpdateCheckResult(CadUpdateCheckStatus.Disabled, CurrentVersion));
        public bool OpenReleasePage(Uri? releasePage) => false;
    }

    private sealed class NullMcpService : ICadMcpService
    {
        public CadMcpStatus Status => new(CadMcpState.Stopped);
        public event EventHandler? StatusChanged { add { } remove { } }
        public Task ConfigureAsync(bool enabled, int port, string? accessToken = null) => Task.CompletedTask;
    }

    private sealed class NullCodexClient : ICodexAgentClient
    {
        public Task<IReadOnlyList<string>> GetModelsAsync(CodexAgentOptions options, CancellationToken cancellationToken = default) => Task.FromResult<IReadOnlyList<string>>([]);
        public Task<CodexAgentRunResult> RunAsync(CodexAgentRunRequest request, Func<AgentRunEvent, ValueTask>? reportEvent = null, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task ResetConversationAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
    }

    private sealed class NullFileDialogService : IFileDialogService
    {
        public string? SaveAsD2cad(string fileName) => null;
        public string? ChooseCompatibleCopyPath(string fileName) => null;
        public string? OpenD2cadFile() => null;
        public string? OpenFile() => null;
        public string? OpenImageFile() => null;
        public string? OpenDxfFile() => null;
        public string? ExportDxfFile(string fileName) => null;
        public string? ExportSvgFile(string fileName) => null;
        public string? ExportPdfFile(string fileName) => null;
        public string? ExportPngFile(string fileName) => null;
    }

    private sealed class NullFileLocationService : IFileLocationService
    {
        public bool CanOpenContainingFolder(string? filePath) => false;
        public void OpenContainingFolder(string filePath) { }
    }

    private sealed class NullClipboardService : IClipboardTextService
    {
        public string? LoadFromClipboard() => null;
        public Task SetTextAsync(string text) => Task.CompletedTask;
    }

    private sealed class NullOleService : IOleHostService
    {
        public CadOleImportData? LoadFromClipboard() => null;
        public CadOleDrawData? DrawOleObject(Guid sessionId, CadOleDrawRequest request) => null;
        public void BeginEdit(Guid sessionId, EntityId entityId, byte[] oleBytes, string objectName) { }
        public void EndEditSession(Guid sessionId, EntityId entityId) { }
        public void EndEditSessions(Guid sessionId) { }
        public void ReleaseRenderSession(Guid sessionId, EntityId entityId) { }
        public void ReleaseTransientRenderSession(Guid sessionId, Guid renderId) { }
        public void ReleaseRenderSessions(Guid sessionId) { }
    }

    private sealed class NullPrintService : ICadPrintService
    {
        public Task<CadPrintResult> PrintAsync(CadPrintRequest request, Action? onPrintStarted = null, Action<bool>? onBusyChanged = null, CancellationToken ct = default) =>
            Task.FromResult(CadPrintResult.Submitted(Task.FromResult(new CadPrintCompletion(CadPrintCompletionStatus.Completed))));
    }
}
