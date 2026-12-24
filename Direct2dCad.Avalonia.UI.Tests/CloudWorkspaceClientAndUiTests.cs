using System.Globalization;
using System.Text;
using AvalonDock.Core;
using AvalonDock.Mvvm;
using CommunityToolkit.Mvvm.DependencyInjection;
using DialogHostAvalonia;
using Direct2dCad.Agent;
using Direct2dCad.Agent.Codex;
using Direct2dCad.AI.Contracts;
using Direct2dCad.AI.LmStudio;
using Direct2dCad.Application.Platform;
using Direct2dCad.Avalonia.Controls;
using Direct2dCad.Avalonia.Services;
using Direct2dCad.Avalonia.Views;
using Direct2dCad.Client.Common.Settings;
using Direct2dCad.Cloud.Contracts;
using Direct2dCad.CommandLine;
using Direct2dCad.Db;
using Direct2dCad.Db.Cad;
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
using global::Avalonia.Headless;
using global::Avalonia.Threading;
using global::Avalonia.VisualTree;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http.Connections;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace Direct2dCad.Avalonia.UI.Tests;

[Collection(AvaloniaUiCollection.Name)]
public sealed class CloudWorkspaceClientAndUiTests(AvaloniaHeadlessFixture headless)
{
    [Fact]
    public Task CloudWorkspaceServiceHandlesAuthOpenCtrlSAutoSyncConflictRestoreAndExport() =>
        headless.DispatchAsync(async () =>
        {
            using var backend = new InProcessCloudServer();
            await using var scope = BuildBrowserLikeServiceProvider(backend, out var cloud, out var store, out var host, out var snackbar);
            var main = scope.GetRequiredService<MainViewModel>();

            var toastMessages = new List<string>();
            snackbar.Message += toastMessages.Add;

            // 1. Register & persist session.
            await cloud.RegisterAsync(backend.BaseUrl, "ui-a@cad.test", "Alice", "pass1234");
            Assert.True(cloud.IsSignedIn);
            Assert.NotNull(cloud.SelectedWorkspace);
            Assert.False(string.IsNullOrWhiteSpace(store.Saved.AccessToken));

            // 2. Restore session into a brand-new CloudWorkspaceService instance from persisted store.
            await using var restored = backend.CreateCloudService(store, snackbar);
            await restored.TryRestoreSessionAsync();
            Assert.True(restored.IsSignedIn);
            Assert.Equal("Alice", restored.Session!.User.DisplayName);

            // 3. Create drawing, open in MainViewModel, draw a line, save locally, and trigger Ctrl+S auto-sync.
            var created = await cloud.CreateDrawingAsync("CloudBracket");
            await cloud.OpenDrawingInEditorAsync(main, created);
            var tab = main.CurrentEditorTabViewModel;
            Assert.NotNull(tab);
            Assert.True(cloud.TryGetBindingForPath(tab!.CurrentFilePath, out var binding));
            Assert.Equal(1, binding!.Version);

            tab.CadDocumentViewModel.CadEditor.Document.AddLine(new CadPointD(0, 0), new CadPointD(120, 45));
            await new CadDocumentStorage().SaveAsync(tab.CadDocumentViewModel.CadEditor.Document, tab.CurrentFilePath!);

            var synced = await cloud.TrySyncSavedFileAsync(tab.CurrentFilePath!);
            Assert.True(synced);
            Assert.Equal(2, binding.Version);
            Assert.Contains(toastMessages, m => m.Contains("Synced 'CloudBracket' to cloud (v2)", StringComparison.Ordinal));

            // 4. Simulate concurrent remote v3 push -> next stale local sync must report conflict cleanly.
            using var otherClient = backend.CreateApiClient(cloud.Session!.AccessToken);
            var remoteBytes = await File.ReadAllBytesAsync(tab.CurrentFilePath!);
            var remoteV3 = await otherClient.UploadDrawingContentAsync(binding.WorkspaceId, binding.DrawingId, remoteBytes, expectedVersion: 2, "Remote edit");
            Assert.Equal(3, remoteV3.Version);

            var conflictHandled = await cloud.TrySyncSavedFileAsync(tab.CurrentFilePath!);
            Assert.True(conflictHandled);
            Assert.Contains(toastMessages, m => m.Contains("Cloud sync blocked", StringComparison.Ordinal));

            // 5. Restore revision v1 -> creates v4.
            var restoredRev = await cloud.RestoreRevisionAsync(created.Id, 1);
            Assert.Equal(4, restoredRev.Version);

            // 6. Push a brand-new untitled tab directly to Cloud.
            main.NewCommand.Execute(null);
            var pushResult = await cloud.PushActiveTabToCloudAsync(main, "NewTabFromUi", "First cloud push");
            Assert.Equal(2, pushResult.Version);

            // 7. Server-side PDF export delivers valid %PDF- bytes through ICadCloudStorageStore.
            await cloud.ExportDrawingAsync(created, CloudExportFormat.Pdf);
            var exported = Assert.Single(store.Exports);
            Assert.EndsWith(".pdf", exported.FileName, StringComparison.OrdinalIgnoreCase);
            Assert.StartsWith("%PDF-", Encoding.ASCII.GetString(exported.Bytes, 0, 5));

            // 8. Sign out clears session & token.
            await cloud.SignOutAsync();
            Assert.False(cloud.IsSignedIn);
            Assert.Null(store.Saved.AccessToken);
        });

