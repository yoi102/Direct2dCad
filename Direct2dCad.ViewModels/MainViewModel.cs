using System.ComponentModel;
using AvalonDock.Core;
using AvalonDock.Mvvm;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Direct2dCad.Client.Common.Settings;
using Direct2dCad.Db.Geometry;
using Direct2dCad.IO;
using Direct2dCad.Lang;
using Direct2dCad.Rendering;
using Direct2dCad.ViewModels.Localization;
using Direct2dCad.ViewModels.Services.Documents;
using Direct2dCad.ViewModels.Services.Platform;
using Direct2dCad.ViewModels.Services.Platform.Notifications;
using Direct2dCad.ViewModels.Services.Platform.Updates;
using Direct2dCad.ViewModels.Settings;
using Direct2dCad.ViewModels.Settings.UserSettings;
using Direct2dCad.ViewModels.Toolboxes;
using Direct2dCad.ViewModels.Tools;

namespace Direct2dCad.ViewModels;

public partial class MainViewModel : ObservableObject, IDisposable
{
    private readonly IFileDialogService _fileDialogService;
    private readonly IImageImportService _imageImportService;
    private readonly IDialogService _dialogService;
    private readonly ISnackbarService _snackbarService;
    private readonly IDockLayoutService _dockLayoutService;
    private readonly SideToggleManager _sideToggleManager;
    private readonly IApplicationCultureService _cultureSettingService;
    private readonly IApplicationThemeService _themeSettingService;
    private readonly SessionMcpUserSettingsStore _userSettingsStore;
    private readonly CadUserSettings _userSettings;
    private readonly ICadMcpService? _mcpService;
    private readonly IClipboardTextService? _clipboardTextService;
    private readonly IActiveEditorContext _activeEditorContext;
    private readonly IEditorTabFactory _editorTabFactory;
    private readonly bool _ownsRecoveryStore;
    private bool _disposed;
    private readonly CadDocumentStorage _storage = new();
    private CadDocumentViewModel? _printAvailabilityDocument;
    private bool _isDocumentContextActive;

