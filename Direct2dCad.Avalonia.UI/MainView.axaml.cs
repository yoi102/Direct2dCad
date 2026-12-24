using System.Collections.Specialized;
using System.ComponentModel;
using AvalonDock.Core;
using DialogHostAvalonia;
using Direct2dCad.Avalonia.Services;
using Direct2dCad.Client.Common.Settings;
using Direct2dCad.ViewModels;
using Direct2dCad.ViewModels.Services.Input;
using Direct2dCad.ViewModels.Services.Platform;
using Direct2dCad.ViewModels.Toolboxes;
using global::Avalonia.Controls;
using global::Avalonia.Input;
using global::Avalonia.Interactivity;
using global::Avalonia.Threading;

namespace Direct2dCad.Avalonia;

internal sealed record MainViewHostOptions
{
    public bool AllowFloatingDockWindows { get; init; } = true;
    public bool ShowWindowCaptionReserve { get; init; } = true;
    public bool ShowTopmostToggle { get; init; } = true;
    public bool EnableRecoveryCapture { get; init; } = true;
    public bool EnableUpdateCheck { get; init; } = true;
    public string TitleText { get; init; } = "Direct2dCad";
    public Func<NativeDockState?>? LoadDockState { get; init; }
    public Action<NativeDockState>? SaveDockState { get; init; }
    public Action<global::Avalonia.Point>? ShowApplicationMenu { get; init; }
    public Func<IReadOnlyList<global::Avalonia.Platform.Screen>>? GetScreens { get; init; }
    public Action? OpenCloudWorkspace { get; init; }
    public Func<ICadDroppedFile, CancellationToken, Task<string?>>? StageDroppedFileAsync { get; init; }
}

public partial class MainView : UserControl
{
    private readonly MainViewModel _model = null!;
    private readonly IToolboxLayoutSettingsStore _settings = null!;
    private readonly IDialogService _dialogs = null!;
    private readonly MainViewHostOptions _hostOptions = new();
    private readonly SnackbarService? _messages;
    private readonly Action<string>? _snackbarHandler;
    private readonly INotifyCollectionChanged? _documentsCollection;
    private readonly INotifyPropertyChanged? _layoutRoot;
    private readonly List<(INotifyPropertyChanged Source, PropertyChangedEventHandler Handler)> _toolboxSubscriptions = [];
    private readonly Dictionary<EditorTabViewModel, TabItem> _tabs = [];
    private readonly Dictionary<IToolbox, MenuItem> _toolMenuItems = [];
    private bool _closed;
    private object? _retainedDocumentTab;
    private bool _documentHostReattaching;
    private int _documentHostGeneration;
    private readonly DispatcherTimer _notificationTimer = new() { Interval = TimeSpan.FromSeconds(4) };
    private readonly CadPeriodicWork? _recoveryCapture;
    private CadDocumentViewModel? _statusDocument;

    internal MainViewModel Model => _model;
    internal DialogHost RootDialogHost => RootDialog;
    internal Task? PendingExitConfirmation => _model.ApplicationExit.Pending;

    public MainView() => InitializeComponent();

