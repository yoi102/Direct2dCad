using System.ComponentModel;
using AvalonDock.Core;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Direct2dCad.Db;
using Direct2dCad.Db.Cad;
using Direct2dCad.Db.Data.Entities;
using Direct2dCad.Db.Geometry;
using Direct2dCad.Editor;
using Direct2dCad.ViewModels.Collections;
using Direct2dCad.ViewModels.Services.Events;
using Direct2dCad.ViewModels.Services.Interactions;
using Direct2dCad.ViewModels.Services.Platform;
using MessagePipe;

namespace Direct2dCad.ViewModels.Toolboxes;

public partial class EntitySearchToolboxViewModel : CadToolboxViewModelBase, IDisposable
{
    private readonly IDisposable _interactionStateChangedSubscription;
    private CadDocumentViewModel? _documentViewModel;
    private bool _isRefreshing;
    private bool _needsRefresh;
    private readonly Dictionary<EntityId, int> _resultIndices = [];
    private (CadEditor? Editor, long Version, BlockId? Owner)? _lastRefreshState;

    public EntitySearchToolboxViewModel(
        IToolboxLayoutSettingsStore toolboxLayoutSettingsStore,
        IToolboxIconProvider toolboxIconProvider,
        ISubscriber<CadDocumentInteractionStateChangedMessage> interactionStateChangedSubscriber)
        : base(toolboxLayoutSettingsStore, "toolbox.entity-search", DockZone.RightTop, isOpenByDefault: false)
    {
        TitleKey = Direct2dCad.Lang.LangKeys.EntitySearch;
        _interactionStateChangedSubscription = interactionStateChangedSubscriber.Subscribe(OnInteractionStateChanged);
        PropertyChanged += OnToolboxPropertyChanged;
        Icon = toolboxIconProvider.Search;
        Shortcut = "Ctrl+Shift+T";
        CanClose = false;
    }

    [ObservableProperty]
    public partial string SearchText { get; set; } = string.Empty;

    [ObservableProperty]
    public partial CadEntitySearchScope SearchScope { get; set; } = CadEntitySearchScope.CurrentSpace;

    [ObservableProperty]
    public partial EntitySearchLayerFilterOption? SelectedLayerFilter { get; set; }

    [ObservableProperty]
    public partial EntitySearchTypeFilterOption? SelectedTypeFilter { get; set; }

    [ObservableProperty]
    public partial EntitySearchResultItemViewModel? SelectedResult { get; set; }

    public ObservableRangeCollection<EntitySearchLayerFilterOption> LayerFilters { get; } = [];

    public ObservableRangeCollection<EntitySearchTypeFilterOption> TypeFilters { get; } = [];

    public ObservableRangeCollection<EntitySearchResultItemViewModel> Results { get; } = [];

    public bool HasDocument => _documentViewModel is not null;

    public bool HasResults => Results.Count > 0;

    public string ScopeText => GetResourceText("EntitySearchScope", "Scope");

    public string CurrentSpaceText => GetResourceText("EntitySearchCurrentSpace", "Current space");

    public string EntireDocumentText => GetResourceText("EntitySearchEntireDocument", "Entire document");

    public string SearchHintText => GetResourceText("EntitySearchHint", "Entity name, ID, layer, or type");

    public string LayerHintText => GetResourceText("EntitySearchLayerHint", "Layer");

    public string TypeHintText => GetResourceText("EntitySearchTypeHint", "Type");

    public string ResultSummary => _documentViewModel is null
        ? GetResourceText("EntitySearchNoDocument", "No document")
        : string.Format(
            GetResourceText("EntitySearchResultCountFormat", "{0} entities"),
            Results.Count);

