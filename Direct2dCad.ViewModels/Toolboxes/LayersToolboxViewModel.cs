using AvalonDock.Core;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Direct2dCad.Db;
using Direct2dCad.Db.Cad;
using Direct2dCad.Lang;
using Direct2dCad.Lang.Strings;
using Direct2dCad.ViewModels.Collections;
using Direct2dCad.ViewModels.Services.Events;
using Direct2dCad.ViewModels.Services.Platform;
using Direct2dCad.ViewModels.Services.Platform.Notifications;
using MessagePipe;

namespace Direct2dCad.ViewModels.Toolboxes;

public partial class LayersToolboxViewModel : CadToolboxViewModelBase, IDisposable
{
    private CadDocumentViewModel? _documentViewModel;
    private int _attachmentVersion;
    private readonly IDisposable _interactionStateChangedSubscription;
    private readonly IDialogService _dialogService;
    private readonly ISnackbarService _snackbarService;
    private Editor.CadEditor? _lastRefreshedEditor;
    private long _lastRefreshVersion = -1;
    private LayerId? _lastDrawingLayerId;
    private bool _isSyncingCurrentLayer;

    public LayersToolboxViewModel(
        IToolboxLayoutSettingsStore toolboxLayoutSettingsStore,
        IDialogService dialogService,
        ISnackbarService snackbarService,
        IToolboxIconProvider toolboxIconProvider,
        ISubscriber<CadDocumentInteractionStateChangedMessage> interactionStateChangedSubscriber)
        : base(toolboxLayoutSettingsStore, "toolbox.layers", DockZone.BottomLeft, isOpenByDefault: true)
    {
        TitleKey = LangKeys.Layers;
        _interactionStateChangedSubscription = interactionStateChangedSubscriber.Subscribe(OnInteractionStateChanged);
        Icon = toolboxIconProvider.Layers;
        Shortcut = "Ctrl+Shift+L";
        _dialogService = dialogService;
        _snackbarService = snackbarService;
        CanClose = false;
    }
    public ObservableRangeCollection<LayerItemViewModel> Layers { get; } = [];

    public bool HasDocument => _documentViewModel is not null;

    public bool HasLayers => Layers.Count > 0;

    [ObservableProperty]
    public partial LayerItemViewModel? SelectedLayer { get; set; }

    [ObservableProperty]
    public partial LayerItemViewModel? CurrentDrawingLayer { get; set; }

    partial void OnCurrentDrawingLayerChanged(LayerItemViewModel? value)
    {
        if (_isSyncingCurrentLayer || value is null || _documentViewModel is null)
            return;

        SetCurrentLayer(value);
    }

    [RelayCommand]
    private void SetCurrentLayer(LayerItemViewModel? layer)
    {
        var target = layer ?? SelectedLayer;
        if (target is null || _documentViewModel is null || !Layers.Contains(target))
            return;
        if (!GuardEditable(target.LayerId))
            return;

        _documentViewModel.DrawingLayerId = target.LayerId;
        SyncCurrentDrawingLayer();
    }

    private void SyncCurrentDrawingLayer()
    {
        var drawingLayerId = _documentViewModel?.DrawingLayerId;
        _lastDrawingLayerId = drawingLayerId;
        LayerItemViewModel? current = null;
        foreach (var item in Layers)
        {
            var isCurrent = drawingLayerId is { } id && item.LayerId.Equals(id);
            item.SetIsCurrentDrawingLayer(isCurrent);
            if (isCurrent)
                current = item;
        }

        _isSyncingCurrentLayer = true;
        try
        {
            CurrentDrawingLayer = current;
        }
        finally
        {
            _isSyncingCurrentLayer = false;
        }
    }

    public void Attach(CadDocumentViewModel? documentViewModel)
    {
        if (ReferenceEquals(_documentViewModel, documentViewModel))
        {
            RefreshLayers();
            return;
        }

        _attachmentVersion++;
        _documentViewModel = documentViewModel;

        OnPropertyChanged(nameof(HasDocument));
        RefreshLayers();
    }

    private bool CanEditDocument => _documentViewModel is { CadEditor.Document.IsReadOnly: false };

