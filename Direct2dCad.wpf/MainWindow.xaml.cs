using System.ComponentModel;
using System.Diagnostics;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using AvalonDock;
using AvalonDock.DependencyInjection;
using CommunityToolkit.Mvvm.DependencyInjection;
using Direct2dCad.ViewModels;
using Direct2dCad.ViewModels.Services.Events;
using Direct2dCad.ViewModels.Services.Platform;
using Direct2dCad.ViewModels.Toolboxes;
using Direct2dCad.wpf.Services.Application;
using Direct2dCad.wpf.Services.Input;
using Direct2dCad.wpf.Views.Toolboxes.EntityProperty;
using MessagePipe;

namespace Direct2dCad.wpf;

public partial class MainWindow
{
    private readonly MainViewModel _viewModel;
    private readonly ToolboxLayoutPersistenceService _toolboxLayoutPersistence;
    private readonly CadWindowShortcutRouter _keyboardShortcuts;
    private readonly DispatcherTimer _toolboxLayoutSaveTimer;
    private readonly CadPeriodicWork _recoveryCapture;
    private readonly IDisposable _themeSubscription;
    private readonly Dictionary<string, ICommand> _toolboxToggleCommands = new(StringComparer.Ordinal);
    private bool _isToolboxLayoutPersistenceActive;

    public MainWindow(MainViewModel viewModel, ISubscriber<ThemeChangedEvent> subscriber, IApplicationThemeService applicationThemeService,
        ToggleDockOptions dockOptions,
        ToolboxLayoutPersistenceService toolboxLayoutPersistence, WelcomeViewModel welcome)
    {
        InitializeComponent();
        InitializeStart(welcome);
        var dockTheme = new CadDockTheme(applicationThemeService.IsDarkTheme);
        dockTheme.InstallStableStyles(dockManager);
        dockManager.Theme = dockTheme;
        _viewModel = viewModel;
        _toolboxLayoutPersistence = toolboxLayoutPersistence;
        // Seed AvalonDock's ToggleDockingManager with fixed, KeyGestureConverter-safe defaults so
        // every toolbox always gets a toggle KeyBinding we can capture even if the user unbound or
        // customized it to a punctuation key before startup.
        SeedDefaultToolboxShortcutsForDockRegistration();
        Direct2dCad.ViewModels.Services.Input.CadShortcuts.Changed += OnShortcutsChanged;
        DataContext = _viewModel;
        _keyboardShortcuts = new(this, ResolveShortcutCommand,
            () => RootDialogHost.IsOpen || _viewModel.ApplicationExit.IsConfirming, TryCommitFocusedPropertyEdit,
            focused => CadEscapeHandler.Process(this, _viewModel.CurrentEditorTabViewModel?.CadDocumentViewModel, focused),
            focused => CadEnterHandler.Process(this, _viewModel.CurrentEditorTabViewModel?.CadDocumentViewModel, focused));

        _toolboxLayoutSaveTimer = new DispatcherTimer
        {
            Interval = TimeSpan.FromMilliseconds(600)
        };
        _toolboxLayoutSaveTimer.Tick += OnToolboxLayoutSaveTimerTick;
        _viewModel.LayoutService.AnchorableStateChanged += OnAnchorableStateChanged;
        dockManager.LayoutChanged += OnDockLayoutChanged;
        dockManager.ContentDocked += OnDockLayoutChanged;
        dockManager.ContentFloated += OnDockLayoutChanged;

        dockManager.ButtonSize = dockOptions.ButtonSize;
        dockManager.DefaultDockWidth = dockOptions.DefaultDockWidth;
        dockManager.DefaultDockHeight = dockOptions.DefaultDockHeight;
        dockManager.ShowHeaderMinimizeButton = dockOptions.ShowHeaderMinimizeButton;
        dockManager.ShowHeaderOptionsButton = dockOptions.ShowHeaderOptionsButton;

        if (Enum.TryParse<DockLayoutPriority>(dockOptions.LayoutPriority, out var priority))
        {
            dockManager.LayoutPriority = priority;
        }

        _recoveryCapture = _viewModel.CreateRecoveryCapture(exception => WpfCrashLog.Write(exception, "Recovery"));
        _themeSubscription = subscriber.Subscribe((h) =>
        {
            var dockDark = SystemParameters.HighContrast ? CadAccessibleTheme.IsSystemWindowDark() : h.IsDark;
            if (dockManager.Theme is not CadDockTheme theme || theme.IsDark != dockDark)
                dockManager.Theme = new CadDockTheme(dockDark);
        });
        Closing += OnWindowClosing;
        Loaded += (_, _) => OnWindowLoaded(applicationThemeService);
        Deactivated += OnWindowDeactivated;
        Closed += OnWindowClosed;
    }