    public MainViewModel(IDockLayoutService dockLayoutService, SideToggleManager sideToggleManager,
        IApplicationCultureService cultureSettingService,
        IApplicationThemeService themeSettingService,
        IFileDialogService fileDialogService,
        IImageImportService imageImportService,
        IDialogService dialogService,
        IUserSettingsStore userSettingsStore,
        ISnackbarService snackbarService,
        IActiveEditorContext activeEditorContext,
        IEditorTabFactory editorTabFactory,
        CadRecoveryStore? recoveryStore = null,
        IFileLocationService? fileLocationService = null,
        ICadMcpService? mcpService = null,
        IClipboardTextService? clipboardTextService = null,
        ICadUpdateCheckService? updateCheck = null
        )
    {
        _updateCheck = updateCheck;
        dockLayoutService.AnchorableStateChanged += OnAnchorableStateChanged;
        _dockLayoutService = dockLayoutService;
        _sideToggleManager = sideToggleManager;
        _cultureSettingService = cultureSettingService;
        _themeSettingService = themeSettingService;

        _fileDialogService = fileDialogService;
        _imageImportService = imageImportService;
        _dialogService = dialogService;
        // Hosts register this wrapper for every consumer; wrapping here as well keeps launch-only
        // MCP values out of the settings this view model saves even when a host does not.
        _userSettingsStore = userSettingsStore as SessionMcpUserSettingsStore ?? new SessionMcpUserSettingsStore(userSettingsStore);
        _userSettings = _userSettingsStore.Load();
        Direct2dCad.ViewModels.Services.Input.CadShortcuts.Apply(_userSettings.Shortcuts);
        _mcpService = mcpService;
        _clipboardTextService = clipboardTextService;
        _snackbarService = snackbarService;
        _activeEditorContext = activeEditorContext;
        (_activeEditorContext as ActiveEditorContext)?.AttachHost(this);
        _editorTabFactory = editorTabFactory;
        _ownsRecoveryStore = recoveryStore is null;
        _recoveryStore = recoveryStore ?? new(trackSession: true);
        _fileLocationService = fileLocationService;
        DocumentExplorer = _dockLayoutService.GetAnchorable<DocumentExplorerToolboxViewModel>()
            ?? throw new ArgumentNullException(nameof(DocumentExplorerToolboxViewModel));
        DocumentExplorer.Attach(_dockLayoutService, this);
        Layers = _dockLayoutService.GetAnchorable<LayersToolboxViewModel>() ?? throw new ArgumentNullException(nameof(LayersToolboxViewModel));
        Blocks = _dockLayoutService.GetAnchorable<BlocksToolboxViewModel>() ?? throw new ArgumentNullException(nameof(BlocksToolboxViewModel));
        EntityProperties = _dockLayoutService.GetAnchorable<EntityPropertiesToolboxViewModel>()
            ?? throw new ArgumentNullException(nameof(EntityPropertiesToolboxViewModel));
        DrawingRecovery = _dockLayoutService.GetAnchorable<DrawingRecoveryToolboxViewModel>()
            ?? throw new ArgumentNullException(nameof(DrawingRecoveryToolboxViewModel));
        DrawingRecovery.Workspace = this;
        EntitySearch = _dockLayoutService.GetAnchorable<EntitySearchToolboxViewModel>()
            ?? throw new ArgumentNullException(nameof(EntitySearchToolboxViewModel));
        SelectionFilter = _dockLayoutService.GetAnchorable<SelectionFilterToolboxViewModel>()
            ?? throw new ArgumentNullException(nameof(SelectionFilterToolboxViewModel));
        CommandLine = _dockLayoutService.GetAnchorable<CommandLineToolboxViewModel>() ?? throw new ArgumentNullException(nameof(CommandLineToolboxViewModel));
        Messages = _dockLayoutService.GetAnchorable<MessageToolboxViewModel>() ?? throw new ArgumentNullException(nameof(MessageToolboxViewModel));
        AiAssistant = _dockLayoutService.GetAnchorable<AiAssistantToolboxViewModel>() ?? throw new ArgumentNullException(nameof(AiAssistantToolboxViewModel));

        IsDarkTheme = _userSettings.General.IsDarkTheme;
        _themeSettingService.ApplyTheme(
            _userSettings.General.IsDarkTheme,
            _userSettings.General.PrimaryColor,
            _userSettings.General.SecondaryColor);
        CurrentCultureLCID = _userSettings.General.CultureLcid;
        ApplyCulture(CurrentCultureLCID);
    }

    /// <summary>The MVVM layout tree — bind to DockLayout on the DockingManager.</summary>
    public IRootDock DockLayout => _dockLayoutService.Layout;

    /// <summary>Exposes the layout service for binding to ToggleDockingManager.LayoutService.</summary>
    public IDockLayoutService LayoutService => _dockLayoutService;

    /// <summary>Provides typed access to the open-document explorer via the layout service.</summary>
    public DocumentExplorerToolboxViewModel DocumentExplorer { get; }

    public LayersToolboxViewModel Layers { get; }
    public BlocksToolboxViewModel Blocks { get; }

    public EntityPropertiesToolboxViewModel EntityProperties { get; }
    public EntitySearchToolboxViewModel EntitySearch { get; }
    public SelectionFilterToolboxViewModel SelectionFilter { get; }
    public CommandLineToolboxViewModel CommandLine { get; }
    public MessageToolboxViewModel Messages { get; }
    public AiAssistantToolboxViewModel AiAssistant { get; }
    public DrawingRecoveryToolboxViewModel DrawingRecovery { get; }

    [RelayCommand]
    private void ShowDrawingRecovery()
    {
        RefreshRecoveryEntries();
        DrawingRecovery.IsOpen = true;
        DrawingRecovery.IsActive = true;
        _dockLayoutService.ActiveDockable = DrawingRecovery;
    }

    [ObservableProperty]
    public partial EditorTabViewModel? CurrentEditorTabViewModel { get; private set; }