    private bool GuardEditable(LayerId? restoreLayerId = null)
    {
        if (_documentViewModel is null)
            return false;
        if (!_documentViewModel.CadEditor.Document.IsReadOnly)
            return true;
        if (restoreLayerId is { } id)
            RestoreLayerItems(id);
        _snackbarService.Enqueue(_documentViewModel.CadEditor.Document.CompatibilityNotice ?? "The document is read-only.", level: CadMessageLevel.Warning);
        return false;
    }

    public void MoveLayer(LayerItemViewModel layer, int insertIndex)
    {
        if (!GuardEditable(layer.LayerId))
            return;

        var oldIndex = Layers.IndexOf(layer);
        if (oldIndex < 0)
            return;

        var ordered = Layers.ToList();
        ordered.RemoveAt(oldIndex);

        if (insertIndex > oldIndex)
            insertIndex--;

        insertIndex = Math.Clamp(insertIndex, 0, ordered.Count);
        if (oldIndex == insertIndex)
            return;

        ordered.Insert(insertIndex, layer);
        ApplyLayerOrder(ordered);
        RefreshLayers(layer.LayerId);
    }

    internal void RenameLayer(LayerItemViewModel layer, string name)
    {
        if (_documentViewModel is null || !Layers.Contains(layer))
            return;
        if (!GuardEditable(layer.LayerId))
            return;

        if (string.IsNullOrWhiteSpace(name))
        {
            RestoreLayerItems(layer.LayerId);
            return;
        }

        var currentLayer = _documentViewModel.CadEditor.Document.GetLayer(layer.LayerId);
        if (string.Equals(currentLayer.Name, name.Trim(), StringComparison.Ordinal))
        {
            // Only surrounding spaces differ; show the stored name rather than the typed text.
            if (!string.Equals(currentLayer.Name, name, StringComparison.Ordinal))
                RestoreLayerItems(layer.LayerId);
            return;
        }

        if (_documentViewModel.CadEditor.Document.Layers.Values.Any(x =>
                !x.Id.Equals(layer.LayerId) &&
                string.Equals(x.Name, name.Trim(), StringComparison.OrdinalIgnoreCase)))
        {
            _snackbarService.Enqueue(Strings.LayerNameAlreadyExists, level: CadMessageLevel.Warning);
            RestoreLayerItems(layer.LayerId);
            return;
        }

        ExecuteAndRefresh(
            () => _documentViewModel.CadEditor.RenameLayer(layer.LayerId, name),
            layer.LayerId);
    }

    internal void SetLayerState(LayerItemViewModel layer)
    {
        if (_documentViewModel is null || !Layers.Contains(layer))
            return;
        if (!GuardEditable(layer.LayerId))
            return;

        ExecuteAndRefresh(
            () => _documentViewModel.CadEditor.SetLayerState(
                layer.LayerId,
                layer.IsVisible,
                layer.IsLocked,
                layer.IsFrozen),
            layer.LayerId);
    }

    internal void SetLayerAppearance(LayerItemViewModel layer)
    {
        if (_documentViewModel is null || !Layers.Contains(layer))
            return;
        if (!GuardEditable(layer.LayerId))
            return;

        var lineWeight = ResolveLayerLineWeight(layer.LineWeight);
        var currentLayer = _documentViewModel.CadEditor.Document.GetLayer(layer.LayerId);
        if (currentLayer.Color == layer.Color && currentLayer.LineWeight == lineWeight)
        {
            // An invalid weight resolves to the current one; replace it on screen.
            RestoreLayerItems(layer.LayerId);
            return;
        }

        ExecuteAndRefresh(
            () => _documentViewModel.CadEditor.SetLayerAppearance(
                layer.LayerId,
                layer.Color,
                lineWeight),
            layer.LayerId);
        _documentViewModel.UpdateDrawingDefaultsForLayerAppearance(
            layer.LayerId,
            layer.Color,
            lineWeight);
    }

