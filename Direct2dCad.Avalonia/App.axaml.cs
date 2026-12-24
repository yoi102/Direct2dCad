using AvalonDock.Core;
using AvalonDock.Mvvm;
using CommunityToolkit.Mvvm.DependencyInjection;
using Direct2dCad.Application.Platform;
using Direct2dCad.Avalonia.Controls;
using Direct2dCad.Avalonia.Services;
using Direct2dCad.Desktop;
using Direct2dCad.Rendering;
using Direct2dCad.Rendering.Skia;
using Direct2dCad.ViewModels;
using Direct2dCad.ViewModels.Services.Platform;
using Direct2dCad.ViewModels.Services.Platform.Notifications;
using Direct2dCad.ViewModels.Services.Platform.Printing;
using Direct2dCad.ViewModels.Toolboxes;
using global::Avalonia.Controls.ApplicationLifetimes;
using global::Avalonia.Markup.Xaml;
using Microsoft.Extensions.DependencyInjection;

namespace Direct2dCad.Avalonia;

public partial class App : global::Avalonia.Application
{
    private ServiceProvider? _services;
    private readonly MainWindowAccessor _mainWindow = new();
#if SMOKE_TESTS
    /// <summary>For the offscreen GPU probe, which checks that it never created the application window.</summary>
    internal IMainWindowAccessor MainWindowAccessor => _mainWindow;
#endif
    public override void Initialize() => AvaloniaXamlLoader.Load(this);
    public override void OnFrameworkInitializationCompleted()
    {
        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
        {
            Direct2DCanvasPresenter.Register();
            WindowsHighContrast.Install();
            CadPlatformHooks.ClipboardHasAttachment = ClipboardTextService.HasAttachment;
            var useSkiaRenderer = desktop.Args?.Any(a => string.Equals(a, "--renderer=skia", StringComparison.OrdinalIgnoreCase)) == true;
            var services = new ServiceCollection();
            var settings = SettingsPath.Location;
            services.AddDirect2dCadDesktop(new CadDesktopHostOptions
            {
                CreateUiSynchronizationContext = () => new global::Avalonia.Threading.AvaloniaSynchronizationContext(
                    global::Avalonia.Threading.Dispatcher.UIThread, global::Avalonia.Threading.DispatcherPriority.Normal),
                Settings = settings,
                AiSettingsPath = settings.GetPath("ai-assistant-settings.json"),
                // Until Avalonia saves its own files it reads the WPF host's (one way: WPF's files are never written).
                UserSettingsFallbackPath = settings.IsOverridden ? null : SettingsPath.WpfUserSettingsPath,
                WorkspaceSettingsFallbackPath = settings.IsOverridden ? null : SettingsPath.WpfSettingsPath("workspace-settings.json"),
                ToolboxSettingsFallbackPath = settings.IsOverridden ? null : SettingsPath.WpfSettingsPath("toolbox-settings.json"),
                AiSettingsFallbackPath = settings.IsOverridden ? null : SettingsPath.WpfAiSettingsPath,
            });
            if (useSkiaRenderer)
                services.AddSingleton<ICadRenderSessionFactory, SkiaCadRenderSessionFactory>();
            services.AddSingleton<IMainWindowAccessor>(_mainWindow);
            services.AddSingleton<ICadHostAccessor>(_mainWindow);
            services.AddSingleton<ICadCloudStorageStore, DesktopCloudStorageStore>();
            services.AddSingleton<CloudWorkspaceService>();
            services.AddSingleton<IApplicationCultureService, CultureService>();
            services.AddSingleton<IApplicationThemeService, ThemeService>();
            services.AddSingleton<IFileDialogService, FileDialogs>();
            services.AddSingleton<IFileLocationService, FileLocationService>();
            services.AddSingleton<IImageImportService, ImageImportService>();
            services.AddSingleton<ICadViewCaptureService, ViewCaptureService>();
            services.AddSingleton<IAiFileImportService, AiFileImportService>();
            services.AddSingleton<IClipboardTextService, ClipboardTextService>();
            services.AddSingleton<IOleHostService, OleHostService>();
            services.AddSingleton<ICadPrintService, WindowsPrintService>();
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
            var cloud = _services.GetRequiredService<CloudWorkspaceService>();
            var window = new MainWindow(
                _services.GetRequiredService<MainViewModel>(),
                _services.GetRequiredService<SnackbarService>(),
                _services.GetRequiredService<IToolboxLayoutSettingsStore>(),
                _services.GetRequiredService<IDialogService>(),
                cloud);
            _mainWindow.Attach(window);
            desktop.MainWindow = window;
            var isSmokeRun = desktop.Args?.Any(a => a is "--smoke-test" or "--smoke-test-headless") == true;
            if (!isSmokeRun)
                window.Opened += (_, _) => _ = cloud.TryRestoreSessionAsync();
            window.Opened += async (_, _) =>
            {
                try { await CadDesktopServices.StartMcpAsync(_services, desktop.Args ?? []); }
                catch (Exception exception) { AppCrashLog.Write(exception, "MCP startup"); }
            };
            // Drawings passed as arguments ("Open with", a shortcut) open once the window has settled.
            if (Direct2dCad.ViewModels.Start.CadStartFiles.ParseCommandLine(desktop.Args) is { Count: > 0 } files)
                window.Opened += (_, _) => global::Avalonia.Threading.Dispatcher.UIThread.Post(
                    async () =>
                    {
                        try { await _services.GetRequiredService<MainViewModel>().OpenFilesAsync(files); }
                        catch (Exception exception) { AppCrashLog.Write(exception, "Startup open files"); }
                    },
                    global::Avalonia.Threading.DispatcherPriority.Background);
#if SMOKE_TESTS
            if (desktop.Args is { } args && Array.FindIndex(args, a => a is "--smoke-test" or "--smoke-test-headless") is var index && index >= 0)
            {
                var output = Path.GetFullPath(args.Length > index + 1 ? args[index + 1] : Path.Combine(AppContext.BaseDirectory, "native-smoke.json"));
                window.Opened += (_, _) => global::Avalonia.Threading.Dispatcher.UIThread.Post(
                    async () => await NativeSmoke.RunAsync(window, _services, output));
            }
#endif
            desktop.Exit += (_, _) => CadDesktopServices.DisposeServices(_services);
        }
        base.OnFrameworkInitializationCompleted();
    }

    /// <summary>Registers each catalog toolbox as a singleton and hands them to the dock service in catalog order.</summary>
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
