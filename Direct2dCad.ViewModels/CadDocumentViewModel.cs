using System.Globalization;
using CommunityToolkit.Mvvm.ComponentModel;
using Direct2dCad.Client.Common.Settings;
using Direct2dCad.CommandLine;
using Direct2dCad.Commands.Clipboard;
using Direct2dCad.Db;
using Direct2dCad.Db.Cad;
using Direct2dCad.Db.Cad.Settings;
using Direct2dCad.Db.Data.Entities;
using Direct2dCad.Db.Geometry;
using Direct2dCad.Editor;
using Direct2dCad.Rendering;
using Direct2dCad.Rendering.Handles;
using Direct2dCad.Rendering.Transient;
using Direct2dCad.ViewModels.Drawing;
using Direct2dCad.ViewModels.Enums;
using Direct2dCad.ViewModels.Services.Drawing;
using Direct2dCad.ViewModels.Services.Events;
using Direct2dCad.ViewModels.Services.Interactions;
using Direct2dCad.ViewModels.Services.Platform;
using Direct2dCad.ViewModels.Services.Platform.Notifications;
using Direct2dCad.ViewModels.Services.Rendering;
using MessagePipe;

namespace Direct2dCad.ViewModels;

public partial class CadDocumentViewModel : ObservableObject, ICadDocumentViewModelMessageSource, ICadCommandLineContext, IDisposable
{
    private readonly IPublisher<CadDocumentInteractionStateChangedMessage> _interactionStateChangedPublisher;
    private readonly IPublisher<CadDocumentViewSettingsChangedMessage> _viewSettingsChangedPublisher;
    private readonly IPublisher<CadSelectionFilterChangedMessage> _selectionFilterChangedPublisher;
    private readonly IAsyncPublisher<CadCommandActivityMessage> _commandActivityPublisher;
    private readonly IAsyncPublisher<CadInteractionActivityMessage> _interactionActivityPublisher;
    private readonly Func<CadPointD, CadPointD> _screenToWorld;
    private readonly Func<CadPointD, CadPointD> _worldToScreen;
    private readonly Func<CadPointD, CadPointD> _screenToSnappedWorld;
    private readonly Func<CadEntity, bool> _canSelectEntity;
    private readonly Func<CadEntity, CadTransientStyle> _createEntityPreviewStyle;
    private readonly Func<CadContinueArcBase> _resolveContinueArcBase;
    private readonly Func<CadDrawingTextRequest> _createDrawingTextRequest;
    private readonly Func<BlockId, CadRectD, IReadOnlyList<EntityId>> _entityBoundsQuery;
    private readonly Action<BlockId, CadRectD, List<EntityId>> _entityBoundsQueryInto;
    private readonly Func<BlockId, CadRectD, int> _entityBoundsCount;
    private readonly CadOleSessionController _oleSessions;
    private readonly CadOverlaySceneCoordinator _overlayScenes = new();
    private readonly CadDocumentInvalidationTracker _documentInvalidation = new();
    private readonly CadRenderResourceCoordinator _renderResources = new();
    private readonly CadGripDragController _gripDrag = new(new CadHandleHitTester());
    private readonly CadViewportInitializationState _viewportInitialization = new();
    private readonly CadSpaceViewportState _spaceViewportState = new();
    private readonly CadPanInteractionController _pan = new();
    private readonly CadPasteInteractionController _paste;
    private readonly IImageImportService _imageImportService;
    private readonly IClipboardTextService _clipboardTextService;
    private readonly ISnackbarService _snackbarService;
    private readonly IAccessibilityAnnouncer _accessibilityAnnouncer;
    private readonly CadSelectionDragController _selectionDrag = new();
    // The button that started the current pan, so releasing another button (for example the left
    // button of an open selection box) does not end it.
    private CadCanvasPointerButton _panButton;
    private readonly CadSelectionCycleController _selectionCycle = new();
    private readonly CadDrawingSessionState _drawingState = new();
    private readonly CadLayoutViewportCreationState _layoutViewportCreation = new();
    private readonly List<CadTransientItem> _transientItemBuffer = new(16);
    private readonly CadInteractionViewportMapper _interactionViewports = new();
    private readonly Dictionary<LayoutId, LayoutViewportId> _preferredLayoutViewports = [];
    private readonly HashSet<Type> _disabledSelectionEntityTypes = [];
    private readonly CadDrawingLayerChoice _layerChoice = new();
    private CadPointD? _currentMousePoint;
    private CadPointD? _previewMouseWorld;
    private CadCommandLinePoint? _lastCommandLineInputPoint;
    private readonly CadLayoutViewportPanController _layoutPan = new();
    private bool _viewportInteractionRequiresHandleSceneUpdate;
    private CadRenderInvalidation _deferredDocumentInvalidation = CadRenderInvalidation.Empty;
    private readonly CadRenderRequestQueue _renderRequests;
    private bool _fitToWindowPending;
    private BlockId? _insertBlockDefinitionId;
    private double _insertBlockRotationRadians;
    private double _insertBlockScaleX = 1;
    private double _insertBlockScaleY = 1;
    private bool _disposed;
    public bool IsDisposed => _disposed;
    public DateTimeOffset LastInteractionAtUtc { get; private set; } = DateTimeOffset.UtcNow;