    partial void OnCurrentEditorTabViewModelChanged(EditorTabViewModel? value)
    {
        value?.UseRecoveryStore(_recoveryStore);
        _activeEditorContext.SetCurrent(value);

        if (_printAvailabilityDocument is not null)
        {
            _printAvailabilityDocument.PropertyChanged -=
                OnPrintAvailabilityDocumentPropertyChanged;
        }

        _printAvailabilityDocument = value?.CadDocumentViewModel;
        if (_printAvailabilityDocument is not null)
        {
            _printAvailabilityDocument.PropertyChanged +=
                OnPrintAvailabilityDocumentPropertyChanged;
            _isDocumentContextActive = true;
        }
        else
        {
            _isDocumentContextActive = false;
        }

        UpdatePrintAvailability();
        DocumentExplorer.SetActiveDocument(value);
        Layers.Attach(value?.CadDocumentViewModel);
        EntityProperties.Attach(value?.CadDocumentViewModel);
        Blocks.Attach(value?.CadDocumentViewModel);
        EntitySearch.Attach(value?.CadDocumentViewModel);
        SelectionFilter.Attach(value?.CadDocumentViewModel);
        CommandLine.Attach(value?.CadDocumentViewModel);
        AiAssistant.Attach(value?.CadDocumentViewModel);
    }

    [ObservableProperty]
    public partial bool IsPrimarySideBarOpen { get; set; }

    [ObservableProperty]
    public partial bool IsBottomPanelOpen { get; set; }

    [ObservableProperty]
    public partial bool IsSecondarySideBarOpen { get; set; }

    [ObservableProperty]
    public partial int TabControlSelectedIndex { get; set; } = 0;

    [ObservableProperty]
    public partial bool IsPrintAvailable { get; private set; }

    [ObservableProperty]
    public partial object? ActiveDockContent { get; set; }

    partial void OnActiveDockContentChanged(object? value)
    {
        if (value is EditorTabViewModel editorTabViewModel)
        {
            _isDocumentContextActive = true;
            CurrentEditorTabViewModel = editorTabViewModel;
        }
        else if (value is not null and not CadToolboxViewModelBase)
        {
            // Static documents such as the welcome page are not CAD contexts.
            _isDocumentContextActive = false;
            CurrentEditorTabViewModel = null;
            TabControlSelectedIndex = 0;
        }

        // AvalonDock reports null while hiding/reopening panels and transferring
        // activation. Keep the last CAD context until another document activates
        // or DocumentClosed explicitly clears it.

        UpdatePrintAvailability();
    }

    private void OnAnchorableStateChanged(object? sender, EventArgs e)
    {
        IsPrimarySideBarOpen = _dockLayoutService.IsSideOpen(ToolboxSide.Left);
        IsBottomPanelOpen = _dockLayoutService.IsSideOpen(ToolboxSide.Bottom);
        IsSecondarySideBarOpen = _dockLayoutService.IsSideOpen(ToolboxSide.Right);
    }

    [RelayCommand]
    private void TogglePrimarySideBar() => _sideToggleManager.Toggle(ToolboxSide.Left);

    [RelayCommand]
    private void ToggleBottomPanel() => _sideToggleManager.Toggle(ToolboxSide.Bottom);

    [RelayCommand]
    private void ToggleSecondarySideBar() => _sideToggleManager.Toggle(ToolboxSide.Right);

    [RelayCommand]
    private void New()
    {
        var tab = _dockLayoutService.OpenOrActivateDocument(
           e => false,
           () => _editorTabFactory.Create(_ => _snackbarService.Enqueue(CadUiText.Get(LangKeys.L10nNoticeDocumentCreated))));

        CurrentEditorTabViewModel = tab;
        DocumentExplorer.RefreshDocuments();
    }

    [RelayCommand]
    private void NewTemplate(string key)
    {
        CreateTemplateDocument(key, null);
    }