    internal MainView(
        MainViewModel model,
        SnackbarService messages,
        IToolboxLayoutSettingsStore settings,
        IDialogService dialogs,
        MainViewHostOptions? hostOptions = null)
    {
        InitializeComponent();
        _model = model;
        _messages = messages;
        _settings = settings;
        _dialogs = dialogs;
        _hostOptions = hostOptions ?? new MainViewHostOptions();
        DataContext = model;

        AppTitleText.Text = _hostOptions.TitleText;
        TopmostToggleButton.IsVisible = _hostOptions.ShowTopmostToggle;
        CloudWorkspaceButton.IsVisible = _hostOptions.OpenCloudWorkspace is not null;
        if (!_hostOptions.ShowWindowCaptionReserve)
            CommandBar.ColumnDefinitions = ColumnDefinitions.Parse("Auto,*,Auto,8");

        InitializeStart();
        if (Services.CanvasInputTrace.Enabled)
        {
            AppTitleText.Text = "Direct2dCad · " + (Environment.GetEnvironmentVariable("DIRECT2DCAD_CANVAS_PROBE_TITLE") ?? "右键诊断");
        }

        Documents.DetachedFromVisualTree += (_, _) =>
        {
            if (!_documentHostReattaching)
                _retainedDocumentTab = Documents.SelectedItem;
            _documentHostReattaching = true;
            _documentHostGeneration++;
        };
        Documents.AttachedToVisualTree += (_, _) =>
        {
            var generation = ++_documentHostGeneration;
            Dispatcher.UIThread.Post(() =>
            {
                if (_closed || generation != _documentHostGeneration || TopLevel.GetTopLevel(Documents) is null)
                    return;
                var selected = _model.CurrentEditorTabViewModel is { } active && _tabs.TryGetValue(active, out var activeTab)
                    ? activeTab
                    : _retainedDocumentTab;
                if (selected is not null && Documents.Items.Contains(selected))
                    Documents.SelectedItem = selected;
                _retainedDocumentTab = null;
                _documentHostReattaching = false;
                ApplyDocumentSelection();
            }, DispatcherPriority.Loaded);
        };

        if (model.LayoutService.Documents is INotifyCollectionChanged documents)
        {
            _documentsCollection = documents;
            documents.CollectionChanged += DocumentsChanged;
        }
        if (model.DockLayout is INotifyPropertyChanged root)
        {
            _layoutRoot = root;
            root.PropertyChanged += LayoutChanged;
        }
        model.PropertyChanged += ModelChanged;

        var toolViews = new List<(IToolbox Tool, Control View)>();
        foreach (var toolbox in model.LayoutService.Anchorables.OfType<IToolbox>())
        {
            var view = toolbox is EntityPropertiesToolboxViewModel properties
                ? new Views.PropertyInspector(properties)
                : KnownViews.Create(toolbox)!;
            toolViews.Add((toolbox, view));
            _toolTitles[toolbox] = toolbox.Title ?? string.Empty;
            if (toolbox is INotifyPropertyChanged changed)
            {
                PropertyChangedEventHandler handler = (_, e) =>
                {
                    if (e.PropertyName is "IsOpen" or "Zone")
                        UpdateToolPanels();
                };
                changed.PropertyChanged += handler;
                _toolboxSubscriptions.Add((changed, handler));
            }
            var menu = new MenuItem
            {
                Header = toolbox.Title,
                ToggleType = MenuItemToggleType.CheckBox,
                IsChecked = toolbox.IsOpen,
                InputGesture = ToolboxGesture(toolbox)
            };
            menu.Click += (_, _) =>
            {
                toolbox.IsOpen = !toolbox.IsOpen;
                menu.IsChecked = toolbox.IsOpen;
                UpdateToolPanels();
            };
            _toolMenuItems[toolbox] = menu;
            PanelsMenu.Items.Add(menu);
            toolbox.IsOpen = toolbox.IsOpenByDefault;
        }

        InitializeDockChrome(toolViews.ToArray());
        if (_hostOptions.EnableRecoveryCapture)
            _model.ShowRecoveryAtStartup();
        UpdateToolPanels();
        RefreshLocalizedPanels();
        CadShortcuts.Changed += OnShortcutsChanged;
        _notificationTimer.Tick += (_, _) =>
        {
            _notificationTimer.Stop();
            NotificationToast.IsVisible = false;
        };
        _snackbarHandler = text => Dispatcher.UIThread.Post(() => ShowNotification(text));
        messages.Message += _snackbarHandler;

        AttachedToVisualTree += OnViewAttached;
        AddHandler(KeyDownEvent, HandleShortcut, RoutingStrategies.Tunnel);
        AddHandler(KeyDownEvent, ConfirmPanel, RoutingStrategies.Bubble);
        AddHandler(KeyDownEvent, CancelPanel, RoutingStrategies.Bubble);

        if (_hostOptions.EnableRecoveryCapture)
        {
            _recoveryCapture = _model.CreateRecoveryCapture(ex => AppCrashLog.Write(ex, "Recovery"));
            _recoveryCapture.Start();
        }
    }

    private void OnViewAttached(object? sender, global::Avalonia.VisualTreeAttachmentEventArgs e)
    {
        if (TopLevel.GetTopLevel(this) is { } topLevel)
            CadConfirmationKeys.Attach(topLevel);
    }

    internal void OnHostOpened()
    {
        _nativeDock?.Root.ShowWindows.Execute(null);
        if (_hostOptions.EnableUpdateCheck)
            _model.CheckForUpdatesAtStartup();
    }

    private void CloudWorkspaceClicked(object? sender, RoutedEventArgs e) =>
        _hostOptions.OpenCloudWorkspace?.Invoke();

    internal void ShowNotification(string text)
    {
        if (_closed)
            return;
        Notification.Text = text;
        NotificationToast.IsVisible = !string.IsNullOrWhiteSpace(text);
        _notificationTimer.Stop();
        _notificationTimer.Start();
    }

