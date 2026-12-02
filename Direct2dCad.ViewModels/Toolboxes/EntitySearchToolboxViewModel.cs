using System.ComponentModel;
using System.Globalization;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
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
    // Up to this many entity changes (or an eighth of the entities in scope) are applied row by row; a larger change
    // costs about as much as rebuilding the list.
    private const int IncrementalChangeLimit = 1024;
    // At most this many row changes are applied one notification each, so the list keeps its scroll position.
    private const int FineGrainedRowChangeLimit = 4;

    private readonly IDisposable _interactionStateChangedSubscription;
    private CadDocumentViewModel? _documentViewModel;
    private bool _isRefreshing;
    private bool _needsRefresh;
    // The row listed for each entity. A row carries its sort key, so its index is found by binary search.
    private readonly Dictionary<EntityId, EntitySearchResultItemViewModel> _resultRows = [];
    private (CadEditor? Editor, long Version, BlockId? Owner)? _lastRefreshState;
    // The query and filters Results were computed for: a longer query or a narrower filter only drops rows.
    private SearchFilter? _resultFilter;
    // Entities in scope per layer and per type, behind the counts of the layer filter and the type filter list, and
    // the layer each entity is counted under, so a change moves one count instead of counting the drawing again.
    private readonly Dictionary<LayerId, int> _layerCounts = [];
    private readonly Dictionary<string, int> _typeCounts = new(StringComparer.Ordinal);
    private readonly Dictionary<EntityId, LayerId> _countedLayers = [];
    private int _scopedCount;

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
        // Type names in the rows and in the query matches are localized.
        _resultRows.Clear();
        _resultFilter = null;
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

    /// <summary>Rebuilds the filter lists and the results from the document, reading every row again.</summary>
    [RelayCommand]
    private void Refresh()
    {
        _needsRefresh = false;
        var refreshState = GetRefreshState();
        var scopedEntities = new List<CadEntity>();
        CountScopedEntities(scopedEntities);
        _isRefreshing = true;
        try
        {
            RefreshLayerFilters();
            RefreshTypeFilters();
        }
        finally
        {
            _isRefreshing = false;
        }

        RebuildResults(scopedEntities, rowsAreCurrent: false);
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
            _resultRows.Clear();
            SelectedResult = null;
        }
        finally
        {
            _isRefreshing = false;
        }

        _resultFilter = null;
        _layerCounts.Clear();
        _typeCounts.Clear();
        _countedLayers.Clear();
        _scopedCount = 0;
        NotifyResultsChanged();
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
        {
            Refresh();
            return;
        }
        _needsRefresh = false;
        // A query or filter typed while the panel was closed still has to be applied.
        if (_resultFilter != CurrentFilter())
            RefreshResults();
    }

    /// <summary>
    /// Applies the last document change to the listed rows and the filter counts. Every changed entity is matched
    /// again, so an edit that makes it match the query (or stop matching) adds or removes its row.
    /// </summary>
    /// <returns>False when the change has to be handled by a full <see cref="Refresh"/>.</returns>
    private bool TryRefreshChangedResults()
    {
        var state = GetRefreshState();
        if (_lastRefreshState is not { } previous || state.Editor is not { } editor ||
            !ReferenceEquals(previous.Editor, editor) || previous.Owner != state.Owner ||
            unchecked(previous.Version + 1) != state.Version || _resultFilter is not { } filter)
            return false;

        var changes = editor.LastDocumentChanges;
        const CadDocumentTableChangeKind renamedOrReordered =
            CadDocumentTableChangeKind.LayerMetadata | CadDocumentTableChangeKind.LayerOrder;
        // Layer names and draw priorities are in every row and its sort key; block names match references.
        // A layout's own settings (paper, a viewport's view) and layer appearance or access never change a row.
        if (changes.AffectsDocumentStructure || changes.AffectsLayoutStructure ||
            (changes.TableChanges & renamedOrReordered) != 0 ||
            (changes.TableChanges & CadDocumentTableChangeKind.BlockMetadata) != 0 && filter.Query.Length > 0 ||
            changes.EntityChanges.Count > Math.Max(IncrementalChangeLimit, _scopedCount / 8))
            return false;

        var document = editor.Document;
        var changed = new List<(EntityId Id, CadEntity? Entity)>(changes.EntityChanges.Count);
        var seen = new HashSet<EntityId>();
        foreach (var change in changes.EntityChanges)
        {
            if (!seen.Add(change.EntityId))
                continue;
            document.TryGetEntity(change.EntityId, out var entity);
            // Block definition content also moves and resizes the references that show it.
            if (entity is not null && document.TryGetBlock(entity.OwnerBlockId, out var owner) && owner is { IsSystem: false })
                return false;
            changed.Add((change.EntityId, entity));
        }

        var scope = CreateScope();
        var matcher = new SearchMatcher(document, filter);
        var recount = false;
        var countsChanged = false;
        var removed = new List<EntitySearchResultItemViewModel>();
        var added = new List<EntitySearchResultItemViewModel>();
        var replaced = new List<(EntitySearchResultItemViewModel Old, EntitySearchResultItemViewModel New)>();
        foreach (var (id, entity) in changed)
        {
            _resultRows.TryGetValue(id, out var existing);
            if (entity is null)
            {
                // Its type is gone with it; count everything again.
                recount = true;
                if (existing is not null)
                    removed.Add(existing);
                continue;
            }
            var inScope = scope.Contains(entity);
            countsChanged |= UpdateCounts(entity, inScope);
            if (!inScope || !matcher.Matches(entity))
            {
                if (existing is not null)
                    removed.Add(existing);
                continue;
            }

            var row = matcher.CreateRow(entity);
            if (existing is null)
                added.Add(row);
            else if (row == existing)
                continue;
            else if (row.LayerId == existing.LayerId && row.ZIndex == existing.ZIndex)
                replaced.Add((existing, row));
            else
            {
                removed.Add(existing);
                added.Add(row);
            }
        }

        ApplyRowChanges(matcher, removed, added, replaced);
        if (recount)
            CountScopedEntities(null);
        if (recount || countsChanged)
        {
            _isRefreshing = true;
            try
            {
                if (!LayerFiltersMatchCounts())
                    RefreshLayerFilters();
                if (!TypeFiltersMatchCounts())
                    RefreshTypeFilters();
            }
            finally
            {
                _isRefreshing = false;
            }
        }
        _lastRefreshState = state;
        return true;
    }

    private void ApplyRowChanges(
        SearchMatcher matcher,
        List<EntitySearchResultItemViewModel> removed,
        List<EntitySearchResultItemViewModel> added,
        List<(EntitySearchResultItemViewModel Old, EntitySearchResultItemViewModel New)> replaced)
    {
        var changeCount = removed.Count + added.Count + replaced.Count;
        if (changeCount == 0)
            return;

        var selectedId = SelectedResult?.EntityId;
        var wasRefreshing = _isRefreshing;
        _isRefreshing = true;
        try
        {
            // Rows are found by their sort key; if one is not where its key says (the list was built from other
            // priorities), the merge below still applies every change by entity id.
            if (changeCount <= FineGrainedRowChangeLimit &&
                removed.TrueForAll(row => IndexOfRow(matcher, row) >= 0) &&
                replaced.TrueForAll(change => IndexOfRow(matcher, change.Old) >= 0))
            {
                foreach (var row in removed)
                {
                    Results.RemoveAt(IndexOfRow(matcher, row));
                    _resultRows.Remove(row.EntityId);
                }
                foreach (var (oldRow, newRow) in replaced)
                {
                    Results[IndexOfRow(matcher, oldRow)] = newRow;
                    _resultRows[newRow.EntityId] = newRow;
                }
                foreach (var row in added)
                {
                    Results.Insert(InsertionIndex(matcher, row), row);
                    _resultRows[row.EntityId] = row;
                }
            }
            else
            {
                MergeRowChanges(matcher, removed, added, replaced);
            }
            SelectedResult = selectedId is { } id ? _resultRows.GetValueOrDefault(id) : null;
        }
        finally
        {
            _isRefreshing = wasRefreshing;
        }
        NotifyResultsChanged();
    }

    /// <summary>Applies many row changes in one pass and one reset notification.</summary>
    private void MergeRowChanges(
        SearchMatcher matcher,
        List<EntitySearchResultItemViewModel> removed,
        List<EntitySearchResultItemViewModel> added,
        List<(EntitySearchResultItemViewModel Old, EntitySearchResultItemViewModel New)> replaced)
    {
        var removedIds = new HashSet<EntityId>();
        foreach (var row in removed)
            removedIds.Add(row.EntityId);
        var replacements = new Dictionary<EntityId, EntitySearchResultItemViewModel>();
        foreach (var (_, newRow) in replaced)
            replacements[newRow.EntityId] = newRow;
        added.Sort(matcher.Compare);

        var merged = new List<EntitySearchResultItemViewModel>(Results.Count - removed.Count + added.Count);
        var next = 0;
        foreach (var row in Results)
        {
            if (removedIds.Contains(row.EntityId))
                continue;
            var current = replacements.GetValueOrDefault(row.EntityId, row);
            while (next < added.Count && matcher.Compare(added[next], current) < 0)
                merged.Add(added[next++]);
            merged.Add(current);
        }
        while (next < added.Count)
            merged.Add(added[next++]);

        Results.ReplaceRange(merged);
        foreach (var id in removedIds)
            _resultRows.Remove(id);
        foreach (var row in replacements.Values)
            _resultRows[row.EntityId] = row;
        foreach (var row in added)
            _resultRows[row.EntityId] = row;
    }

    /// <summary>The index of a listed row, or -1.</summary>
    private int IndexOfRow(SearchMatcher matcher, EntitySearchResultItemViewModel row)
    {
        var index = InsertionIndex(matcher, row);
        return index < Results.Count && Results[index].EntityId == row.EntityId ? index : -1;
    }

    /// <summary>The first index whose row does not sort before <paramref name="row"/>.</summary>
    private int InsertionIndex(SearchMatcher matcher, EntitySearchResultItemViewModel row)
    {
        var low = 0;
        var high = Results.Count;
        while (low < high)
        {
            var middle = low + (high - low) / 2;
            if (matcher.Compare(Results[middle], row) < 0)
                low = middle + 1;
            else
                high = middle;
        }
        return low;
    }

    private (CadEditor? Editor, long Version, BlockId? Owner) GetRefreshState()
    {
        var editor = _documentViewModel?.CadEditor;
        return (editor, editor?.DocumentChangeVersion ?? 0,
            SearchScope == CadEntitySearchScope.CurrentSpace ? editor?.ActiveOwnerBlockId : null);
    }

    private SearchFilter CurrentFilter() =>
        new(SearchText?.Trim() ?? string.Empty, SelectedLayerFilter?.LayerId, SelectedTypeFilter?.TypeKey);

    private void RefreshLayerFilters()
    {
        var selectedLayerId = SelectedLayerFilter?.LayerId;
        var filters = new List<EntitySearchLayerFilterOption>();
        var allLayers = new EntitySearchLayerFilterOption(
            null,
            GetResourceText("EntitySearchAllLayers", "All layers"),
            _scopedCount);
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
                    _layerCounts.GetValueOrDefault(layer.Id)));
            }
        }

        LayerFilters.ReplaceRange(filters);
        SelectedLayerFilter = selectedLayerId is { } layerId
            ? LayerFilters.FirstOrDefault(x => x.LayerId.Equals(layerId)) ?? allLayers
            : allLayers;
    }

    private bool LayerFiltersMatchCounts()
    {
        var listedWithEntities = 0;
        foreach (var option in LayerFilters)
        {
            var count = option.LayerId is { } layerId ? _layerCounts.GetValueOrDefault(layerId) : _scopedCount;
            if (option.EntityCount != count)
                return false;
            if (option.LayerId is not null && count > 0)
                listedWithEntities++;
        }
        return listedWithEntities == _layerCounts.Count;
    }

    private void RefreshTypeFilters()
    {
        var selectedTypeKey = SelectedTypeFilter?.TypeKey;
        var filters = new List<EntitySearchTypeFilterOption>();
        var allTypes = new EntitySearchTypeFilterOption(
            null,
            GetResourceText("EntitySearchAllTypes", "All types"));
        filters.Add(allTypes);

        foreach (var typeKey in _typeCounts.Keys.OrderBy(x => x, StringComparer.Ordinal))
        {
            filters.Add(new EntitySearchTypeFilterOption(typeKey, GetLocalizedEntityTypeName(typeKey)));
        }

        TypeFilters.ReplaceRange(filters);
        SelectedTypeFilter = selectedTypeKey is { } selectedKey
            ? TypeFilters.FirstOrDefault(x => string.Equals(x.TypeKey, selectedKey, StringComparison.Ordinal)) ?? allTypes
            : allTypes;
    }

    private bool TypeFiltersMatchCounts()
    {
        var listed = 0;
        foreach (var option in TypeFilters)
        {
            if (option.TypeKey is null)
                continue;
            if (!_typeCounts.ContainsKey(option.TypeKey))
                return false;
            listed++;
        }
        return listed == _typeCounts.Count;
    }

    private void RefreshResults()
    {
        var filter = CurrentFilter();
        if (_documentViewModel is null)
        {
            ApplyResults([], filter);
            return;
        }

        // Rows are current while the document has not changed since they were built or updated.
        var rowsAreCurrent = _lastRefreshState is { } state && state == GetRefreshState();
        if (rowsAreCurrent && _resultFilter is { } previous)
        {
            if (previous == filter)
                return;
            if (previous.IsNarrowedBy(filter))
            {
                NarrowResults(filter);
                return;
            }
        }
        RebuildResults(null, rowsAreCurrent);
    }

    /// <summary>Keeps the listed rows that still match: a longer query or a narrower filter cannot add any.</summary>
    private void NarrowResults(SearchFilter filter)
    {
        var document = _documentViewModel!.CadEditor.Document;
        var matcher = new SearchMatcher(document, filter);
        var kept = new List<EntitySearchResultItemViewModel>();
        foreach (var row in Results)
        {
            if (document.TryGetEntity(row.EntityId, out var entity) && entity is not null && matcher.Matches(entity))
                kept.Add(row);
        }
        ApplyResults(kept, filter);
    }

    /// <summary>Matches and sorts every entity in scope, or <paramref name="scopedEntities"/> when given.</summary>
    /// <param name="rowsAreCurrent">Listed rows show the current document and are reused without reading the entity.</param>
    private void RebuildResults(List<CadEntity>? scopedEntities, bool rowsAreCurrent)
    {
        var filter = CurrentFilter();
        if (_documentViewModel is null)
        {
            ApplyResults([], filter);
            return;
        }

        var document = _documentViewModel.CadEditor.Document;
        var matcher = new SearchMatcher(document, filter);
        var matches = new List<SortEntry>(filter.Query.Length == 0 ? scopedEntities?.Count ?? _scopedCount : 0);
        if (scopedEntities is not null)
        {
            foreach (var entity in scopedEntities)
                AddMatch(entity);
        }
        else
        {
            var scope = CreateScope();
            foreach (var entity in document.Entities.Values)
            {
                if (scope.Contains(entity))
                    AddMatch(entity);
            }
        }
        // A key per entry instead of a comparison that looks the layer priority up each time.
        CollectionsMarshal.AsSpan(matches).Sort();

        var rows = new List<EntitySearchResultItemViewModel>(matches.Count);
        foreach (var match in matches)
        {
            var entity = match.Entity;
            if (_resultRows.TryGetValue(entity.Id, out var existing))
            {
                if (rowsAreCurrent)
                {
                    rows.Add(existing);
                    continue;
                }
                var row = matcher.CreateRow(entity);
                rows.Add(row == existing ? existing : row);
                continue;
            }
            rows.Add(matcher.CreateRow(entity));
        }
        ApplyResults(rows, filter);

        void AddMatch(CadEntity entity)
        {
            if (matcher.Matches(entity))
                matches.Add(new SortEntry(SortEntry.Key(matcher.Priority(entity.LayerId), entity.ZIndex), entity.Id.Value, entity));
        }
    }

    private void ApplyResults(List<EntitySearchResultItemViewModel> rows, SearchFilter filter)
    {
        _resultFilter = filter;
        if (rows.Count == Results.Count && RowsAreSame(rows))
            return;

        var selectedEntityId = SelectedResult?.EntityId;
        var wasRefreshing = _isRefreshing;
        _isRefreshing = true;
        try
        {
            Results.ReplaceRange(rows);
            _resultRows.Clear();
            _resultRows.EnsureCapacity(rows.Count);
            foreach (var row in rows)
                _resultRows.Add(row.EntityId, row);
            SelectedResult = selectedEntityId is { } entityId ? _resultRows.GetValueOrDefault(entityId) : null;
        }
        finally
        {
            _isRefreshing = wasRefreshing;
        }

        NotifyResultsChanged();
    }

    private bool RowsAreSame(List<EntitySearchResultItemViewModel> rows)
    {
        for (var index = 0; index < rows.Count; index++)
        {
            if (!ReferenceEquals(rows[index], Results[index]))
                return false;
        }
        return true;
    }

    private void NotifyResultsChanged()
    {
        OnPropertyChanged(nameof(HasResults));
        OnPropertyChanged(nameof(ResultSummary));
        SelectAllResultsCommand.NotifyCanExecuteChanged();
    }

    /// <summary>Counts the entities in scope per layer and type, collecting them into <paramref name="destination"/>.</summary>
    private void CountScopedEntities(List<CadEntity>? destination)
    {
        _layerCounts.Clear();
        _typeCounts.Clear();
        _countedLayers.Clear();
        _scopedCount = 0;
        if (_documentViewModel is null)
            return;

        var scope = CreateScope();
        var countsByType = new Dictionary<Type, int>();
        foreach (var entity in _documentViewModel.CadEditor.Document.Entities.Values)
        {
            if (!scope.Contains(entity))
                continue;
            destination?.Add(entity);
            _scopedCount++;
            _countedLayers[entity.Id] = entity.LayerId;
            CollectionsMarshal.GetValueRefOrAddDefault(_layerCounts, entity.LayerId, out _)++;
            CollectionsMarshal.GetValueRefOrAddDefault(countsByType, entity.GetType(), out _)++;
        }
        foreach (var (type, count) in countsByType)
            CollectionsMarshal.GetValueRefOrAddDefault(_typeCounts, GetEntityTypeKey(type), out _) += count;
    }

    /// <summary>Moves a changed entity's contribution to the counts from the layer it was counted under.</summary>
    /// <returns>Whether a count changed.</returns>
    private bool UpdateCounts(CadEntity entity, bool inScope)
    {
        var wasCounted = _countedLayers.TryGetValue(entity.Id, out var countedLayer);
        if (wasCounted == inScope && (!inScope || countedLayer == entity.LayerId))
            return false;

        var typeKey = GetEntityTypeKey(entity.GetType());
        if (wasCounted)
        {
            _scopedCount--;
            Decrement(_layerCounts, countedLayer);
            Decrement(_typeCounts, typeKey);
            _countedLayers.Remove(entity.Id);
        }
        if (inScope)
        {
            _scopedCount++;
            CollectionsMarshal.GetValueRefOrAddDefault(_layerCounts, entity.LayerId, out _)++;
            CollectionsMarshal.GetValueRefOrAddDefault(_typeCounts, typeKey, out _)++;
            _countedLayers[entity.Id] = entity.LayerId;
        }
        return true;

        static void Decrement<TKey>(Dictionary<TKey, int> counts, TKey key) where TKey : notnull
        {
            ref var count = ref CollectionsMarshal.GetValueRefOrNullRef(counts, key);
            if (Unsafe.IsNullRef(ref count))
                return;
            if (--count <= 0)
                counts.Remove(key);
        }
    }

    private EntityScope CreateScope()
    {
        if (_documentViewModel is null)
            return new EntityScope(BlockId.ModelSpace, null);
        var editor = _documentViewModel.CadEditor;
        if (SearchScope == CadEntitySearchScope.CurrentSpace)
            return new EntityScope(editor.ActiveOwnerBlockId, null);
        return new EntityScope(null, editor.Document.Layouts.Values
            .Select(layout => layout.PaperSpaceBlockId)
            .ToHashSet());
    }

    private static string GetResourceText(string key, string fallback)
        => Direct2dCad.Lang.CadUiText.GetOrDefault(key, fallback);

    private static bool Contains(string? value, string query)
    {
        return !string.IsNullOrEmpty(value) &&
               value.Contains(query, StringComparison.OrdinalIgnoreCase);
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

    private static string GetEntityTypeKey(Type entityType) =>
        EntityTypeKeysByType.GetValueOrDefault(entityType) ?? entityType.Name;

    private static string GetLocalizedEntityTypeName(string typeKey) =>
        EntityTypeDescriptorsByKey.TryGetValue(typeKey, out var descriptor)
            ? GetResourceText(descriptor.ResourceKey, descriptor.FallbackName)
            : typeKey;

    /// <summary>The trimmed query and the layer and type filters the results are computed for.</summary>
    private sealed record SearchFilter(string Query, LayerId? LayerId, string? TypeKey)
    {
        /// <summary>
        /// Whether every entity matching <paramref name="next"/> also matches this filter. A query that contains this
        /// one (ignoring case, character by character) can only match fields that contain this one too.
        /// </summary>
        public bool IsNarrowedBy(SearchFilter next) =>
            (LayerId is null || LayerId == next.LayerId) &&
            (TypeKey is null || string.Equals(TypeKey, next.TypeKey, StringComparison.Ordinal)) &&
            next.Query.Contains(Query, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>The live entities of the current space, or of model space and every paper space.</summary>
    private readonly struct EntityScope(BlockId? owner, HashSet<BlockId>? paperSpaces)
    {
        public bool Contains(CadEntity entity) =>
            !entity.IsErased &&
            (owner is { } ownerBlockId
                ? entity.OwnerBlockId.Equals(ownerBlockId)
                : entity.OwnerBlockId.Equals(BlockId.ModelSpace) || paperSpaces!.Contains(entity.OwnerBlockId));
    }

    /// <summary>Sorts rows like the drawing: layer priority, then z-order, then id.</summary>
    private readonly record struct SortEntry(long Order, long Id, CadEntity Entity) : IComparable<SortEntry>
    {
        // The priority keeps its sign in the high half; the z-order is shifted to sort as an unsigned low half.
        public static long Key(int priority, int zIndex) => ((long)priority << 32) | (uint)(zIndex ^ int.MinValue);

        public int CompareTo(SortEntry other)
        {
            var order = Order.CompareTo(other.Order);
            return order != 0 ? order : Id.CompareTo(other.Id);
        }
    }

    /// <summary>
    /// Matches entities against one filter and builds their rows. What depends only on a layer, a type or a block
    /// definition (names, localized type names, draw priority, whether they contain the query) is resolved once.
    /// </summary>
    private sealed class SearchMatcher(CadDocument document, SearchFilter filter)
    {
        private readonly LayerId? _layerFilter = filter.LayerId;
        private readonly string? _typeFilter = filter.TypeKey;
        private readonly string _query = filter.Query;
        // An id is a decimal number: a query with anything but digits never matches it, so no id text is formatted.
        private readonly bool _queryCanMatchId = filter.Query.Length is > 0 and <= 20 && filter.Query.All(char.IsAsciiDigit);
        private readonly Dictionary<LayerId, LayerInfo> _layers = [];
        private readonly Dictionary<Type, TypeInfo> _types = [];
        private Dictionary<BlockId, bool>? _blockNameMatches;

        public bool Matches(CadEntity entity)
        {
            if (_layerFilter is { } layerId && !entity.LayerId.Equals(layerId))
                return false;
            var type = Type(entity.GetType());
            if (_typeFilter is { } typeKey && !string.Equals(type.Key, typeKey, StringComparison.Ordinal))
                return false;
            if (_query.Length == 0)
                return true;
            if (type.MatchesQuery || Layer(entity.LayerId).MatchesQuery || Contains(entity.Name, _query) ||
                _queryCanMatchId && IdContainsQuery(entity.Id.Value))
                return true;
            return entity switch
            {
                CadText text => Contains(text.Text, _query),
                CadShapeText shapeText => Contains(shapeText.Text, _query),
                CadDimension dimension => Contains(dimension.Definition.TextOverride, _query),
                CadBlockReference reference => BlockNameMatches(reference.DefinitionBlockId),
                _ => false
            };
        }

        public EntitySearchResultItemViewModel CreateRow(CadEntity entity)
        {
            var type = Type(entity.GetType());
            var name = string.IsNullOrWhiteSpace(entity.Name) ? type.UnnamedName : entity.Name.Trim();
            return new EntitySearchResultItemViewModel(
                entity.Id,
                name,
                type.Display,
                Layer(entity.LayerId).RowName,
                entity.ZIndex,
                entity.Bounds,
                entity.IsVisible,
                entity.IsLocked,
                entity.LayerId);
        }

        public int Priority(LayerId layerId) => Layer(layerId).Priority;

        public int Compare(EntitySearchResultItemViewModel left, EntitySearchResultItemViewModel right)
        {
            var order = Priority(left.LayerId).CompareTo(Priority(right.LayerId));
            if (order != 0)
                return order;
            order = left.ZIndex.CompareTo(right.ZIndex);
            return order != 0 ? order : left.EntityId.Value.CompareTo(right.EntityId.Value);
        }

        private bool IdContainsQuery(long id)
        {
            Span<char> text = stackalloc char[20];
            return id.TryFormat(text, out var written, provider: CultureInfo.InvariantCulture) &&
                   text[..written].Contains(_query.AsSpan(), StringComparison.Ordinal);
        }

        private bool BlockNameMatches(BlockId blockId)
        {
            _blockNameMatches ??= [];
            ref var matches = ref CollectionsMarshal.GetValueRefOrAddDefault(_blockNameMatches, blockId, out var known);
            if (!known)
                matches = document.TryGetBlock(blockId, out var block) && block is not null && Contains(block.Name, _query);
            return matches;
        }

        private LayerInfo Layer(LayerId layerId)
        {
            ref var info = ref CollectionsMarshal.GetValueRefOrAddDefault(_layers, layerId, out var known);
            if (!known)
            {
                var exists = document.TryGetLayer(layerId, out var layer) && layer is not null;
                info = new LayerInfo(
                    exists ? layer!.Name : layerId.Value.ToString(),
                    document.DocumentSettings.LayerDrawingPriority.GetPriority(layerId),
                    _query.Length > 0 && exists && Contains(layer!.Name, _query));
            }
            return info;
        }

        private TypeInfo Type(Type entityType)
        {
            ref var info = ref CollectionsMarshal.GetValueRefOrAddDefault(_types, entityType, out var known);
            if (!known)
            {
                var key = GetEntityTypeKey(entityType);
                var display = GetLocalizedEntityTypeName(key);
                info = new TypeInfo(
                    key,
                    display,
                    $"({display})",
                    _query.Length > 0 && (Contains(key, _query) || Contains(display, _query)));
            }
            return info;
        }

        private readonly record struct LayerInfo(string RowName, int Priority, bool MatchesQuery);

        private readonly record struct TypeInfo(string Key, string Display, string UnnamedName, bool MatchesQuery);
    }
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

/// <param name="LayerId">The entity's layer, which with the z-order and id orders the results.</param>
public sealed record EntitySearchResultItemViewModel(
    EntityId EntityId,
    string Name,
    string EntityType,
    string LayerName,
    int ZIndex,
    CadRectD Bounds,
    bool IsVisible,
    bool IsLocked,
    LayerId LayerId)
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