    internal EditorTabViewModel CreateTemplateDocument(string key, string? name)
    {
        var document = Direct2dCad.Db.Cad.CadEngineeringTemplates.Create(key);
        if (!string.IsNullOrWhiteSpace(name))
        {
            document.Rename(name);
            CadDocumentNameOrigin.Set(document, CadDocumentNameSource.User);
        }
        var tab = _dockLayoutService.OpenOrActivateDocument(e => false, () => _editorTabFactory.Create(newTab =>
        {
            newTab.Load(document, string.Empty);
            var viewport = document.Layouts.Values.Single().Viewports.Single();
            newTab.CadDocumentViewModel.DimensionAnnotationScale = 1 / viewport.Scale;
            newTab.CadDocumentViewModel.DimensionUnit = document.DocumentSettings.Unit;
        }));
        CurrentEditorTabViewModel = tab;
        DocumentExplorer.RefreshDocuments();
        return tab;
    }

    [RelayCommand]
    private async Task OpenFileAsync()
    {
        var fileName = _fileDialogService.OpenD2cadFile();
        if (fileName is null)
            return;
        await OpenDrawingFileAsync(fileName);
    }

    /// <summary>Opens <paramref name="fileName"/>, or activates the tab that already shows it.</summary>
    public async Task OpenDrawingFileAsync(string fileName)
    {
        try
        {
            var existingTab = _dockLayoutService.Documents
                .OfType<EditorTabViewModel>()
                .FirstOrDefault(x => string.Equals(
                    x.CurrentFilePath,
                    fileName,
                    StringComparison.OrdinalIgnoreCase));
            if (existingTab is not null)
            {
                _dockLayoutService.ActiveDockable = existingTab;
                CurrentEditorTabViewModel = existingTab;
                DocumentExplorer.RefreshDocuments();
                OnFileOpened(fileName);
                return;
            }

            Direct2dCad.Db.Cad.CadDocument document;
            var activeBeforeOpen = _dockLayoutService.ActiveDockable;
            document = await OpenOperation.RunAsync(Direct2dCad.Lang.CadUiText.Get(Direct2dCad.Lang.LangKeys.OpeningDrawing),
                token => _storage.LoadAsync(fileName, token));
            var focusChanged = !ReferenceEquals(activeBeforeOpen, _dockLayoutService.ActiveDockable);
            var activeAfterOpen = _dockLayoutService.ActiveDockable;

            var tab = _dockLayoutService.OpenOrActivateDocument(
            e => string.Equals(e.CurrentFilePath, fileName, StringComparison.OrdinalIgnoreCase),
            () => _editorTabFactory.Create(newTab => newTab.Load(document, fileName)));

            if (!focusChanged) CurrentEditorTabViewModel = tab;
            else _dockLayoutService.ActiveDockable = activeAfterOpen;
            DocumentExplorer.RefreshDocuments();
            OnFileOpened(fileName);
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            await CadErrorMessages.ShowAsync(_dialogService, CadFailedOperation.OpenDrawing, ex);
        }
    }

    /// <summary>
    /// The message that says what is wrong with a drawing: a serializer wraps the reader's own
    /// <see cref="InvalidDataException"/> in a generic "failed to deserialize" exception, so the innermost one wins.
    /// </summary>
    internal static string DescribeLoadFailure(Exception exception)
    {
        InvalidDataException? invalid = null;
        for (var current = exception; current is not null; current = current.InnerException)
            if (current is InvalidDataException data) invalid = data;
        return invalid?.Message ?? exception.Message;
    }

    [RelayCommand]
    private void OpenDocumentSettingsDialog()
    {
        if (CurrentEditorTabViewModel is null)
            return;

        _dialogService.ShowDocumentSettingsDialog(
            new DocumentSettingsViewModel(CurrentEditorTabViewModel, _dialogService));
    }

    [RelayCommand]
    private void OpenUserSettingsDialog()
    {
        CadGraphicsDeviceMode? actualGraphicsDeviceMode = null;
        if (CurrentEditorTabViewModel is not null)
        {
            actualGraphicsDeviceMode = CurrentEditorTabViewModel
                .CadDocumentViewModel.RenderSession.UsingWarp
                ? CadGraphicsDeviceMode.Warp
                : CadGraphicsDeviceMode.Hardware;
        }

        _dialogService.ShowUserSettingsDialog(
            new UserSettingsViewModel(
                _userSettings,
                _userSettingsStore,
                ApplyUserSettings,
                actualGraphicsDeviceMode,
                _mcpService,
                _clipboardTextService));
    }