    internal void SetLayerPriority(LayerItemViewModel layer)
    {
        if (_documentViewModel is null || !Layers.Contains(layer))
            return;
        if (!GuardEditable(layer.LayerId))
            return;

        // Reorder the existing items immediately so the toolbox stays in sync
        // while the document command is being applied and refreshed.
        ReorderLayerItems();

        var document = _documentViewModel.CadEditor.Document;
        var priorities = document.Layers.Values.ToDictionary(
            currentLayer => currentLayer.Id,
            currentLayer => document.DocumentSettings.LayerDrawingPriority.GetPriority(currentLayer.Id));

        if (!priorities.TryGetValue(layer.LayerId, out var currentPriority) ||
            currentPriority == layer.Priority)
            return;

        priorities[layer.LayerId] = layer.Priority;
        ExecuteAndRefresh(
            () => _documentViewModel.CadEditor.SetLayerDrawingPriorities(priorities),
            layer.LayerId);
    }

    partial void OnSelectedLayerChanged(LayerItemViewModel? value)
    {
        DeleteSelectedLayerCommand.NotifyCanExecuteChanged();
        MoveSelectedLayerUpCommand.NotifyCanExecuteChanged();
        MoveSelectedLayerDownCommand.NotifyCanExecuteChanged();
    }

    [RelayCommand]
    private void Refresh()
    {
        _lastRefreshVersion = -1;
        RefreshLayers(SelectedLayer?.LayerId);
    }

    [RelayCommand(CanExecute = nameof(CanAddLayer))]
    private void AddLayer()
    {
        if (!GuardEditable())
            return;

        var document = _documentViewModel!.CadEditor.Document;
        var name = CreateUniqueLayerName(document.Layers.Values);
        var priority = Layers.Count == 0 ? 0 : Layers.Min(x => x.Priority) - 1;
        var layerId = _documentViewModel.CadEditor.CreateLayer(
            name,
            CadColor.Green,
            CadLineWeight.Default,
            drawingPriority: priority);

        RefreshLayers(layerId);
    }

    private bool CanAddLayer()
    {
        return CanEditDocument;
    }

    [RelayCommand(CanExecute = nameof(CanDeleteSelectedLayer))]
    private async Task DeleteSelectedLayer()
    {
        if (_documentViewModel is null || SelectedLayer is not { } layer || !Layers.Contains(layer) || Layers.Count <= 1)
            return;
        if (!GuardEditable(layer.LayerId))
            return;

        var documentViewModel = _documentViewModel;
        var attachmentVersion = _attachmentVersion;

        var message = string.Format(
           Strings.LayerDeleteConfirmMessageFormat,
           layer.Name,
           Environment.NewLine);

        var deleteConfirmed = await _dialogService.ShowOrReplaceMessageDialogWithCancelAsync(
            message,
            Strings.LayerDeleteConfirmTitle,
            ViewServiceIdentifiers.RootDialogHost);

        if (!deleteConfirmed || attachmentVersion != _attachmentVersion || !CanEditDocument)
            return;

        var fallbackSelection = Layers.FirstOrDefault(x => !ReferenceEquals(x, layer))?.LayerId;
        ExecuteAndRefresh(
            () => documentViewModel.CadEditor.DeleteLayer(layer.LayerId),
            fallbackSelection);
    }

    private bool CanDeleteSelectedLayer()
    {
        return CanEditDocument && Layers.Count > 1;
    }

    [RelayCommand(CanExecute = nameof(CanMoveSelectedLayerUp))]
    private void MoveSelectedLayerUp()
    {
        if (SelectedLayer is null)
            return;

        MoveLayer(SelectedLayer, Math.Max(0, Layers.IndexOf(SelectedLayer) - 1));
    }

    private bool CanMoveSelectedLayerUp()
    {
        return CanEditDocument && SelectedLayer is { } selected && Layers.IndexOf(selected) > 0;
    }

    [RelayCommand(CanExecute = nameof(CanMoveSelectedLayerDown))]
    private void MoveSelectedLayerDown()
    {
        if (SelectedLayer is null)
            return;

        MoveLayer(SelectedLayer, Math.Max(0, Layers.IndexOf(SelectedLayer) + 2));
    }

    private bool CanMoveSelectedLayerDown()
    {
        return CanEditDocument &&
               SelectedLayer is { } selected &&
               Layers.IndexOf(selected) >= 0 &&
               Layers.IndexOf(selected) < Layers.Count - 1;
    }