    [ObservableProperty]
    public partial CadEditor CadEditor { get; private set; } = new(CadDocument.Create("Untitled"));

    public ICadRenderSession RenderSession { get; }

    [ObservableProperty]
    public partial double CurrentPointerWorldX { get; private set; }

    [ObservableProperty]
    public partial double CurrentPointerWorldY { get; private set; }

    public string CurrentPointerWorldXDisplay => FormatPointerCoordinate(CurrentPointerWorldX);
    public string CurrentPointerWorldYDisplay => FormatPointerCoordinate(CurrentPointerWorldY);
    public CadUnit DocumentUnit => CadEditor.Document.DocumentSettings.Unit;
    public int DocumentLengthPrecision => CadEditor.Document.DocumentSettings.LengthPrecision;
    public int DocumentAnglePrecision => CadEditor.Document.DocumentSettings.AnglePrecision;

    partial void OnCurrentPointerWorldXChanged(double value) =>
        OnPropertyChanged(nameof(CurrentPointerWorldXDisplay));

    partial void OnCurrentPointerWorldYChanged(double value) =>
        OnPropertyChanged(nameof(CurrentPointerWorldYDisplay));

    public void NotifyDocumentUnitChanged()
    {
        OnPropertyChanged(nameof(DocumentUnit));
        OnPropertyChanged(nameof(DocumentLengthPrecision));
        OnPropertyChanged(nameof(DocumentAnglePrecision));
        OnPropertyChanged(nameof(CurrentPointerWorldXDisplay));
        OnPropertyChanged(nameof(CurrentPointerWorldYDisplay));
        RaiseInteractionStateChanged();
        PublishViewSettingsChanged();
    }

    public bool SetDocumentUnit(CadUnit unit)
    {
        return SetDocumentSettings(unit: unit);
    }

    public bool SetDocumentPrecision(int? length = null, int? angle = null)
    {
        var settings = CadEditor.Document.DocumentSettings;
        return SetDocumentSettings(
            lengthPrecision: length ?? settings.LengthPrecision,
            anglePrecision: angle ?? settings.AnglePrecision);
    }

    public bool SetDocumentSettings(
        CadUnit? unit = null,
        int? lengthPrecision = null,
        int? anglePrecision = null)
    {
        var settings = CadEditor.Document.DocumentSettings;
        var targetUnit = unit ?? settings.Unit;
        var targetLengthPrecision = lengthPrecision ?? settings.LengthPrecision;
        var targetAnglePrecision = anglePrecision ?? settings.AnglePrecision;
        if (settings.Unit == targetUnit &&
            settings.LengthPrecision == targetLengthPrecision &&
            settings.AnglePrecision == targetAnglePrecision)
        {
            return false;
        }

        CadEditor.SetDocumentSettings(
            targetUnit,
            targetLengthPrecision,
            targetAnglePrecision);
        NotifyDocumentUnitChanged();
        RequestRender();
        return true;
    }

    private string FormatPointerCoordinate(double value)
    {
        var displayValue = CadUnitConversion.FromMillimeters(
            value,
            CadEditor.Document.DocumentSettings.Unit);
        var precision = Math.Clamp(CadEditor.Document.DocumentSettings.LengthPrecision, 0, 12);
        return displayValue.ToString($"F{precision}", CultureInfo.CurrentCulture);
    }