    public void Attach(CadDocumentViewModel? documentViewModel)
    {
        if (ReferenceEquals(_documentViewModel, documentViewModel))
        {
            if (IsOpen)
                RefreshIfChanged();
            else
                _needsRefresh = true;
            return;
        }

        _documentViewModel = documentViewModel;
        _lastRefreshState = null;
        OnPropertyChanged(nameof(HasDocument));

        if (documentViewModel is null)
        {
            ClearResults();
            return;
        }

        if (IsOpen)
            Refresh();
        else
        {
            _needsRefresh = true;
            OnPropertyChanged(nameof(ResultSummary));
        }
    }

    public void Dispose()
    {
        PropertyChanged -= OnToolboxPropertyChanged;
        _interactionStateChangedSubscription.Dispose();
    }

    protected override void OnLanguageChanged()
    {
        base.OnLanguageChanged();
        OnPropertyChanged(nameof(ScopeText));
        OnPropertyChanged(nameof(CurrentSpaceText));
        OnPropertyChanged(nameof(EntireDocumentText));
        OnPropertyChanged(nameof(SearchHintText));
        OnPropertyChanged(nameof(LayerHintText));
        OnPropertyChanged(nameof(TypeHintText));
        _resultIndices.Clear();
        _lastRefreshState = null;
        if (IsOpen)
            Refresh();
        else
        {
            _needsRefresh = true;
            OnPropertyChanged(nameof(ResultSummary));
        }
    }

    partial void OnSearchTextChanged(string value)
    {
        if (_isRefreshing)
            return;
        if (!IsOpen)
        {
            _needsRefresh = true;
            return;
        }
        RefreshResults();
    }

    partial void OnSearchScopeChanged(CadEntitySearchScope value)
    {
        if (_isRefreshing)
            return;
        if (!IsOpen)
        {
            _lastRefreshState = null;
            _needsRefresh = true;
            return;
        }
        Refresh();
    }

    partial void OnSelectedLayerFilterChanged(EntitySearchLayerFilterOption? value)
    {
        if (_isRefreshing)
            return;
        if (!IsOpen)
        {
            _needsRefresh = true;
            return;
        }
        RefreshResults();
    }

    partial void OnSelectedTypeFilterChanged(EntitySearchTypeFilterOption? value)
    {
        if (_isRefreshing)
            return;
        if (!IsOpen)
        {
            _needsRefresh = true;
            return;
        }
        RefreshResults();
    }

    partial void OnSelectedResultChanged(EntitySearchResultItemViewModel? value)
    {
        if (_isRefreshing || value is null || _documentViewModel is null)
            return;

        var editor = _documentViewModel.CadEditor;
        if (editor.Document.TryGetEntity(value.EntityId, out var entity) &&
            entity is { IsErased: false } &&
            entity.OwnerBlockId.Equals(editor.ActiveOwnerBlockId))
        {
            _documentViewModel.SelectEntities([value.EntityId]);
        }
    }

    [RelayCommand]
    private void PanToResult()
    {
        if (SelectedResult is null || _documentViewModel is null)
            return;

        if (_documentViewModel.PanToEntity(SelectedResult.EntityId))
            _documentViewModel.SelectEntities([SelectedResult.EntityId]);
    }

    [RelayCommand(CanExecute = nameof(HasResults))]
    private void SelectAllResults()
    {
        if (_documentViewModel is null || Results.Count == 0)
            return;

        var editor = _documentViewModel.CadEditor;
        var ids = new List<EntityId>(Results.Count);
        foreach (var item in Results)
        {
            if (editor.Document.TryGetEntity(item.EntityId, out var entity) &&
                entity is { IsErased: false } &&
                entity.OwnerBlockId.Equals(editor.ActiveOwnerBlockId))
            {
                ids.Add(item.EntityId);
            }
        }
        if (ids.Count > 0)
            _documentViewModel.SelectEntities(ids);
    }