    private void OnInteractionStateChanged(CadDocumentInteractionStateChangedMessage message)
    {
        if (!ReferenceEquals(message.DocumentViewModel, _documentViewModel))
            return;

        RefreshLayers(SelectedLayer?.LayerId);
    }

    public void Dispose()
    {
        Attach(null);
        _interactionStateChangedSubscription.Dispose();
    }

    private void RefreshLayers(LayerId? selectedLayerId = null)
    {
        var editor = _documentViewModel?.CadEditor;
        var drawingLayerId = _documentViewModel?.DrawingLayerId;
        if (ReferenceEquals(editor, _lastRefreshedEditor) &&
            (editor?.LayerChangeVersion ?? 0) == _lastRefreshVersion &&
            (selectedLayerId is null || SelectedLayer?.LayerId == selectedLayerId))
        {
            if (_lastDrawingLayerId != drawingLayerId)
                SyncCurrentDrawingLayer();
            return;
        }

        var sameEditor = ReferenceEquals(editor, _lastRefreshedEditor);
        selectedLayerId ??= sameEditor ? SelectedLayer?.LayerId : null;
        var existing = sameEditor ? Layers.ToDictionary(item => item.LayerId) : [];
        var items = new List<LayerItemViewModel>();

        if (editor is not null)
        {
            var document = editor.Document;
            foreach (var layer in document.Layers.Values
                         .OrderByDescending(x => document.DocumentSettings.LayerDrawingPriority.GetPriority(x.Id))
                         .ThenByDescending(x => x.Id.Value))
            {
                var priority = document.DocumentSettings.LayerDrawingPriority.GetPriority(layer.Id);
                var count = document.GetEntityCountOnLayer(layer.Id);
                if (existing.TryGetValue(layer.Id, out var item))
                    item.RefreshFromLayer(layer, priority, count);
                else
                    item = new LayerItemViewModel(this, layer, priority, count);
                items.Add(item);
            }
        }

        if (!Layers.SequenceEqual(items))
            Layers.ReplaceRange(items);
        _lastRefreshedEditor = editor;
        _lastRefreshVersion = editor?.LayerChangeVersion ?? 0;

        OnPropertyChanged(nameof(HasLayers));
        SelectedLayer = selectedLayerId is { } layerId
            ? Layers.FirstOrDefault(x => x.LayerId.Equals(layerId)) ?? Layers.FirstOrDefault()
            : Layers.FirstOrDefault();
        SyncCurrentDrawingLayer();

        AddLayerCommand.NotifyCanExecuteChanged();
        DeleteSelectedLayerCommand.NotifyCanExecuteChanged();
        MoveSelectedLayerUpCommand.NotifyCanExecuteChanged();
        MoveSelectedLayerDownCommand.NotifyCanExecuteChanged();
    }

    private void ReorderLayerItems()
    {
        var ordered = Layers
            .OrderByDescending(layer => layer.Priority)
            .ThenByDescending(layer => layer.LayerId.Value)
            .ToList();

        for (var index = 0; index < ordered.Count; index++)
        {
            var currentIndex = Layers.IndexOf(ordered[index]);
            if (currentIndex != index)
                Layers.Move(currentIndex, index);
        }
    }

    private void ApplyLayerOrder(IReadOnlyList<LayerItemViewModel> orderedLayers)
    {
        if (_documentViewModel is null)
            return;

        var priorities = orderedLayers
            .Select((layer, index) => new { layer.LayerId, Priority = orderedLayers.Count - index - 1 })
            .ToDictionary(x => x.LayerId, x => x.Priority);
        _documentViewModel.CadEditor.SetLayerDrawingPriorities(priorities);
    }

    private void ExecuteAndRefresh(Action execute, LayerId? selectedLayerId)
    {
        var executed = false;
        try
        {
            execute();
            executed = true;
        }
        finally
        {
            if (executed)
                RefreshLayers(selectedLayerId);
            else
                RestoreLayerItems(selectedLayerId);
        }
    }

    // The edited item already shows the user's value. When the document does not take it, the
    // layer version is unchanged and a normal refresh would skip, leaving the rejected value
    // on screen, so force the items back to the document's state.
    private void RestoreLayerItems(LayerId? selectedLayerId)
    {
        _lastRefreshVersion = -1;
        RefreshLayers(selectedLayerId);
    }