    internal void FocusCanvas()
    {
        if (Documents.SelectedItem is TabItem { Content: Views.EditorView editor })
        {
            (TopLevel.GetTopLevel(editor.Canvas) as Window)?.Activate();
            editor.Canvas.Focus();
        }
    }

    internal Task SaveLayoutForExitAsync()
    {
        try
        {
            SaveDockWindows();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { AppCrashLog.Write(ex, "Dock layout save"); }
        try
        {
            _settings.Save(
                _toolMenuItems.Keys.OfType<CadToolboxViewModelBase>()
                    .Select(t => new KeyValuePair<string, CadToolboxState>(t.ContentId, new() { Zone = t.Zone.ToString(), IsOpen = t.IsOpen })));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { AppCrashLog.Write(ex, "Toolbox settings save"); }
        DisposeDocumentTabs();
        return Task.CompletedTask;
    }

    internal void DisposeDocumentTabs()
    {
        foreach (var tab in _tabs.Values)
        {
            if (tab.Content is IDisposable disposable)
                disposable.Dispose();
        }
    }

    internal void Shutdown()
    {
        if (_closed)
            return;
        _closed = true;
        CadShortcuts.Changed -= OnShortcutsChanged;
        _notificationTimer.Stop();
        if (_messages is not null && _snackbarHandler is not null)
            _messages.Message -= _snackbarHandler;
        if (_documentsCollection is not null)
            _documentsCollection.CollectionChanged -= DocumentsChanged;
        if (_layoutRoot is not null)
            _layoutRoot.PropertyChanged -= LayoutChanged;
        _model.PropertyChanged -= ModelChanged;
        if (_statusDocument is not null)
        {
            _statusDocument.PropertyChanged -= StatusChanged;
            _statusDocument = null;
        }
        foreach (var (source, handler) in _toolboxSubscriptions)
            source.PropertyChanged -= handler;
        _toolboxSubscriptions.Clear();
        _recoveryCapture?.Dispose();
        RootDialog.CurrentSession?.Close();
        DisposeDocumentTabs();
        _nativeDock?.Dispose();
    }

    private void DocumentsChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        foreach (var removed in _tabs.Keys.Except(_model.LayoutService.Documents.OfType<EditorTabViewModel>()).ToArray())
        {
            var tab = _tabs[removed];
            if (ReferenceEquals(_retainedDocumentTab, tab))
                _retainedDocumentTab = null;
            Documents.Items.Remove(tab);
            if (tab.Content is IDisposable disposable)
                disposable.Dispose();
            _tabs.Remove(removed);
        }
        foreach (var document in _model.LayoutService.Documents.OfType<EditorTabViewModel>())
        {
            if (_tabs.ContainsKey(document))
                continue;
            var title = new TextBlock { Text = document.Title, VerticalAlignment = global::Avalonia.Layout.VerticalAlignment.Center };
            var close = new Button { Content = "×", Padding = new global::Avalonia.Thickness(4, 0), Margin = new global::Avalonia.Thickness(8, 0, 0, 0) };
            close.Click += (_, _) => _model.CloseEditorDocumentCommand.Execute(document);
            Loc.Track(close, global::Avalonia.Automation.AutomationProperties.NameProperty, Direct2dCad.Lang.LangKeys.Close);
            var header = new StackPanel { Orientation = global::Avalonia.Layout.Orientation.Horizontal };
            header.Children.Add(title);
            header.Children.Add(close);
            var tab = new TabItem { Header = header, Content = new Views.EditorView(document), Tag = document };
            ToolTip.SetTip(tab, document.ToolTip);
            document.PropertyChanged += (_, change) =>
            {
                if (change.PropertyName == nameof(EditorTabViewModel.Title))
                    title.Text = document.Title;
                else if (change.PropertyName == nameof(EditorTabViewModel.ToolTip))
                    ToolTip.SetTip(tab, document.ToolTip);
            };
            tab.ContextMenu = CreateDocumentMenu(document);
            _tabs.Add(document, tab);
            Documents.Items.Add(tab);
        }
        SynchronizeActiveDocument();
    }

    private void LayoutChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == "ActiveDockable")
        {
            _model.ActiveDockContent = _model.LayoutService.ActiveDockable;
            SynchronizeActiveDocument();
        }
    }

    private void ModelChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(MainViewModel.CurrentEditorTabViewModel))
        {
            SynchronizeActiveDocument();
            AttachStatus();
        }
    }

    private void SynchronizeActiveDocument()
    {
        if (_model.CurrentEditorTabViewModel is { } active && _tabs.TryGetValue(active, out var tab))
            Documents.SelectedItem = tab;
    }

    private void DocumentSelectionChanged(object? sender, SelectionChangedEventArgs e)
    {
        if (e.Source == Documents && _model is not null && !_documentHostReattaching)
            ApplyDocumentSelection();
    }

    private void ApplyDocumentSelection()
    {
        if (Documents.SelectedItem == WelcomeTab)
        {
            _model.ActiveDockContent = WelcomeTab;
            AttachStatus();
            return;
        }
        if (Documents.SelectedItem is TabItem { Tag: EditorTabViewModel document })
        {
            _model.LayoutService.ActiveDockable = document;
            _model.ActiveDockContent = document;
            AttachStatus();
        }
    }

    private void AttachStatus()
    {
        if (_statusDocument != null)
            _statusDocument.PropertyChanged -= StatusChanged;
        _statusDocument = _model.CurrentEditorTabViewModel?.CadDocumentViewModel;
        if (_statusDocument != null)
            _statusDocument.PropertyChanged += StatusChanged;
        RefreshStatus();
    }

    private void StatusChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is null
            or nameof(CadDocumentViewModel.CurrentToolNameDisplay)
            or nameof(CadDocumentViewModel.CurrentStepPrompt)
            or nameof(CadDocumentViewModel.HasActiveDrawingTool)
            or nameof(CadDocumentViewModel.IsGripEditing)
            or nameof(CadDocumentViewModel.IsPastePreviewActive)
            or nameof(CadDocumentViewModel.StepInputError)
            or nameof(CadDocumentViewModel.CurrentPointerWorldXDisplay)
            or nameof(CadDocumentViewModel.CurrentPointerWorldYDisplay)
            or nameof(CadDocumentViewModel.DocumentUnit)
            or nameof(CadDocumentViewModel.SnapCandidateStatusText)
            or nameof(CadDocumentViewModel.SelectionCountDisplay))
            RefreshStatus();
    }

    private void RefreshStatus()
    {
        Prompt.Text = _statusDocument?.CurrentToolNameDisplay ?? "";
        ToolTip.SetTip(Prompt, _statusDocument?.CurrentStepPrompt);
        var showStep = _statusDocument is { } step && (step.HasActiveDrawingTool || step.IsGripEditing || step.IsPastePreviewActive);
        StepError.Text = _statusDocument?.StepInputError ?? "";
        StepError.IsVisible = showStep && !string.IsNullOrEmpty(StepError.Text);
        StepPrompt.Text = _statusDocument?.CurrentStepPrompt ?? "";
        StepPrompt.IsVisible = showStep;
        SnapBadge.Text = _statusDocument?.SnapCandidateStatusText ?? "";
        SnapBadge.IsVisible = !string.IsNullOrEmpty(SnapBadge.Text);
        SelectionBadge.Text = _statusDocument?.SelectionCountDisplay ?? "";
        SelectionBadge.IsVisible = !string.IsNullOrEmpty(SelectionBadge.Text);
        ToolTip.SetTip(StepText, string.Join(Environment.NewLine, new[] { StepError.Text, StepPrompt.Text }.Where(text => text.Length > 0)));
        Coordinates.Text = _statusDocument is { } d
            ? $"X {d.CurrentPointerWorldXDisplay}   Y {d.CurrentPointerWorldYDisplay}   {_model.CurrentEditorTabViewModel?.DocumentUnitSymbol}"
            : "";
    }

    private void UpdateToolPanels()
    {
        _nativeDock?.Sync();
        if (_autoShownTool is { } shown && !shown.IsOpen)
            HideAutoTool();
        foreach (var (tool, menu) in _toolMenuItems)
            menu.IsChecked = tool.IsOpen;
        RefreshDockChrome();
    }

    internal void HandleShortcut(object? sender, KeyEventArgs e)
    {
        if (_model.ApplicationExit.IsConfirming)
            return;
        if (Documents.SelectedItem is TabItem { Content: Views.EditorView radialEditor } && radialEditor.Canvas.IsRadialMenuActive)
            return;
        if (e.Key == Key.Escape && e.KeyModifiers == KeyModifiers.None && _nativeDock?.CancelDockDrag() == true)
        {
            e.Handled = true;
            return;
        }
        if (e.Handled || RootDialog.IsOpen)
            return;
        if ((e.Source is not TextBox || e.Source is Controls.CadPropertyNumberBox) &&
            AvaloniaShortcuts.Find(CadShortcutScope.Canvas, e.Key, e.KeyModifiers)?.Action is CadShortcutAction.Undo or CadShortcutAction.Redo)
        {
            var redo = AvaloniaShortcuts.Find(CadShortcutScope.Canvas, e.Key, e.KeyModifiers)!.Action == CadShortcutAction.Redo;
            var history = redo ? _model.CurrentEditorTabViewModel?.RedoCommand : _model.CurrentEditorTabViewModel?.UndoCommand;
            if (history?.CanExecute(null) == true)
                history.Execute(null);
            e.Handled = true;
            return;
        }
        var appShortcut = AvaloniaShortcuts.Find(CadShortcutScope.Application, e.Key, e.KeyModifiers);
        if (appShortcut is { Action: CadShortcutAction.ToggleToolbox, ToolboxId: { } toolboxId } &&
            _toolMenuItems.Keys.OfType<CadToolboxViewModelBase>().FirstOrDefault(t => t.ContentId == toolboxId) is { } toolbox)
        {
            if (_nativeDock?.IsPinned(toolbox) == true)
            {
                toolbox.IsOpen = true;
                ShowAutoTool(toolbox);
                e.Handled = true;
                return;
            }
            toolbox.IsOpen = !toolbox.IsOpen;
            UpdateToolPanels();
            if (toolbox.IsOpen)
            {
                _nativeDock?.Select(toolbox);
                var view = ToolView(toolbox);
                if (toolboxId == "toolbox.command-line")
                    Dispatcher.UIThread.Post(() => view?.FindControl<TextBox>("Input")?.Focus());
                if (toolboxId == "toolbox.ai-assistant")
                    Dispatcher.UIThread.Post(() => view?.FindControl<TextBox>("Prompt")?.Focus());
            }
            e.Handled = true;
            return;
        }
        if (appShortcut is
            {
                Action: CadShortcutAction.New or CadShortcutAction.Open or CadShortcutAction.Save or
                CadShortcutAction.SaveAs or CadShortcutAction.Print or
                CadShortcutAction.CloseDocument or CadShortcutAction.OpenSettings
            })
        {
            System.Windows.Input.ICommand? command = appShortcut.Action switch
            {
                CadShortcutAction.New => _model.NewCommand,
                CadShortcutAction.Open => _model.OpenFileCommand,
                CadShortcutAction.Save => _model.CurrentEditorTabViewModel?.SaveFileCommand,
                CadShortcutAction.SaveAs => _model.CurrentEditorTabViewModel?.SaveAsFileCommand,
                CadShortcutAction.Print => _model.CurrentEditorTabViewModel?.PrintCommand,
                CadShortcutAction.CloseDocument => _model.CurrentEditorTabViewModel is null ? null : _model.CloseCurrentEditorDocumentCommand,
                CadShortcutAction.OpenSettings => _model.OpenUserSettingsDialogCommand,
                _ => null
            };
            var needsCommit = appShortcut.Action is CadShortcutAction.Save or CadShortcutAction.SaveAs or CadShortcutAction.Print or CadShortcutAction.CloseDocument;
            e.Handled = true;
            if (command?.CanExecute(null) == true && (!needsCommit || CadPanelKeyboard.TryCommitProperty(e.Source as Control)))
                command.Execute(null);
            return;
        }
        if (e.KeyModifiers is KeyModifiers.Control or (KeyModifiers.Control | KeyModifiers.Shift) && e.Key == Key.Tab && Documents.Items.Count > 0)
        {
            Documents.SelectedIndex = (Documents.SelectedIndex + (e.KeyModifiers.HasFlag(KeyModifiers.Shift) ? Documents.Items.Count - 1 : 1))
                % Documents.Items.Count;
            e.Handled = true;
        }
    }

    private void OnShortcutsChanged(object? sender, EventArgs e)
    {
        if (_closed)
            return;
        Dispatcher.UIThread.Post(RefreshShortcutGestures);
    }

    private void RefreshShortcutGestures()
    {
        if (_closed)
            return;
        FileMenuNew.InputGesture = AvaloniaShortcuts.ToKeyGesture(CadShortcuts.FindById("app.New"));
        FileMenuOpen.InputGesture = AvaloniaShortcuts.ToKeyGesture(CadShortcuts.FindById("app.Open"));
        FileMenuSave.InputGesture = AvaloniaShortcuts.ToKeyGesture(CadShortcuts.FindById("app.Save"));
        FileMenuSaveAs.InputGesture = AvaloniaShortcuts.ToKeyGesture(CadShortcuts.FindById("app.SaveAs"));
        FileMenuPrint.InputGesture = AvaloniaShortcuts.ToKeyGesture(CadShortcuts.FindById("app.Print"));
        FileMenuUndo.InputGesture = AvaloniaShortcuts.ToKeyGesture(CadShortcuts.FindById("canvas.Undo"));
        FileMenuRedo.InputGesture = AvaloniaShortcuts.ToKeyGesture(CadShortcuts.FindById("canvas.Redo"));
        FileMenuSettings.InputGesture = AvaloniaShortcuts.ToKeyGesture(CadShortcuts.FindById("app.OpenSettings"));
        foreach (var (tool, menu) in _toolMenuItems)
            menu.InputGesture = ToolboxGesture(tool);
        var recoveryLabel = Direct2dCad.Lang.CadUiText.Get("DrawingRecovery");
        var recoveryGesture = CadShortcuts.GetDisplayGesture("toolbox.drawing-assistant");
        ToolTip.SetTip(DrawingRecoveryStatusButton, string.IsNullOrEmpty(recoveryGesture) ? recoveryLabel : $"{recoveryLabel} ({recoveryGesture})");
        foreach (var button in global::Avalonia.LogicalTree.LogicalExtensions.GetLogicalDescendants(RibbonHost).OfType<Button>())
        {
            if (button is Controls.CadRibbonDropDownButton { Flyout: MenuFlyout flyout })
            {
                foreach (var item in flyout.Items.OfType<MenuItem>())
                {
                    var shortcutId = global::Avalonia.Automation.AutomationProperties.GetAutomationId(item) switch
                    {
                        "NewBlankDocumentMenuItem" => "app.New",
                        "OpenNativeDocumentMenuItem" => "app.Open",
                        "SaveDocumentMenuItem" => "app.Save",
                        "SaveAsDocumentMenuItem" => "app.SaveAs",
                        _ => null
                    };
                    if (shortcutId is not null)
                        item.InputGesture = AvaloniaShortcuts.ToKeyGesture(CadShortcuts.FindById(shortcutId));
                }
            }

            if (button.CommandParameter is string toolMode &&
                CadShortcuts.Definitions.FirstOrDefault(d => string.Equals(d.ToolMode, toolMode, StringComparison.Ordinal)) is { } def)
            {
                var label = Direct2dCad.Lang.CadUiText.Get(def.ResourceKey);
                var gesture = CadShortcuts.ForToolMode(toolMode)?.DisplayGesture;
                ToolTip.SetTip(button, string.IsNullOrEmpty(gesture) ? label : $"{label} ({gesture})");
            }
        }
    }

    private static KeyGesture? ToolboxGesture(IToolbox toolbox) =>
        toolbox is CadToolboxViewModelBase model
            ? AvaloniaShortcuts.ToKeyGesture(CadShortcuts.ForToolbox(model.ContentId))
            : null;

    internal void ConfirmPanel(object? sender, KeyEventArgs e)
    {
        if (RootDialog.IsOpen
            || e.Handled
            || e.Key != Key.Enter
            || e.KeyModifiers != KeyModifiers.None
            || _model.CurrentEditorTabViewModel?.CadDocumentViewModel.CanEditDocument != true)
            return;
        var control = e.Source as Control;
        var property = CadPanelKeyboard.IsPropertyEditor(control);
        if (!property && !CadPanelKeyboard.CanConfirm(control))
            return;
        if (property)
        {
            e.Handled = true;
            if (CadPanelKeyboard.TryCommitProperty(control))
                FocusCanvas();
            return;
        }
        if (CadConfirmationKeys.IsRepeat(e))
        {
            e.Handled = true;
            return;
        }
        if (_model.CurrentEditorTabViewModel?.CadDocumentViewModel.TryConfirmInteraction(out _) != true)
            return;
        e.Handled = true;
        FocusCanvas();
    }

    internal void CancelPanel(object? sender, KeyEventArgs e)
    {
        if (RootDialog.IsOpen
            || e.Handled
            || e.Key != Key.Escape
            || e.KeyModifiers != KeyModifiers.None
            || Documents.SelectedItem is not TabItem { Content: Views.EditorView editor })
            return;
        if (CadPanelKeyboard.CancelProperty(e.Source as Control))
            FocusCanvas();
        else
            editor.Cancel();
        e.Handled = true;
    }
}