    [ObservableProperty]
    public partial double RenderFramesPerSecond { get; private set; }

    [ObservableProperty]
    public partial double RenderFrameTimeMilliseconds { get; private set; }

    [ObservableProperty]
    public partial bool ShowFramesPerSecond { get; private set; }

    [ObservableProperty]
    public partial CadCanvasToolMode CadCanvasToolMode { get; internal set; } = CadCanvasToolMode.Select;

    [ObservableProperty]
    public partial LayoutId? ActiveLayoutId { get; private set; }

    [ObservableProperty]
    public partial LayoutViewportId? ActiveLayoutViewportId { get; private set; }

    public bool IsModelSpaceActive => ActiveLayoutId is null;
    public bool IsLayoutViewportActive => ActiveLayoutId is not null && ActiveLayoutViewportId is not null;
    public bool IsPaperSpaceActive => ActiveLayoutId is not null && ActiveLayoutViewportId is null;
    public BlockId? EditingBlockId { get; private set; }
    public bool IsEditingBlock => EditingBlockId is not null;
    public string EditingBlockName =>
        EditingBlockId is { } blockId &&
        CadEditor.Document.TryGetBlock(blockId, out var block) &&
        block is not null
            ? block.Name
            : string.Empty;
    public CadLayoutSpaceMode ActiveLayoutSpaceMode
    {
        get => IsLayoutViewportActive ? CadLayoutSpaceMode.Model : CadLayoutSpaceMode.Paper;
        set
        {
            if (ActiveLayoutId is null || value == ActiveLayoutSpaceMode)
                return;

            if (value == CadLayoutSpaceMode.Paper)
            {
                ExitLayoutViewport();
                return;
            }

            var layout = CadEditor.Document.GetLayout(ActiveLayoutId.Value);
            var viewport = ResolvePreferredLayoutViewport(layout);
            if (viewport is not null)
                ActivateLayoutViewport(viewport.Id);
        }
    }

    public bool IsPastePreviewActive => _paste.IsPreviewActive;
    internal CadClipboardSnapshot? ActivePasteSnapshot => _paste.IsPreviewActive ? _paste.Snapshot : null;
    public BlockId? BlockInsertionDefinitionId => _insertBlockDefinitionId;
    public double BlockInsertionRotationDegrees => _insertBlockRotationRadians * 180.0 / Math.PI;
    public double BlockInsertionScaleX => _insertBlockScaleX;
    public double BlockInsertionScaleY => _insertBlockScaleY;

    public CadDrawingDefaultsViewModel DrawingDefaults { get; } = new();

    public bool IsPanning => _pan.IsPanning || _layoutPan.IsPanning;
    public CadCanvasCursorKind CanvasCursor => IsPanning || _gripDrag.IsActive
        ? CadCanvasCursorKind.Hand
        : CadCanvasCursorKind.Arrow;
    public CadUserSettings UserSettings { get; private set; } = CadUserSettings.CreateDefault();