    [RelayCommand]
    private void Refresh()
    {
        _needsRefresh = false;
        var refreshState = GetRefreshState();
        var scopedEntities = GetScopedEntities().ToArray();
        var entityCountsByLayer = new Dictionary<LayerId, int>();
        var typeKeys = new HashSet<string>(StringComparer.Ordinal);
        foreach (var entity in scopedEntities)
        {
            entityCountsByLayer[entity.LayerId] = entityCountsByLayer.GetValueOrDefault(entity.LayerId) + 1;
            typeKeys.Add(GetEntityTypeKey(entity));
        }
        _isRefreshing = true;
        try
        {
            RefreshLayerFilters(scopedEntities.Length, entityCountsByLayer);
            RefreshTypeFilters(typeKeys);
        }
        finally
        {
            _isRefreshing = false;
        }

        RefreshResults(scopedEntities);
        _lastRefreshState = refreshState;
    }

    private void ClearResults()
    {
        _needsRefresh = false;
        _isRefreshing = true;
        try
        {
            LayerFilters.ReplaceRange([new EntitySearchLayerFilterOption(null, GetResourceText("EntitySearchAllLayers", "All layers"), 0)]);
            SelectedLayerFilter = LayerFilters[0];
            TypeFilters.ReplaceRange([new EntitySearchTypeFilterOption(null, GetResourceText("EntitySearchAllTypes", "All types"))]);
            SelectedTypeFilter = TypeFilters[0];
            Results.Clear();
            _resultIndices.Clear();
            SelectedResult = null;
        }
        finally
        {
            _isRefreshing = false;
        }

        OnPropertyChanged(nameof(HasResults));
        OnPropertyChanged(nameof(ResultSummary));
        SelectAllResultsCommand.NotifyCanExecuteChanged();
    }