    /// <summary>
    /// Starts MCP from the saved settings, or from a port and token given for this launch. Launch
    /// values apply to this session only: saving other preferences keeps the stored MCP section.
    /// </summary>
    public Task InitializeMcpAsync(int? requestedPort = null, string? requestedAccessToken = null)
    {
        if (requestedPort is { } port)
        {
            _userSettings.Mcp.IsEnabled = true;
            _userSettings.Mcp.Port = port;
        }
        if (!string.IsNullOrEmpty(requestedAccessToken))
            _userSettings.Mcp.AccessToken = requestedAccessToken;
        if (requestedPort is not null || !string.IsNullOrEmpty(requestedAccessToken))
            _userSettingsStore.UseForSession(_userSettings.Mcp);
        return _mcpService?.ConfigureAsync(
                _userSettings.Mcp.IsEnabled, _userSettings.Mcp.Port, _userSettings.Mcp.AccessToken)
            ?? Task.CompletedTask;
    }

    /// <summary>
    /// Stops the MCP listener asynchronously while the window can still pump messages.
    /// Hosts call this after exit is confirmed; the synchronous Dispose at process exit then
    /// finds the shutdown already completed instead of blocking the UI thread on HTTP draining.
    /// </summary>
    public async Task ShutdownServicesAsync()
    {
        if (_mcpService is not IAsyncDisposable disposable) return;
        try { await disposable.DisposeAsync(); }
        catch (Exception exception)
        {
            // Best effort: process exit releases the listener anyway, so a failed stop must not
            // keep the confirmed exit from completing.
            System.Diagnostics.Trace.TraceWarning($"MCP shutdown failed: {exception}");
        }
    }

    private void ApplyUserSettings(CadUserSettings settings)
    {
        _userSettings.CopyFrom(settings);
        Direct2dCad.ViewModels.Services.Input.CadShortcuts.Apply(_userSettings.Shortcuts);
        IsDarkTheme = _userSettings.General.IsDarkTheme;
        _themeSettingService.ApplyTheme(
            _userSettings.General.IsDarkTheme,
            _userSettings.General.PrimaryColor,
            _userSettings.General.SecondaryColor);

        if (CurrentCultureLCID != _userSettings.General.CultureLcid)
        {
            CurrentCultureLCID = _userSettings.General.CultureLcid;
            ApplyCulture(CurrentCultureLCID);
        }

        foreach (var editorTab in _dockLayoutService.Documents.OfType<EditorTabViewModel>())
            editorTab.ApplyUserSettings(_userSettings);

        if (_mcpService is not null)
            CadTaskObserver.Observe(_mcpService.ConfigureAsync(_userSettings.Mcp.IsEnabled, _userSettings.Mcp.Port, _userSettings.Mcp.AccessToken),
                CadTaskObserver.LogTo(_snackbarService, CadFailedOperation.ConfigureMcp));
    }

    [RelayCommand]
    private void InsertImageFromFile()
    {
        var fileName = _fileDialogService.OpenImageFile();
        if (fileName is null)
            return;

        try
        {
            if (InsertImage(_imageImportService.LoadFromFile(fileName)))
                _snackbarService.Enqueue(CadUiText.Get(LangKeys.L10nNoticeImageInserted));
        }
        catch (Exception ex)
        {
            CadTaskObserver.Observe(CadErrorMessages.ShowAsync(_dialogService, CadFailedOperation.InsertImage, ex),
                CadTaskObserver.LogTo(_snackbarService, CadFailedOperation.ShowMessage));
        }
    }