    public CadDocumentViewModel(
        IPublisher<CadDocumentInteractionStateChangedMessage> interactionStateChangedPublisher,
        IPublisher<CadDocumentViewSettingsChangedMessage> viewSettingsChangedPublisher,
        IPublisher<CadSelectionFilterChangedMessage> selectionFilterChangedPublisher,
        IAsyncPublisher<CadCommandActivityMessage> commandActivityPublisher,
        IAsyncPublisher<CadInteractionActivityMessage> interactionActivityPublisher,
        ISubscriber<CadOleObjectUpdatedMessage> oleObjectUpdatedSubscriber,
        ICadClipboardStore clipboardStore,
        IImageImportService imageImportService,
        IClipboardTextService clipboardTextService,
        IOleHostService oleHostService,
        ISnackbarService snackbarService,
        ICadRenderSessionFactory renderSessionFactory,
        IAccessibilityAnnouncer? accessibilityAnnouncer = null)
    {
        ArgumentNullException.ThrowIfNull(imageImportService);
        ArgumentNullException.ThrowIfNull(clipboardTextService);
        ArgumentNullException.ThrowIfNull(snackbarService);
        ArgumentNullException.ThrowIfNull(oleHostService);
        ArgumentNullException.ThrowIfNull(oleObjectUpdatedSubscriber);
        ArgumentNullException.ThrowIfNull(clipboardStore);
        _renderRequests = new CadRenderRequestQueue(RenderCore);
        RenderSession = (renderSessionFactory ?? throw new ArgumentNullException(nameof(renderSessionFactory))).Create();
        CadOleSessionController? initializingOleSessions = null;
        try
        {
            _interactionStateChangedPublisher = interactionStateChangedPublisher;
            _viewSettingsChangedPublisher = viewSettingsChangedPublisher;
            _selectionFilterChangedPublisher = selectionFilterChangedPublisher;
            _commandActivityPublisher = commandActivityPublisher;
            _interactionActivityPublisher = interactionActivityPublisher;
            _imageImportService = imageImportService ?? throw new ArgumentNullException(nameof(imageImportService));
            _clipboardTextService = clipboardTextService ?? throw new ArgumentNullException(nameof(clipboardTextService));
            _snackbarService = snackbarService ?? throw new ArgumentNullException(nameof(snackbarService));
            _accessibilityAnnouncer = accessibilityAnnouncer ?? NullAccessibilityAnnouncer.Instance;
            _screenToWorld = ScreenToWorld;
            _worldToScreen = WorldToScreen;
            _screenToSnappedWorld = ScreenToSnappedWorld;
            _canSelectEntity = CanSelectEntity;
            _createEntityPreviewStyle = CreateEntityPreviewStyle;
            _resolveContinueArcBase = ResolveContinueArcBase;
            _createDrawingTextRequest = CreateDrawingTextRequest;
            _entityBoundsQuery = QueryEntityBounds;
            _entityBoundsQueryInto = QueryEntityBounds;
            _entityBoundsCount = (owner, bounds) => CadEditor.SpatialIndex.CountIntersecting(owner, bounds);
            _oleSessions = initializingOleSessions = new CadOleSessionController(CadEditor, oleHostService, oleObjectUpdatedSubscriber,
                entityId =>
                {
                    RenderSession.InvalidateOleBitmap(entityId);
                    RequestRender();
                });
            RenderSession.SetOleDrawCallback(_oleSessions.Draw);
            RenderSession.SetOleReleaseCallback(_oleSessions.Release);
            _paste = new CadPasteInteractionController(clipboardStore);
            DrawingDefaults.DefaultsChanged += OnDrawingDefaultsChanged;
            CadEditor.EditorStateChanged += OnEditorStateChanged;
            CadEditor.CommandActivity += OnCommandActivity;
            Direct2dCad.Lang.CadUiText.Track(this, static model => model.OnAnnotationsLanguageChanged());
        }
        catch (Exception initializationError)
        {
            List<Exception>? cleanupErrors = null;
            try { initializingOleSessions?.Dispose(); }
            catch (Exception exception) { (cleanupErrors ??= []).Add(exception); }
            try { RenderSession.Dispose(); }
            catch (Exception exception) { (cleanupErrors ??= []).Add(exception); }
            if (cleanupErrors is not null)
                throw new AggregateException("Render session initialization and cleanup failed.",
                    new[] { initializationError }.Concat(cleanupErrors));
            throw;
        }
    }

    internal void ReportPropertyError(string message)
    {
        if (!string.IsNullOrWhiteSpace(message))
            _snackbarService.Enqueue(message, level: CadMessageLevel.Error);
    }