    private void OnToolboxPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName != nameof(IsOpen) || !IsOpen)
            return;

        if (_needsRefresh || _lastRefreshState != GetRefreshState())
            RefreshIfChanged();
    }

    private void OnInteractionStateChanged(CadDocumentInteractionStateChangedMessage message)
    {
        if (!ReferenceEquals(message.DocumentViewModel, _documentViewModel))
            return;

        if (!IsOpen)
        {
            _needsRefresh = true;
            return;
        }

        RefreshIfChanged();
    }

    private void RefreshIfChanged()
    {
        if (_isRefreshing)
            return;
        if (!_needsRefresh && _lastRefreshState == GetRefreshState())
            return;
        if (!TryRefreshChangedResults())
            Refresh();
        else
            _needsRefresh = false;
    }

    private bool TryRefreshChangedResults()
    {
        var state = GetRefreshState();
        if (_lastRefreshState is not { } previous || state.Editor is not { } editor ||
            !ReferenceEquals(previous.Editor, editor) || previous.Owner != state.Owner ||
            unchecked(previous.Version + 1) != state.Version)
            return false;

        var changes = editor.LastDocumentChanges;
        const CadEntityChangeKind membershipOrOrder = CadEntityChangeKind.Created |
            CadEntityChangeKind.Deleted | CadEntityChangeKind.Layer |
            CadEntityChangeKind.DrawOrder | CadEntityChangeKind.Visibility;
        if (changes.AffectsDocumentStructure
            || changes.TableChanges != CadDocumentTableChangeKind.None
            || changes.AffectsLayouts
            || changes.AffectsLayoutStructure
            ||
            changes.EntityChanges.Any(change => (change.Kind & membershipOrOrder) != 0))
            return false;

        foreach (var change in changes.EntityChanges)
        {
            if (!editor.Document.TryGetEntity(change.EntityId, out var entity) || entity is null ||
                (change.Kind.HasFlag(CadEntityChangeKind.Metadata) && !string.IsNullOrWhiteSpace(SearchText)) ||
                (editor.Document.TryGetBlock(entity.OwnerBlockId, out var owner) && owner is { IsSystem: false }))
                return false;
        }

        _isRefreshing = true;
        try
        {
            var selectedId = SelectedResult?.EntityId;
            var replacements = new Dictionary<int, EntitySearchResultItemViewModel>();
            foreach (var change in changes.EntityChanges)
            {
                if (!_resultIndices.TryGetValue(change.EntityId, out var index))
                    continue;
                var item = CreateResultItem(editor.Document, editor.Document.GetEntity(change.EntityId));
                if (item == Results[index])
                    continue;
                replacements[index] = item;
            }
            Results.ReplaceItems(replacements);
            if (selectedId is { } id && _resultIndices.TryGetValue(id, out var selectedIndex))
                SelectedResult = Results[selectedIndex];
            _lastRefreshState = state;
            return true;
        }
        finally { _isRefreshing = false; }
    }

    private (CadEditor? Editor, long Version, BlockId? Owner) GetRefreshState()
    {
        var editor = _documentViewModel?.CadEditor;
        return (editor, editor?.DocumentChangeVersion ?? 0,
            SearchScope == CadEntitySearchScope.CurrentSpace ? editor?.ActiveOwnerBlockId : null);
    }

    private void RefreshLayerFilters(int totalCount, Dictionary<LayerId, int> entityCountsByLayer)
    {
        var selectedLayerId = SelectedLayerFilter?.LayerId;
        var filters = new List<EntitySearchLayerFilterOption>();
        var allLayers = new EntitySearchLayerFilterOption(
            null,
            GetResourceText("EntitySearchAllLayers", "All layers"),
            totalCount);
        filters.Add(allLayers);

        if (_documentViewModel is not null)
        {
            var document = _documentViewModel.CadEditor.Document;
            foreach (var layer in document.Layers.Values
                         .OrderBy(x => document.DocumentSettings.LayerDrawingPriority.GetPriority(x.Id))
                         .ThenBy(x => x.Id.Value))
            {
                filters.Add(new EntitySearchLayerFilterOption(
                    layer.Id,
                    layer.Name,
                    entityCountsByLayer.GetValueOrDefault(layer.Id)));
            }
        }

        LayerFilters.ReplaceRange(filters);
        SelectedLayerFilter = selectedLayerId is { } layerId
            ? LayerFilters.FirstOrDefault(x => x.LayerId.Equals(layerId)) ?? allLayers
            : allLayers;
    }

    private void RefreshTypeFilters(HashSet<string> typeKeys)
    {
        var selectedTypeKey = SelectedTypeFilter?.TypeKey;
        var filters = new List<EntitySearchTypeFilterOption>();
        var allTypes = new EntitySearchTypeFilterOption(
            null,
            GetResourceText("EntitySearchAllTypes", "All types"));
        filters.Add(allTypes);

        foreach (var typeKey in typeKeys.OrderBy(x => x, StringComparer.Ordinal))
        {
            filters.Add(new EntitySearchTypeFilterOption(typeKey, GetLocalizedEntityTypeName(typeKey)));
        }

        TypeFilters.ReplaceRange(filters);
        SelectedTypeFilter = selectedTypeKey is { } selectedKey
            ? TypeFilters.FirstOrDefault(x => string.Equals(x.TypeKey, selectedKey, StringComparison.Ordinal)) ?? allTypes
            : allTypes;
    }

    private void RefreshResults()
        => RefreshResults(GetScopedEntities());

    private void RefreshResults(IEnumerable<CadEntity> scopedEntities)
    {
        var selectedEntityId = SelectedResult?.EntityId;
        var results = new List<EntitySearchResultItemViewModel>();

        if (_documentViewModel is not null)
        {
            var document = _documentViewModel.CadEditor.Document;
            var query = SearchText?.Trim();
            var layerId = SelectedLayerFilter?.LayerId;
            var typeKey = SelectedTypeFilter?.TypeKey;

            foreach (var entity in scopedEntities
                         .Where(x => layerId is null || x.LayerId.Equals(layerId.Value))
                         .Where(x => typeKey is null || string.Equals(GetEntityTypeKey(x), typeKey, StringComparison.Ordinal))
                         .Where(x => MatchesSearch(document, x, query))
                         .OrderBy(x => document.DocumentSettings.LayerDrawingPriority.GetPriority(x.LayerId))
                         .ThenBy(x => x.ZIndex)
                         .ThenBy(x => x.Id.Value))
            {
                var item = CreateResultItem(document, entity);
                results.Add(_resultIndices.TryGetValue(entity.Id, out var index) && Results[index] == item
                    ? Results[index] : item);
            }
        }

        var wasRefreshing = _isRefreshing;
        _isRefreshing = true;
        try
        {
            Results.ReplaceRange(results);
            _resultIndices.Clear();
            for (var index = 0; index < Results.Count; index++)
                _resultIndices.Add(Results[index].EntityId, index);
            SelectedResult = selectedEntityId is { } entityId
                ? Results.FirstOrDefault(x => x.EntityId.Equals(entityId))
                : null;
        }
        finally
        {
            _isRefreshing = wasRefreshing;
        }

        OnPropertyChanged(nameof(HasResults));
        OnPropertyChanged(nameof(ResultSummary));
        SelectAllResultsCommand.NotifyCanExecuteChanged();
    }

    private IEnumerable<CadEntity> GetScopedEntities()
    {
        if (_documentViewModel is null)
            return [];

        var editor = _documentViewModel.CadEditor;
        var document = editor.Document;
        var entities = document.Entities.Values.Where(entity => !entity.IsErased);
        if (SearchScope == CadEntitySearchScope.CurrentSpace)
        {
            return entities.Where(entity => entity.OwnerBlockId.Equals(editor.ActiveOwnerBlockId));
        }

        var paperSpaceBlockIds = document.Layouts.Values
            .Select(layout => layout.PaperSpaceBlockId)
            .ToHashSet();
        return entities.Where(entity =>
            entity.OwnerBlockId.Equals(BlockId.ModelSpace) ||
            paperSpaceBlockIds.Contains(entity.OwnerBlockId));
    }

    private static string GetResourceText(string key, string fallback)
        => Direct2dCad.Lang.CadUiText.GetOrDefault(key, fallback);

    private static bool MatchesSearch(CadDocument document, CadEntity entity, string? query)
    {
        if (string.IsNullOrWhiteSpace(query))
            return true;

        var layerName = document.TryGetLayer(entity.LayerId, out var layer) && layer is not null
            ? layer.Name
            : string.Empty;
        var typeKey = GetEntityTypeKey(entity);
        var typeDisplay = GetLocalizedEntityTypeName(typeKey);
        var id = entity.Id.Value.ToString();

        if (Contains(entity.Name, query) ||
            Contains(layerName, query) ||
            Contains(typeKey, query) ||
            Contains(typeDisplay, query) ||
            Contains(id, query))
        {
            return true;
        }

        return entity switch
        {
            CadText text => Contains(text.Text, query),
            CadShapeText shapeText => Contains(shapeText.Text, query),
            CadDimension dim => Contains(dim.Definition.TextOverride, query),
            CadBlockReference blockRef => document.TryGetBlock(blockRef.DefinitionBlockId, out var block) && block is not null && Contains(block.Name, query),
            _ => false
        };
    }

    private static bool Contains(string? value, string query)
    {
        return !string.IsNullOrEmpty(value) &&
               value.Contains(query, StringComparison.OrdinalIgnoreCase);
    }

    private static EntitySearchResultItemViewModel CreateResultItem(CadDocument document, CadEntity entity)
    {
        var layerName = document.TryGetLayer(entity.LayerId, out var layer) && layer is not null
            ? layer.Name
            : entity.LayerId.Value.ToString();
        var typeDisplay = GetLocalizedEntityTypeName(GetEntityTypeKey(entity));
        var name = string.IsNullOrWhiteSpace(entity.Name)
            ? $"({typeDisplay})"
            : entity.Name.Trim();

        return new EntitySearchResultItemViewModel(
            entity.Id,
            name,
            typeDisplay,
            layerName,
            entity.ZIndex,
            entity.Bounds,
            entity.IsVisible,
            entity.IsLocked);
    }

    private static readonly IReadOnlyDictionary<Type, string> EntityTypeKeysByType =
        CadSelectionEntityTypeCatalog.All.ToDictionary(
            descriptor => descriptor.EntityType,
            descriptor => descriptor.EntityType == typeof(CadCompositePath)
                ? "Composite Path"
                : descriptor.EntityType == typeof(CadOleObject)
                    ? "OLE Object"
                    : descriptor.ResourceKey);

    private static readonly IReadOnlyDictionary<string, CadSelectionEntityTypeDescriptor> EntityTypeDescriptorsByKey =
        BuildEntityTypeDescriptorsByKey();

    private static Dictionary<string, CadSelectionEntityTypeDescriptor> BuildEntityTypeDescriptorsByKey()
    {
        var map = new Dictionary<string, CadSelectionEntityTypeDescriptor>(StringComparer.Ordinal);
        foreach (var descriptor in CadSelectionEntityTypeCatalog.All)
        {
            map[descriptor.ResourceKey] = descriptor;
            map[descriptor.FallbackName] = descriptor;
        }
        return map;
    }

    private static string GetEntityTypeKey(CadEntity entity) =>
        EntityTypeKeysByType.GetValueOrDefault(entity.GetType()) ?? entity.GetType().Name;

    private static string GetLocalizedEntityTypeName(string typeKey) =>
        EntityTypeDescriptorsByKey.TryGetValue(typeKey, out var descriptor)
            ? GetResourceText(descriptor.ResourceKey, descriptor.FallbackName)
            : typeKey;
}