    // The names are read once into a set: trying each candidate against every layer took 230 ms at 10,000 layers.
    internal static string CreateUniqueLayerName(IEnumerable<CadLayer> layers)
    {
        var names = new HashSet<string>(layers.Select(layer => layer.Name), StringComparer.OrdinalIgnoreCase);
        for (var index = 1; ; index++)
        {
            var name = $"Layer {index}";
            if (!names.Contains(name))
                return name;
        }
    }

    private static CadLineWeight ResolveLayerLineWeight(double value)
    {
        return value > 0 && !double.IsNaN(value) && !double.IsInfinity(value)
            ? new CadLineWeight(value)
            : CadLineWeight.Default;
    }
}

public sealed partial class LayerItemViewModel : ObservableObject
{
    private readonly LayersToolboxViewModel _owner;
    private bool _isRefreshing;

    public LayerItemViewModel(
        LayersToolboxViewModel owner,
        CadLayer layer,
        int priority,
        int entityCount)
    {
        _owner = owner ?? throw new ArgumentNullException(nameof(owner));
        LayerId = layer.Id;
        RefreshFromLayer(layer, priority, entityCount);
        Direct2dCad.Lang.CadUiText.Track(this, static item => item.OnPropertyChanged(nameof(ToolTipText)));
    }

    public LayerId LayerId { get; }

    public string LayerIdText => LayerId.Value.ToString();

    public bool IsDefaultLayer => LayerId.Equals(LayerId.Default);

    public string ToolTipText => string.Format(
        Direct2dCad.Lang.CadUiText.GetOrDefault(Direct2dCad.Lang.LangKeys.LayerTooltipFormat, "Id: {0}, Entities: {1}"),
        LayerIdText,
        EntityCount);

    [ObservableProperty]
    public partial string Name { get; set; } = string.Empty;

    [ObservableProperty]
    public partial bool IsVisible { get; set; }

    [ObservableProperty]
    public partial bool IsLocked { get; set; }

    [ObservableProperty]
    public partial bool IsFrozen { get; set; }

    [ObservableProperty]
    public partial CadColor Color { get; set; }

    [ObservableProperty]
    public partial double LineWeight { get; set; }

    [ObservableProperty]
    public partial int Priority { get; set; }

    [ObservableProperty]
    public partial int EntityCount { get; private set; }

    [ObservableProperty]
    public partial bool IsCurrentDrawingLayer { get; private set; }

    [RelayCommand]
    private void SetAsCurrent() => _owner.SetCurrentLayerCommand.Execute(this);

    internal void SetIsCurrentDrawingLayer(bool value) => IsCurrentDrawingLayer = value;

    public void RefreshFromLayer(CadLayer layer, int priority, int entityCount)
    {
        _isRefreshing = true;
        try
        {
            Name = layer.Name;
            IsVisible = layer.IsVisible;
            IsLocked = layer.IsLocked;
            IsFrozen = layer.IsFrozen;
            Color = layer.Color;
            LineWeight = layer.LineWeight.IsByLayer ? CadLineWeight.Default.Value : layer.LineWeight.Value;
            Priority = priority;
            EntityCount = entityCount;
        }
        finally
        {
            _isRefreshing = false;
        }

        OnPropertyChanged(nameof(ToolTipText));
    }

    partial void OnNameChanged(string value)
    {
        if (_isRefreshing)
            return;

        _owner.RenameLayer(this, value);
    }

    partial void OnColorChanged(CadColor value) => CommitAppearance();

    partial void OnLineWeightChanged(double value) => CommitAppearance();

    partial void OnPriorityChanged(int value)
    {
        if (_isRefreshing)
            return;

        _owner.SetLayerPriority(this);
    }

    partial void OnIsVisibleChanged(bool value) => CommitState();

    partial void OnIsLockedChanged(bool value) => CommitState();

    partial void OnIsFrozenChanged(bool value) => CommitState();

    private void CommitState()
    {
        if (_isRefreshing)
            return;

        _owner.SetLayerState(this);
    }

    private void CommitAppearance()
    {
        if (_isRefreshing)
            return;

        _owner.SetLayerAppearance(this);
    }
}