    [RelayCommand]
    private void PasteImageFromClipboard()
    {
        try
        {
            var image = _imageImportService.LoadFromClipboard();
            if (image is null)
            {
                _snackbarService.Enqueue(CadUiText.Get(LangKeys.L10nNoticeClipboardHasNoImage), level: CadMessageLevel.Warning);
                return;
            }

            if (InsertImage(image))
                _snackbarService.Enqueue(CadUiText.Get(LangKeys.L10nNoticeImagePasted));
        }
        catch (Exception ex)
        {
            CadTaskObserver.Observe(CadErrorMessages.ShowAsync(_dialogService, CadFailedOperation.PasteImage, ex),
                CadTaskObserver.LogTo(_snackbarService, CadFailedOperation.ShowMessage));
        }
    }

    // Returns false when there was no document to insert into, so callers do not report success.
    private bool InsertImage(CadImageImportData image)
    {
        var documentViewModel = CurrentEditorTabViewModel?.CadDocumentViewModel;
        if (documentViewModel is null)
        {
            _snackbarService.Enqueue(CadUiText.Get(LangKeys.L10nNoticeImageNeedsDocument), level: CadMessageLevel.Warning);
            return false;
        }

        var bounds = CreateImageBounds(documentViewModel, image.PixelWidth, image.PixelHeight);
        var entityId = documentViewModel.CadEditor.AddImage(
            bounds,
            image.PixelWidth,
            image.PixelHeight,
            image.Stride,
            image.Pixels,
            documentViewModel.DrawingLayerId,
            image.ContentType,
            image.SourceName,
            image.SourceName);

        documentViewModel.SelectEntities([entityId]);
        DocumentExplorer.RefreshDocuments();
        return true;
    }

    private static CadRectD CreateImageBounds(
        CadDocumentViewModel documentViewModel,
        int pixelWidth,
        int pixelHeight)
    {
        var viewportBounds = documentViewModel.CadEditor.Viewport.VisibleWorldBounds;
        if (viewportBounds.IsEmpty)
        {
            var fallbackWidth = Math.Max(pixelWidth, 1);
            var fallbackHeight = Math.Max(pixelHeight, 1);
            return CadRectD.FromCenter(CadPointD.Origin, fallbackWidth, fallbackHeight);
        }

        var maxPixelSide = Math.Max(pixelWidth, pixelHeight);
        if (maxPixelSide <= 0)
            maxPixelSide = 1;

        var maxWorldSide = Math.Max(
            Math.Min(viewportBounds.Width, viewportBounds.Height) * 0.35,
            1.0);
        // Grow the whole picture until its short side reaches the 1 mm minimum; raising each side on
        // its own would stretch a small or zoomed-in image into a square.
        var minPixelSide = Math.Max(Math.Min(pixelWidth, pixelHeight), 1);
        var scale = Math.Max(maxWorldSide / maxPixelSide, 1.0 / minPixelSide);
        var width = Math.Max(pixelWidth * scale, 1.0);
        var height = Math.Max(pixelHeight * scale, 1.0);

        return CadRectD.FromCenter(viewportBounds.Center, width, height);
    }

    /// <summary>Resolves unsaved drawings and, when the application may close, ends the recovery session.</summary>
    public async Task<bool> ConfirmCloseApplicationAsync()
    {
        if (!await ResolveUnsavedDocumentsAsync())
            return false;
        await CompleteRecoverySessionAsync();
        return true;
    }

    /// <summary>
    /// Asks about unsaved drawings and saves them when asked to, but keeps every recovery copy: a discarded drawing
    /// still has its copies until <see cref="CompleteRecoverySessionAsync()"/> runs once closing is certain.
    /// </summary>
    private async Task<bool> ResolveUnsavedDocumentsAsync()
    {
        var documents = _dockLayoutService.Documents.OfType<EditorTabViewModel>().ToArray();
        foreach (var document in documents) await document.WaitForSaveIdleAsync();
        var modifiedDocuments = documents
            .Where(document => document.IsModified)
            .ToArray();
        if (modifiedDocuments.Length == 0)
            return true;

        var result = await _dialogService.ShowUnsavedDocumentsDialogAsync(
            modifiedDocuments
                .Select(document => new UnsavedDocumentInfo(
                    document.DocumentName,
                    document.CurrentFilePath))
                .ToArray());
        if (result == UnsavedDocumentDialogResult.Cancel)
            return false;
        if (result == UnsavedDocumentDialogResult.Discard)
            return true;

        foreach (var document in modifiedDocuments)
        {
            if (!await document.SaveForCloseAsync())
                return false;
        }

        return true;
    }