public sealed record EntitySearchLayerFilterOption(
    LayerId? LayerId,
    string Name,
    int EntityCount)
{
    public string DisplayText => LayerId is null
        ? Name
        : $"{Name} ({EntityCount})";
}

public sealed record EntitySearchTypeFilterOption(
    string? TypeKey,
    string DisplayText);

public enum CadEntitySearchScope
{
    CurrentSpace,
    EntireDocument
}

public sealed record EntitySearchResultItemViewModel(
    EntityId EntityId,
    string Name,
    string EntityType,
    string LayerName,
    int ZIndex,
    CadRectD Bounds,
    bool IsVisible,
    bool IsLocked)
{
    public string EntityIdText => EntityId.Value.ToString();

    public string BoundsText => Bounds.IsEmpty
        ? Direct2dCad.Lang.CadUiText.GetOrDefault(Direct2dCad.Lang.LangKeys.Empty, "Empty")
        : $"{Bounds.MinX:0.###}, {Bounds.MinY:0.###} - {Bounds.MaxX:0.###}, {Bounds.MaxY:0.###}";

    public string StatusText
    {
        get
        {
            var visibility = IsVisible
                ? Direct2dCad.Lang.CadUiText.GetOrDefault(Direct2dCad.Lang.LangKeys.Visible, "Visible")
                : Direct2dCad.Lang.CadUiText.GetOrDefault(Direct2dCad.Lang.LangKeys.Hidden, "Hidden");
            if (!IsLocked)
                return visibility;
            var locked = Direct2dCad.Lang.CadUiText.GetOrDefault(Direct2dCad.Lang.LangKeys.Locked, "Locked");
            return $"{visibility}, {locked}";
        }
    }

    public string ToolTipText => string.Format(
        Direct2dCad.Lang.CadUiText.GetOrDefault(Direct2dCad.Lang.LangKeys.EntitySearchTooltipFormat, "Id: {0}, Layer: {1}, Z: {2}, Bounds: {3}"),
        EntityIdText,
        LayerName,
        ZIndex,
        BoundsText);
}