    [Fact]
    public Task MainViewBrowserSingleViewModeRendersSkiaAlignedSwitchesLanguageAndOpensCloudDialog() =>
        headless.DispatchAsync(async () =>
        {
            var prevCulture = CultureInfo.CurrentCulture;
            var prevUiCulture = CultureInfo.CurrentUICulture;
            using var backend = new InProcessCloudServer();
            await using var scope = BuildBrowserLikeServiceProvider(backend, out var cloud, out _, out var host, out var snackbar);
            var main = scope.GetRequiredService<MainViewModel>();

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
                    TitleText = "Direct2dCad · Web",
                    OpenCloudWorkspace = () => _ = cloud.OpenDialogAsync(main)
                });
            host.AttachView(mainView);

            var window = new Window
            {
                Width = 1280,
                Height = 800,
                Content = mainView
            };
            window.Show();
            mainView.OnHostOpened();
            try
            {
                await DrainUiAsync();

                // 1. Create a drawing and add a bright lime filled rectangle centered at world origin.
                main.NewCommand.Execute(null);
                await DrainUiAsync();
                var tab = main.CurrentEditorTabViewModel!;
                var editor = tab.CadDocumentViewModel.CadEditor;
                var doc = editor.Document;
                var layerId = doc.CreateLayer("Bright", CadColor.FromRgb(0, 255, 64), CadLineWeight.Default);
                var fillId = doc.CreateSolidFillStyle("SolidLime", CadColor.FromRgb(0, 255, 64));
                editor.AddCircle(CadPointD.Origin, 35, layerId: layerId, fillStyleId: fillId);

                var canvas = mainView.GetVisualDescendants().OfType<CadCanvas>().Single();
                var canvasBounds = canvas.Bounds;
                Assert.True(canvasBounds.Width > 300 && canvasBounds.Height > 200, $"Unexpected canvas bounds: {canvasBounds}");

                // Center viewport at world (0, 0) -> local DIP center of CadCanvas.
                tab.CadDocumentViewModel.CadEditor.Viewport.SetView(2.0, new CadPointD(canvasBounds.Width * 0.5, canvasBounds.Height * 0.5));
                tab.CadDocumentViewModel.RequestRender();
                await DrainUiAsync();

                // Capture real Skia headless framebuffer and verify exact pixel alignment inside CadCanvas!
                using (var frame = window.CaptureRenderedFrame())
                {
                    Assert.NotNull(frame);
                    Assert.Null(canvas.GpuFailure);
                    Assert.True(canvas.GpuPresentedFrames > 0, "Expected SkiaCanvasPresenter to render at least one leased GPU frame.");

                    var canvasOriginInWindow = global::Avalonia.VisualExtensions.TranslatePoint(canvas, new global::Avalonia.Point(0, 0), window)!.Value;
                    var centerInWindow = global::Avalonia.VisualExtensions.TranslatePoint(canvas, new global::Avalonia.Point(canvasBounds.Width * 0.5, canvasBounds.Height * 0.5), window)!.Value;
                    // Confirm CadCanvas is indeed offset from window (0, 0) by dock panels & ribbon (just like Browser!).
                    Assert.True(canvasOriginInWindow.X > 100 && canvasOriginInWindow.Y > 80,
                        $"Expected CadCanvas offset by dock/ribbon chrome, got {canvasOriginInWindow}.");

                    // Sample 25px off the exact origin crosshair so the origin axis lines do not mask the filled lime entity.
                    var sampleX = Math.Clamp((int)Math.Round(centerInWindow.X) + 25, 0, frame!.PixelSize.Width - 1);
                    var sampleY = Math.Clamp((int)Math.Round(centerInWindow.Y) + 25, 0, frame.PixelSize.Height - 1);
                    var (r, g, b) = ReadRgbPixel(frame, sampleX, sampleY);
                    Assert.True(g > 200 && r < 40,
                        $"Expected bright lime entity aligned inside CadCanvas at ({sampleX}, {sampleY}) [origin={canvasOriginInWindow}], got RGB({r},{g},{b}).");

                    // Confirm outside the ±70px filled circle is NOT lime (no dock/ribbon translation drift).
                    var outsideX = Math.Clamp((int)Math.Round(centerInWindow.X) - 100, 0, frame.PixelSize.Width - 1);
                    var outsideY = Math.Clamp((int)Math.Round(centerInWindow.Y) - 100, 0, frame.PixelSize.Height - 1);
                    var (or_, og, ob) = ReadRgbPixel(frame, outsideX, outsideY);
                    Assert.True(og < 120,
                        $"Expected canvas background outside rectangle at ({outsideX}, {outsideY}), got RGB({or_},{og},{ob}).");
                }

                // 2. Switch UI language to Simplified Chinese (2052) and verify live UI controls localize.
                main.ChangeCultureCommand.Execute("2052");
                await DrainUiAsync();
                var panelsMenu = mainView.FindControl<MenuItem>("PanelsMenu")!;
                Assert.Equal(Direct2dCad.Lang.CadUiText.Get(Direct2dCad.Lang.LangKeys.KeysMenuView), panelsMenu.Header?.ToString());
                Assert.NotEqual("View", panelsMenu.Header?.ToString());

                // 3. Click the Cloud button in the title bar and verify CloudWorkspaceDialog opens in DialogHost.
                var cloudButton = mainView.FindControl<Button>("CloudWorkspaceButton")!;
                Assert.True(cloudButton.IsVisible);
                cloudButton.RaiseEvent(new global::Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
                await DrainUiAsync();

                Assert.True(DialogHost.IsDialogOpen("Root"), "Expected clicking CloudWorkspaceButton to open DialogHost.");
                var cloudDialog = mainView.RootDialogHost.GetVisualDescendants().OfType<CloudWorkspaceDialog>().FirstOrDefault()
                                  ?? mainView.RootDialogHost.DialogContent as CloudWorkspaceDialog;
                Assert.NotNull(cloudDialog);

                DialogHost.Close("Root");
                await DrainUiAsync();
            }
            finally
            {
                mainView.Shutdown();
                window.Close();
                CultureInfo.CurrentCulture = prevCulture;
                CultureInfo.CurrentUICulture = prevUiCulture;
                CultureInfo.DefaultThreadCurrentCulture = prevCulture;
                CultureInfo.DefaultThreadCurrentUICulture = prevUiCulture;
                Loc.Refresh();
            }
        });

    private static readonly SwitchingServiceProvider SharedIocProxy = RegisterIocProxy();

    private static SwitchingServiceProvider RegisterIocProxy()
    {
        var proxy = new SwitchingServiceProvider();
        Ioc.Default.ConfigureServices(proxy);
        return proxy;
    }

    private static ServiceProvider BuildBrowserLikeServiceProvider(
        InProcessCloudServer backend,
        out CloudWorkspaceService cloud,
        out MemoryCloudStorageStore cloudStore,
        out CadHostAccessor host,
        out SnackbarService snackbar)
    {
        host = new CadHostAccessor();
        cloudStore = new MemoryCloudStorageStore(backend.BaseUrl);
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
        services.AddSingleton<ICadCloudStorageStore>(cloudStore);
        services.AddSingleton<SnackbarService>();
        services.AddSingleton<ISnackbarService>(sp => sp.GetRequiredService<SnackbarService>());
        services.AddSingleton(sp => backend.CreateCloudService(
            sp.GetRequiredService<ICadCloudStorageStore>(),
            sp.GetRequiredService<ISnackbarService>()));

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
        SharedIocProxy.Current = provider;
        cloud = provider.GetRequiredService<CloudWorkspaceService>();
        snackbar = provider.GetRequiredService<SnackbarService>();
        return provider;
    }

    private sealed class SwitchingServiceProvider : IServiceProvider
    {
        public IServiceProvider? Current { get; set; }
        public object? GetService(Type serviceType) => Current?.GetService(serviceType);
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

    private static (byte R, byte G, byte B) ReadRgbPixel(global::Avalonia.Media.Imaging.WriteableBitmap frame, int x, int y)
    {
        using var locked = frame.Lock();
        var pixel = new byte[4];
        System.Runtime.InteropServices.Marshal.Copy(locked.Address + y * locked.RowBytes + x * 4, pixel, 0, 4);
        return frame.Format == global::Avalonia.Platform.PixelFormats.Rgba8888
            ? (pixel[0], pixel[1], pixel[2])
            : (pixel[2], pixel[1], pixel[0]);
    }

    private sealed class InProcessCloudServer : IDisposable
    {
        private readonly string _tempRoot;
        private readonly WebApplicationFactory<Program> _factory;

        public string BaseUrl => _factory.Server.BaseAddress.ToString().TrimEnd('/');

        public InProcessCloudServer()
        {
            _tempRoot = Path.Combine(Path.GetTempPath(), "d2dcad-ui-cloud-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(_tempRoot);
            _factory = new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
            {
                builder.UseEnvironment("Development");
                builder.ConfigureAppConfiguration((_, config) =>
                {
                    config.AddInMemoryCollection(new Dictionary<string, string?>
                    {
                        ["CadCloud:DatabaseProvider"] = "Sqlite",
                        ["CadCloud:ConnectionString"] = $"Data Source={Path.Combine(_tempRoot, "cloud.db")}",
                        ["CadCloud:BlobStorageRoot"] = Path.Combine(_tempRoot, "blobs"),
                        ["CadCloud:JwtSigningKey"] = "Direct2dCad-Avalonia-UI-Test-Signing-Key-2026-32BytesMin!",
                        ["CadCloud:AllowSelfRegistration"] = "true"
                    });
                });
            });
            _ = _factory.Server;
        }

        public CadCloudApiClient CreateApiClient(string? token = null)
        {
            var http = _factory.CreateClient();
            var client = new CadCloudApiClient(http.BaseAddress!.ToString(), http);
            if (!string.IsNullOrWhiteSpace(token))
                client.SetAccessToken(token);
            return client;
        }

        public CloudWorkspaceService CreateCloudService(ICadCloudStorageStore store, ISnackbarService snackbar) =>
            new(
                store,
                snackbar,
                _ => CreateApiClient(),
                (uri, tokenProvider) => new CadCloudRealtimeClient(
                    uri,
                    tokenProvider,
                    options =>
                    {
                        options.HttpMessageHandlerFactory = _ => _factory.Server.CreateHandler();
                        options.Transports = HttpTransportType.LongPolling;
                    }));

        public void Dispose()
        {
            _factory.Dispose();
            try
            {
                if (Directory.Exists(_tempRoot))
                    Directory.Delete(_tempRoot, recursive: true);
            }
            catch
            {
                // Best-effort cleanup.
            }
        }
    }

    private sealed class MemoryCloudStorageStore(string defaultServerUrl) : ICadCloudStorageStore
    {
        public string DefaultServerUrl { get; } = defaultServerUrl;
        public CloudConnectionSettings Saved { get; private set; } = new(defaultServerUrl);
        public List<(string FileName, string MimeType, byte[] Bytes)> Exports { get; } = [];

        public CloudConnectionSettings Load() => Saved;
        public void Save(CloudConnectionSettings settings) => Saved = settings;

        public Task SaveExportedFileAsync(string fileName, string mimeType, byte[] bytes, CancellationToken ct = default)
        {
            Exports.Add((fileName, mimeType, bytes));
            return Task.CompletedTask;
        }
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

        public IToolbox[] Resolve(IServiceProvider sp) => [.. _resolvers.Select(r => r(sp))];
    }

    private sealed class MemoryUserSettingsStore : IUserSettingsStore
    {
        private CadUserSettings _settings = new();
        public CadUserSettings Load() => _settings;
        public void Save(CadUserSettings settings) => _settings = settings;
    }

    private sealed class MemoryWorkspaceSettingsStore : IWorkspaceSettingsStore
    {
        private readonly Dictionary<string, CadDocumentWorkspaceSettings> _map = new(StringComparer.OrdinalIgnoreCase);
        public CadDocumentWorkspaceSettings LoadDocument(string path) => _map.TryGetValue(path, out var s) ? s : new();
        public void SaveDocument(string path, CadDocumentWorkspaceSettings s) => _map[path] = s;
    }

    private sealed class MemoryToolboxLayoutSettingsStore : IToolboxLayoutSettingsStore
    {
        private readonly Dictionary<string, CadToolboxState> _map = new(StringComparer.OrdinalIgnoreCase);
        public CadToolboxState? Load(string id) => _map.TryGetValue(id, out var s) ? s : null;
        public void Save(IEnumerable<KeyValuePair<string, CadToolboxState>> items)
        {
            foreach (var (k, v) in items) _map[k] = v;
        }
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
        public void Save(IReadOnlyList<string> files) => _files = [.. files];
    }

    private sealed class NullUpdateCheckService : ICadUpdateCheckService
    {
        public bool IsDisabled => true;
        public string CurrentVersion => "0.2.2";
        public Task<CadUpdateCheckResult?> CheckIfDueAsync(CancellationToken ct = default) => Task.FromResult<CadUpdateCheckResult?>(null);
        public Task<CadUpdateCheckResult> CheckNowAsync(CancellationToken ct = default) =>
            Task.FromResult(new CadUpdateCheckResult(CadUpdateCheckStatus.Disabled, CurrentVersion));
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
        public Task<IReadOnlyList<string>> GetModelsAsync(CodexAgentOptions options, CancellationToken ct = default) => Task.FromResult<IReadOnlyList<string>>([]);
        public Task<CodexAgentRunResult> RunAsync(CodexAgentRunRequest req, Func<AgentRunEvent, ValueTask>? report = null, CancellationToken ct = default) =>
            throw new NotSupportedException();
        public Task ResetConversationAsync(CancellationToken ct = default) => Task.CompletedTask;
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
        public void BeginEdit(Guid sessionId, EntityId entityId, byte[] oleBytes, string objectName) => throw new NotSupportedException();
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