    internal void ReplaceEditor(CadEditor editor)
    {
        ArgumentNullException.ThrowIfNull(editor);
        _layoutPan.Cancel();
        _pan.End();
        OnPropertyChanged(nameof(IsPanning));
        ClearBooleanInteraction();
        BeginDimension(CadCanvasToolMode.Select);
        BeginEditInteraction(CadCanvasToolMode.Select);
        _insertBlockDefinitionId = null;
        _layoutViewportCreation.Clear();
        _dynamicInputStep = null;
        _objectSnap.Clear();
        _lastCommandLineInputPoint = null;
        StepInputError = string.Empty;
        CadCanvasToolMode = CadCanvasToolMode.Select;
        var wasAttached = _renderResources.IsAttached;
        if (wasAttached)
            DetachRenderResources();

        _oleSessions.ReplaceEditor(editor);
        CadEditor.EditorStateChanged -= OnEditorStateChanged;
        CadEditor.CommandActivity -= OnCommandActivity;
        CadEditor = editor ?? throw new ArgumentNullException(nameof(editor));
        CadEditor.DocumentCommands.Settings.MaximumUndoBytes = UserSettings.General.HistoryBudgetMegabytes * 1024L * 1024;
        CadEditor.EditorCommands.Settings.MaximumUndoBytes = UserSettings.General.HistoryBudgetMegabytes * 1024L * 1024;
        CadEditor.EditorStateChanged += OnEditorStateChanged;
        CadEditor.CommandActivity += OnCommandActivity;
        _viewportInitialization.ResetInitialView();
        _spaceViewportState.Reset();
        ResetViewHistory();
        _preferredLayoutViewports.Clear();
        ActiveLayoutViewportId = null;
        ActiveLayoutId = null;
        SetEditingBlock(null);
        CadEditor.ActiveOwnerBlockId = BlockId.ModelSpace;
        _viewportInitialization.ApplyCurrentSize(CadEditor);
        RefreshPointerWorldStatus();
        _layerChoice.PasteTargetLayerId = ResolveExistingDrawingLayerId(_layerChoice.PasteTargetLayerId);
        ClearInteractionState(clearClipboard: false, render: false);
        RefreshDrawingEntityName();
        _overlayScenes.ClearHandleScene();

        if (wasAttached)
            AttachRenderResources();

        RaiseInteractionStateChanged();
        RequestRender();
    }

    public void AttachRenderResources()
    {
        ThrowIfDisposed();
        _documentInvalidation.Reset(
            CadEditor.Document,
            CreateDocumentInvalidationCalculator());
        _deferredDocumentInvalidation = CadRenderInvalidation.Empty;
        _renderResources.Attach(
            CadEditor,
            RenderSession,
            _overlayScenes.TransientScene,
            _overlayScenes.HandleScene,
            OnDocumentChanged);
        EnsureActiveLayoutViewportStillExists();
        EnsureBlockInteractionStillValid();
        PruneSelectionToFilter();
        OnPropertyChanged(nameof(DocumentUnit));
        OnPropertyChanged(nameof(DocumentLengthPrecision));
        OnPropertyChanged(nameof(DocumentAnglePrecision));
        OnPropertyChanged(nameof(CurrentPointerWorldXDisplay));
        OnPropertyChanged(nameof(CurrentPointerWorldYDisplay));
    }

    public void DetachRenderResources()
    {
        _renderResources.Detach(CadEditor, RenderSession, OnDocumentChanged);
    }

    public void SetViewportSize(double width, double height)
    {
        _viewportInitialization.SetViewportSize(CadEditor, width, height);
        RefreshPointerWorldStatus();
        if (_fitToWindowPending && width > 1 && height > 1)
            FitToWindow();
    }

    public void SetRenderSize(int width, int height)
    {
        RenderSession.SetSize(Math.Max(1, width), Math.Max(1, height));
    }

    /// <summary>
    /// Sizes the render surface to the control's layout size in DIPs (fractional) at the monitor's physical
    /// pixels per DIP.
    /// </summary>
    public void SetRenderSize(double width, double height, double pixelScale)
    {
        RenderSession.SetSize(Math.Max(1, width), Math.Max(1, height), pixelScale);
    }

    public void ApplyUserSettings(CadUserSettings? settings)
    {
        CadEditor.DocumentCommands.Settings.MaximumUndoBytes = (settings?.General.HistoryBudgetMegabytes ?? 256) * 1024L * 1024;
        CadEditor.EditorCommands.Settings.MaximumUndoBytes = (settings?.General.HistoryBudgetMegabytes ?? 256) * 1024L * 1024;
        UserSettings = settings ?? CadUserSettings.CreateDefault();
        UserSettings.Normalize();
        RenderSession.SetGraphicsDeviceMode(
            UserSettings.Rendering.GraphicsDeviceMode);
        ShowFramesPerSecond = UserSettings.Rendering.ShowFramesPerSecond;
        RequestRender();
    }