    private void OnWindowLoaded(IApplicationThemeService applicationThemeService)
    {
        var dockDark = SystemParameters.HighContrast ? CadAccessibleTheme.IsSystemWindowDark() : applicationThemeService.IsDarkTheme;
        if (dockManager.Theme is not CadDockTheme theme || theme.IsDark != dockDark)
            dockManager.Theme = new CadDockTheme(dockDark);

        _toolboxLayoutPersistence.Restore(
            dockManager,
            _viewModel.LayoutService.Anchorables);
        CaptureToolboxToggleCommands();
        ApplyToolboxShortcuts();
        _isToolboxLayoutPersistenceActive = true;
        _viewModel.ShowRecoveryAtStartup();
        _recoveryCapture.Start();
        // In the background, at most once a day; it does not hold up the window.
        _viewModel.CheckForUpdatesAtStartup();
    }

    private void OnShortcutsChanged(object? sender, EventArgs e)
    {
        if (Dispatcher.CheckAccess())
            ApplyToolboxShortcuts();
        else
            Dispatcher.BeginInvoke(ApplyToolboxShortcuts);
    }

    private void SeedDefaultToolboxShortcutsForDockRegistration()
    {
        foreach (var toolbox in _viewModel.LayoutService.Anchorables.OfType<CadToolboxViewModelBase>())
        {
            var defaultShortcut = Direct2dCad.ViewModels.Services.Input.CadShortcuts.Defaults
                .FirstOrDefault(s => s.ToolboxId == toolbox.ContentId);
            if (defaultShortcut is not null)
                toolbox.Shortcut = defaultShortcut.DisplayGesture;
        }
    }

    private void ApplyToolboxShortcuts()
    {
        foreach (var toolbox in _viewModel.LayoutService.Anchorables.OfType<CadToolboxViewModelBase>())
        {
            var shortcut = CadShortcutCatalog.All.FirstOrDefault(s => s.ToolboxId == toolbox.ContentId);
            toolbox.Shortcut = shortcut?.DisplayGesture ?? string.Empty;
        }
    }

    private void CaptureToolboxToggleCommands()
    {
        var bindings = InputBindings.OfType<KeyBinding>().ToArray();
        if (bindings.Length == 0)
            return;

        foreach (var toolbox in _viewModel.LayoutService.Anchorables.OfType<CadToolboxViewModelBase>())
        {
            if (string.IsNullOrWhiteSpace(toolbox.ContentId) || _toolboxToggleCommands.ContainsKey(toolbox.ContentId))
                continue;
            var seed = Direct2dCad.ViewModels.Services.Input.CadShortcuts.Defaults
                .FirstOrDefault(s => s.ToolboxId == toolbox.ContentId);
            if (seed is null)
                continue;
            var match = bindings.FirstOrDefault(b =>
                CadShortcutCatalog.ToCadKey(b.Key) == seed.Key &&
                CadShortcutCatalog.ToCadModifiers(b.Modifiers) == seed.Modifiers);
            if (match?.Command is not null)
            {
                _toolboxToggleCommands[toolbox.ContentId] = match.Command;
                InputBindings.Remove(match);
            }
        }
    }

    private ICommand? ResolveShortcutCommand(CadShortcut shortcut)
    {
        if (shortcut.Action == CadShortcutAction.ToggleToolbox)
        {
            // Forward the framework's real toggle command, including auto-hide and
            // floating state, instead of implementing a second toolbox lifecycle.
            if (shortcut.ToolboxId is null)
                return null;
            if (!_toolboxToggleCommands.TryGetValue(shortcut.ToolboxId, out var cached))
            {
                CaptureToolboxToggleCommands();
                _toolboxToggleCommands.TryGetValue(shortcut.ToolboxId, out cached);
            }
            return cached;
        }
        var tab = _viewModel.CurrentEditorTabViewModel;
        return shortcut.Action switch
        {
            CadShortcutAction.New => _viewModel.NewCommand,
            CadShortcutAction.Open => _viewModel.OpenFileCommand,
            CadShortcutAction.Save => tab?.SaveFileCommand,
            CadShortcutAction.SaveAs => tab?.SaveAsFileCommand,
            CadShortcutAction.Print => tab?.PrintCommand,
            CadShortcutAction.CloseDocument => tab is null ? null : _viewModel.CloseCurrentEditorDocumentCommand,
            CadShortcutAction.OpenSettings => _viewModel.OpenUserSettingsDialogCommand,
            // The canvas gestures the router accepts outside the canvas (see CadWindowShortcutRouter).
            CadShortcutAction.Undo => tab?.UndoCommand,
            CadShortcutAction.Redo => tab?.RedoCommand,
            _ => null
        };
    }

    internal static bool TryCommitFocusedPropertyEdit(DependencyObject? focusedElement)
    {
        if (focusedElement is not TextBox { IsReadOnly: false } textBox)
            return true;

        var ancestors = new List<DependencyObject>();
        for (DependencyObject? current = textBox; current is not null;)
        {
            ancestors.Add(current);
            if (current is UserControl &&
                current.GetType().Namespace == typeof(EntityHeaderPropertySection).Namespace)
            {
                var expression = textBox.GetBindingExpression(TextBox.TextProperty);
                if (expression is not null &&
                    expression.ParentBinding.Mode is not (BindingMode.OneWay or BindingMode.OneTime))
                {
                    expression.UpdateSource();
                    if (expression.HasError)
                        return false;
                }
                return !ancestors.Any(Validation.GetHasError);
            }
            current = LogicalTreeHelper.GetParent(current) ??
                (current is Visual visual ? VisualTreeHelper.GetParent(visual) : null);
        }

        // Terminal drafts and on-canvas numeric input have their own submission
        // contracts, and are deliberately left untouched by document saving.
        return true;
    }

