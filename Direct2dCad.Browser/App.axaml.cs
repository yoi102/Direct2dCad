using System.Runtime.Versioning;
using AvalonDock.Core;
using AvalonDock.Mvvm;
using CommunityToolkit.Mvvm.DependencyInjection;
using Direct2dCad.Agent.Codex;
using Direct2dCad.AI.Contracts;
using Direct2dCad.AI.LmStudio;
using Direct2dCad.Application.Platform;
using Direct2dCad.Avalonia;
using Direct2dCad.Avalonia.Services;
using Direct2dCad.Browser.Services;
using Direct2dCad.CommandLine;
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
using global::Avalonia.Controls.ApplicationLifetimes;
using global::Avalonia.Markup.Xaml;
using Microsoft.Extensions.DependencyInjection;

namespace Direct2dCad.Browser;

[SupportedOSPlatform("browser")]
public partial class App : global::Avalonia.Application
{
    private ServiceProvider? _services;
    private readonly CadHostAccessor _host = new();

    public override void Initialize() => AvaloniaXamlLoader.Load(this);

    public override void OnFrameworkInitializationCompleted()
    {
        if (ApplicationLifetime is ISingleViewApplicationLifetime singleView)
        {
            BrowserFontBootstrap.RegisterBundledFonts();

            var services = new ServiceCollection();
            services.AddViewModels();
            services.AddCadMessagePipe();
            services.AddSingleton(CadRenderResourceBudget.Shared);
            services.AddSingleton<ICadRenderSessionFactory, SkiaCadRenderSessionFactory>();

            services.AddSingleton<IUserSettingsStore, BrowserUserSettingsStore>();
            services.AddSingleton<IWorkspaceSettingsStore, BrowserWorkspaceSettingsStore>();
            services.AddSingleton<IToolboxLayoutSettingsStore, BrowserToolboxLayoutSettingsStore>();
            services.AddSingleton<IAiAssistantSettingsStore, BrowserAiAssistantSettingsStore>();
            services.AddSingleton<IRecentFilesStore, BrowserRecentFilesStore>();
            services.AddSingleton<ICadUpdateCheckService, BrowserUpdateCheckService>();

            services.AddSingleton<ICadMessageLog, CadMessageLog>();
            services.AddSingleton<ICadCommandLineService, CadCommandLineService>();
            services.AddSingleton<ICadMcpService, BrowserMcpService>();

            services.AddSingleton(_ => new HttpClient { Timeout = TimeSpan.FromMinutes(10) });
            services.AddSingleton<IAiChatClient, LmStudioChatClient>();
            services.AddSingleton<ICodexAgentClient, BrowserCodexAgentClient>();

            services.AddSingleton<ICadHostAccessor>(_host);
            services.AddSingleton<ICadCloudStorageStore, BrowserCloudStorageStore>();
            services.AddSingleton<CloudWorkspaceService>();
            services.AddSingleton<IApplicationCultureService, CultureService>();
            services.AddSingleton<IApplicationThemeService, ThemeService>();
            services.AddSingleton<BrowserFileDialogService>();
            services.AddSingleton<IFileDialogService>(sp => sp.GetRequiredService<BrowserFileDialogService>());
            services.AddSingleton<IFileLocationService, BrowserFileLocationService>();
            services.AddSingleton<IImageImportService, SkiaImageImportService>();
            services.AddSingleton<ICadViewCaptureService, SkiaViewCaptureService>();
            services.AddSingleton<IAiFileImportService, SkiaAiFileImportService>();
            services.AddSingleton<IClipboardTextService, BrowserClipboardTextService>();
            services.AddSingleton<IOleHostService, BrowserOleHostService>();
            services.AddSingleton<ICadPrintService, BrowserPrintService>();
            services.AddSingleton<IDialogService, DialogService>();
            services.AddSingleton<ISystemFontCatalog, FontCatalog>();
            services.AddSingleton<SnackbarService>();
            services.AddSingleton<ISnackbarService>(sp => sp.GetRequiredService<SnackbarService>());
            services.AddSingleton<IAccessibilityAnnouncer, AccessibilityAnnouncer>();
            AccessibleButtonNames.Install();
            CadPanelKeyboard.Install();
            services.AddSingleton<IToolboxIconProvider, IconProvider>();

            var toolboxes = new ToolboxRegistrar(services);
            CadToolboxCatalog.Register(toolboxes);
            services.AddSingleton<IDockLayoutService>(sp => new DockLayoutService(toolboxes.Resolve(sp)));
            services.AddSingleton<SideToggleManager>();

            _services = services.BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = true });
            Ioc.Default.ConfigureServices(_services);

            var mainModel = _services.GetRequiredService<MainViewModel>();
            var cloud = _services.GetRequiredService<CloudWorkspaceService>();
            var fileDialogs = _services.GetRequiredService<BrowserFileDialogService>();
            var mainView = new MainView(
                mainModel,
                _services.GetRequiredService<SnackbarService>(),
                _services.GetRequiredService<IToolboxLayoutSettingsStore>(),
                _services.GetRequiredService<IDialogService>(),
                new MainViewHostOptions
                {
                    AllowFloatingDockWindows = false,
                    ShowWindowCaptionReserve = false,
                    ShowTopmostToggle = false,
                    EnableRecoveryCapture = false,
                    EnableUpdateCheck = false,
                    TitleText = "Direct2dCad · Web",
                    LoadDockState = BrowserDockLayoutStore.Load,
                    SaveDockState = BrowserDockLayoutStore.Save,
                    OpenCloudWorkspace = () => _ = cloud.OpenDialogAsync(mainModel),
                    StageDroppedFileAsync = fileDialogs.StageDroppedFileAsync
                });
            _host.AttachView(mainView);
            singleView.MainView = mainView;
            mainView.OnHostOpened();
            BrowserInterop.HideSplash();
            _ = CompleteDeferredCjkFontLoadAsync(mainView);
            _ = cloud.TryRestoreSessionAsync();
        }

        base.OnFrameworkInitializationCompleted();
    }

    private static async Task CompleteDeferredCjkFontLoadAsync(MainView mainView)
    {
        try
        {
            var collection = BrowserCjkFontCollection.Current;
            if (collection is null || collection.IsLoaded)
                return;

            if (!await BrowserInterop.AwaitCjkFontReadyAsync())
                return;

            var bytes = BrowserInterop.GetCjkFontBytes();
            if (bytes is not { Length: > 0 })
                return;

            collection.LoadBytes(bytes);
            BrowserFontBootstrap.RegisterCjkFontBytes(bytes);
            BrowserInterop.ClearCjkFontBytes();

            global::Avalonia.Threading.Dispatcher.UIThread.Post(() =>
            {
                Loc.Refresh();
                mainView.RefreshLocalizedPanels();
                mainView.InvalidateMeasure();
                mainView.InvalidateVisual();
            });
        }
        catch
        {
            // Optional deferred font fallback.
        }
    }

    private sealed class ToolboxRegistrar(IServiceCollection services) : ICadToolboxRegistrar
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
}