    public void SetBackgroundColor(CadColor color)
    {
        if (CadEditor.Document.ViewSettings.BackgroundColor == color)
            return;

        CadEditor.SetBackgroundColor(color);
    }

    public CadCanvasInteractionResult SetToolMode(CadCanvasToolMode toolMode)
    {
        if (CadEditor.Document.IsReadOnly && toolMode is not (CadCanvasToolMode.Select or CadCanvasToolMode.Measure))
        {
            _snackbarService.Enqueue(Direct2dCad.Lang.CadUiText.Get(Direct2dCad.Lang.LangKeys.CompatibilityReadOnly));
            return CadCanvasInteractionResult.NotHandled;
        }
        ClearBooleanInteraction();
        var modeChanged = CadCanvasToolMode != toolMode;
        var suppressPrompt = _suppressStepPrompt;
        _suppressStepPrompt = true;
        try
        {
            _dynamicInputStep = null;
            BeginDimension(toolMode);
            BeginEditInteraction(toolMode);
            BeginTransformInteraction(toolMode);
            BeginMeasureInteraction(toolMode);
            BeginMatchPropertiesInteraction(toolMode);
            if (modeChanged && toolMode != CadCanvasToolMode.Select)
                CadEditor.Selection.Clear();
            if (toolMode != CadCanvasToolMode.InsertBlock)
                _insertBlockDefinitionId = null;
            if (toolMode != CadCanvasToolMode.LayoutViewport)
                _layoutViewportCreation.Clear();
            CadCanvasToolMode = toolMode;
            RememberRepeatableToolMode(toolMode);
            _objectSnap.Clear();
            StepInputError = "";
            if (modeChanged)
                RefreshDrawingEntityName();
            _lastCommandLineInputPoint = null;
            ClearInteractionState(clearClipboard: false);
            if (IsCurveEditTool) CadEditor.Selection.Replace(_editTargets);
            else if (IsTransformTool) CadEditor.Selection.Replace(_transformTargets);
            else if (IsMatchPropertiesTool && _matchSourceEntityId is { } matchSource) CadEditor.Selection.Replace([matchSource]);
            RaiseInteractionStateChanged(clearBlockDefinitionSelection: modeChanged);
            if (modeChanged)
                PublishInteractionActivity(Direct2dCad.Lang.CadUiText.Format(Direct2dCad.Lang.LangKeys.InteractionToolModeFormat,
                    Direct2dCad.Lang.CadUiText.GetOrDefault("L10nMode" + toolMode,
                        Direct2dCad.Lang.CadUiText.GetOrDefault(toolMode.ToString(), toolMode.ToString()))));
            return new CadCanvasInteractionResult(
                true,
                ReleaseMouseCapture: true,
                Cursor: CanvasCursor);
        }
        finally
        {
            _suppressStepPrompt = suppressPrompt;
            PublishCurrentStepPrompt();
        }
    }

    public void Dispose()
    {
        if (_disposed)
            return;

        _disposed = true;
        _renderRequests.Close();

        List<Exception>? cleanupErrors = null;
        void Cleanup(Action action)
        {
            try { action(); }
            catch (Exception exception) { (cleanupErrors ??= []).Add(exception); }
        }

        Cleanup(ClearBooleanInteraction);
        Cleanup(_layoutPan.Cancel);
        Cleanup(() => _pan.End());
        Cleanup(DetachRenderResources);
        Cleanup(_oleSessions.Dispose);
        CadEditor.EditorStateChanged -= OnEditorStateChanged;
        CadEditor.CommandActivity -= OnCommandActivity;
        DrawingDefaults.DefaultsChanged -= OnDrawingDefaultsChanged;
        // The session owns a process-budget lease, so an earlier platform/OLE
        // cleanup failure must never leave it registered for the app lifetime.
        Cleanup(RenderSession.Dispose);

        if (cleanupErrors is { Count: 1 })
            System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(cleanupErrors[0]).Throw();
        if (cleanupErrors is not null)
            throw new AggregateException("Document cleanup failed.", cleanupErrors);
    }

    private void ThrowIfDisposed()
    {
        if (_disposed)
            throw new ObjectDisposedException(nameof(CadDocumentViewModel));
    }

}