    internal void AttachToolCreatedDocument(EditorTabViewModel tab)
    {
        tab.UseRecoveryStore(_recoveryStore);
        _dockLayoutService.ActiveDockable = tab;
        ActiveDockContent = tab;
        DocumentExplorer.RefreshDocuments();
    }

    internal void DocumentClosedForTool(EditorTabViewModel tab)
    {
        var wasCurrent = ReferenceEquals(CurrentEditorTabViewModel, tab);
        DocumentClosed(tab);
        if (wasCurrent)
        {
            var next = _dockLayoutService.ActiveDockable as EditorTabViewModel ??
                       _dockLayoutService.Documents.OfType<EditorTabViewModel>().LastOrDefault();
            ActiveDockContent = next;
        }
    }

    [RelayCommand]
    private void DocumentClosed(object content)
    {
        if (content is EditorTabViewModel editorTabViewModel)
        {
            if (CurrentEditorTabViewModel == editorTabViewModel)
            {
                CurrentEditorTabViewModel = null;
            }
            editorTabViewModel.Dispose();
            RefreshRecoveryEntries();
            DocumentExplorer.RefreshDocuments();
        }


        if (CurrentEditorTabViewModel is null)
        {
            TabControlSelectedIndex = 0;
        }
    }

    private void OnPrintAvailabilityDocumentPropertyChanged(
        object? sender,
        PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(CadDocumentViewModel.ActiveLayoutId))
            UpdatePrintAvailability();
    }

    private void UpdatePrintAvailability()
    {
        IsPrintAvailable =
            _isDocumentContextActive &&
            CurrentEditorTabViewModel is not null;
    }

    #region TitleBar

    [ObservableProperty]
    public partial bool Topmost { get; set; }

    [ObservableProperty]
    public partial int CurrentCultureLCID { get; set; }

    [ObservableProperty]
    public partial bool IsDarkTheme { get; set; }

    partial void OnIsDarkThemeChanged(bool value)
    {
        _themeSettingService.ApplyThemeLightDark(value);
        if (_userSettings is null)
            return;

        _userSettings.General.IsDarkTheme = value;
        SaveUserSettings();
        PropagateUserSettingsToOpenTabs();
    }

    [RelayCommand]
    private void ChangeCulture(string lcidString)
    {
        if (!int.TryParse(lcidString, out var lcid))
            return;
        CurrentCultureLCID = lcid;
        ApplyCulture(lcid);
        _userSettings.General.CultureLcid = lcid;
        SaveUserSettings();
        PropagateUserSettingsToOpenTabs();
    }

    private void PropagateUserSettingsToOpenTabs()
    {
        if (_userSettings is null)
            return;
        foreach (var tab in _dockLayoutService.Documents.OfType<EditorTabViewModel>())
            tab.ApplyUserSettings(_userSettings);
    }

    /// <summary>
    /// Switches the UI language. Markup text refreshes through the host's Loc/I18N extension; every view model that
    /// tracks <see cref="CadUiText.NotifyLanguageChanged"/> rebuilds the text it holds.
    /// </summary>
    private void ApplyCulture(int lcid)
    {
        _cultureSettingService.ChangeCulture(lcid);
        CadUiText.NotifyLanguageChanged();
        OnPropertyChanged(nameof(AvailableUpdateToolTip));
    }

    [RelayCommand]
    private void ChangeTopmost()
    {
        Topmost = !Topmost;
    }

    private void SaveUserSettings()
    {
        try
        {
            _userSettingsStore.Save(_userSettings);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            CadTaskObserver.Observe(CadErrorMessages.ShowAsync(_dialogService, CadFailedOperation.SaveUserSettings, ex),
                CadTaskObserver.LogTo(_snackbarService, CadFailedOperation.ShowMessage));
        }
    }

    #endregion TitleBar
}