    private void OnAnchorableStateChanged(object? sender, EventArgs e)
        => ScheduleToolboxLayoutSave();

    private void OnToolboxLayoutSaveTimerTick(object? sender, EventArgs e)
    {
        _toolboxLayoutSaveTimer.Stop();
        PersistToolboxLayout();
    }

    private void OnWindowDeactivated(object? sender, EventArgs e)
    {
        if (_isToolboxLayoutPersistenceActive && !_viewModel.ApplicationExit.IsAuthorized)
            PersistToolboxLayout();
    }

    private void OnWindowClosed(object? sender, EventArgs e)
    {
        Direct2dCad.ViewModels.Services.Input.CadShortcuts.Changed -= OnShortcutsChanged;
        _keyboardShortcuts.Dispose();
        _recoveryCapture.Dispose();
        _themeSubscription.Dispose();
        _viewModel.OpenOperation.Dispose();
        _isToolboxLayoutPersistenceActive = false;
        _toolboxLayoutSaveTimer.Stop();
        _toolboxLayoutSaveTimer.Tick -= OnToolboxLayoutSaveTimerTick;
        _viewModel.LayoutService.AnchorableStateChanged -= OnAnchorableStateChanged;
        dockManager.LayoutChanged -= OnDockLayoutChanged;
        dockManager.ContentDocked -= OnDockLayoutChanged;
        dockManager.ContentFloated -= OnDockLayoutChanged;
        Deactivated -= OnWindowDeactivated;
        Closed -= OnWindowClosed;
    }

    private void OnDockLayoutChanged(object? sender, EventArgs e) =>
        ScheduleToolboxLayoutSave();

    private void ScheduleToolboxLayoutSave()
    {
        if (!_isToolboxLayoutPersistenceActive || _viewModel.ApplicationExit.IsAuthorized)
            return;

        _toolboxLayoutSaveTimer.Stop();
        _toolboxLayoutSaveTimer.Start();
    }

    private void PersistToolboxLayout()
    {
        _toolboxLayoutPersistence.Save(
            dockManager,
            _viewModel.LayoutService.Anchorables);
    }

    private void OnWindowClosing(object? sender, CancelEventArgs e)
    {
        if (!_viewModel.ApplicationExit.OnClosing(SaveLayoutForExitAsync, Close, ReportExitFailure))
            e.Cancel = true;
    }

    private Task SaveLayoutForExitAsync()
    {
        _toolboxLayoutSaveTimer.Stop();
        PersistToolboxLayout();
        return Task.CompletedTask;
    }

    private static void ReportExitFailure(Exception exception)
    {
        // The window stays open, as in the Avalonia host; Close can be retried.
        WpfCrashLog.Write(exception, "Exit confirmation");
        Ioc.Default.GetService<Direct2dCad.ViewModels.Services.Platform.Notifications.ICadMessageLog>()?.Add(
            exception.Message, Direct2dCad.ViewModels.Services.Platform.Notifications.CadMessageLevel.Error, "Exit");
    }

    private void IconClicked(object sender, RoutedEventArgs e)
    {
        Process.Start(new ProcessStartInfo("https://github.com/yoi102/Direct2dCad") { UseShellExecute = true });
    }

    private readonly HashSet<EditorTabViewModel> _closingDocuments = [];
    private readonly HashSet<EditorTabViewModel> _confirmedClosingDocuments = [];

    private async void dockManager_DocumentClosing(object? sender, DocumentClosingEventArgs e)
    {
        if (e.Document.Content is not EditorTabViewModel editorTabViewModel)
            return;
        if (_confirmedClosingDocuments.Remove(editorTabViewModel))
            return;

        e.Cancel = true;
        if (!_closingDocuments.Add(editorTabViewModel))
            return;
        try
        {
            var confirmed = await editorTabViewModel.ConfirmCloseAsync();
            if (!confirmed)
                return;
            _confirmedClosingDocuments.Add(editorTabViewModel);
            try
            {
                e.Document.Close();
            }
            finally
            {
                _confirmedClosingDocuments.Remove(editorTabViewModel);
            }
        }
        catch (Exception ex)
        {
            WpfCrashLog.Write(ex, "Document close");
            Ioc.Default.GetService<Direct2dCad.ViewModels.Services.Platform.Notifications.ICadMessageLog>()?.Add(
                ex.Message, Direct2dCad.ViewModels.Services.Platform.Notifications.CadMessageLevel.Error, "Close");
        }
        finally
        {
            _closingDocuments.Remove(editorTabViewModel);
        }
    }


}
