using CommunityToolkit.Mvvm.ComponentModel;
using Direct2dCad.Db;
using Direct2dCad.Db.Cad;
using Direct2dCad.Db.Data.Entities;
using Direct2dCad.Db.Data.Styles;
using Direct2dCad.Lang;
using Direct2dCad.ViewModels.Localization;
using Direct2dCad.ViewModels.Services.Interactions;

namespace Direct2dCad.ViewModels.Toolboxes.EntityProperty;

public partial class MultiEntityPropertyViewModel : ObservableObject, IStrokeStylePropertySectionViewModel
{
    private readonly CadDocumentViewModel _documentViewModel;
    private readonly EntityId[] _entityIds;
    private readonly HashSet<EntityId> _entityIdSet;
    private readonly List<CadEntity> _entities = [];
    private EntityId[]? _matchedIds;
    private bool _isRefreshing;

    public MultiEntityPropertyViewModel(
        CadDocumentViewModel documentViewModel,
        IEnumerable<EntityId> entityIds)
    {
        _documentViewModel = documentViewModel ?? throw new ArgumentNullException(nameof(documentViewModel));
        ArgumentNullException.ThrowIfNull(entityIds);
        var idSet = new HashSet<EntityId>();
        var uniqueIds = new List<EntityId>();
        foreach (var id in entityIds)
        {
            if (idSet.Add(id))
                uniqueIds.Add(id);
        }
        if (uniqueIds.Count < 2)
            throw new ArgumentException("Multi-entity properties require at least two entities.", nameof(entityIds));

        _entityIds = uniqueIds.ToArray();
        _entityIdSet = idSet;
        _matchedIds = entityIds as EntityId[];

        RefreshFromEntities();
        CadUiText.Track(this, static model => model.OnLanguageChanged());
    }

    public int SelectedCount => _entityIds.Length;
    public string SelectionCountText => $"{GetLocalizedText("SelectedEntities", "Selected entities")}: {SelectedCount}";

    [ObservableProperty]
    public partial bool IsEditable { get; private set; } = true;

    [ObservableProperty]
    public partial bool IsSameType { get; private set; }

    [ObservableProperty]
    public partial string EntityTypeName { get; private set; } = string.Empty;

    [ObservableProperty]
    public partial IReadOnlyList<EntityLayerOption> LayerOptions { get; private set; } = [];

    [ObservableProperty]
    public partial EntityLayerOption? SelectedLayerOption { get; set; }

    [ObservableProperty]
    public partial bool HasMixedLayer { get; private set; }

    [ObservableProperty]
    public partial int? ZIndex { get; set; }

    [ObservableProperty]
    public partial bool HasMixedZIndex { get; private set; }

    [ObservableProperty]
    public partial bool? IsVisible { get; set; }

    [ObservableProperty]
    public partial bool HasMixedVisibility { get; private set; }

    /// <summary>True when all are locked, false when none is, null when some are.</summary>
    [ObservableProperty]
    public partial bool? IsLocked { get; set; }

    [ObservableProperty]
    public partial bool HasMixedLock { get; private set; }

    /// <summary>False in a read-only drawing, or when an unlocked entity is on a locked or frozen layer.</summary>
    [ObservableProperty]
    public partial bool CanChangeLock { get; private set; }

    [ObservableProperty]
    public partial bool SupportsStrokeAppearance { get; private set; }

    [ObservableProperty]
    public partial bool SupportsStrokeStyle { get; private set; }

    [ObservableProperty]
    public partial bool SupportsStartEndCaps { get; private set; }

    [ObservableProperty]
    public partial bool SupportsLineJoin { get; private set; }

    [ObservableProperty]
    public partial bool? UseByLayerColor { get; set; }

    [ObservableProperty]
    public partial IReadOnlyList<EntityColorSourceOption> ColorSourceOptions { get; private set; } = [];

    [ObservableProperty]
    public partial EntityColorSourceOption? SelectedColorSourceOption { get; set; }

    [ObservableProperty]
    public partial bool HasMixedColorSource { get; private set; }

    [ObservableProperty]
    public partial CadColor StrokeColor { get; set; } = CadColor.White;

    [ObservableProperty]
    public partial bool HasMixedStrokeColor { get; private set; }

    [ObservableProperty]
    public partial bool? UseByLayerLineWeight { get; set; }

    [ObservableProperty]
    public partial double? LineWeight { get; set; }

    [ObservableProperty]
    public partial bool SupportsOpacity { get; private set; }

    [ObservableProperty]
    public partial double? Opacity { get; set; }

    [ObservableProperty]
    public partial bool SupportsFill { get; private set; }

    [ObservableProperty]
    public partial IReadOnlyList<FillStyleOption> FillStyleOptions { get; private set; } = [];

    [ObservableProperty]
    public partial FillStyleOption? SelectedFillStyleOption { get; set; }

    [ObservableProperty]
    public partial bool HasMixedFillStyle { get; private set; }

    [ObservableProperty]
    public partial CadColor FillColor { get; set; } = FillStyleCatalog.DefaultFillColor;

    [ObservableProperty]
    public partial bool HasMixedFillColor { get; private set; }

    public IReadOnlyList<StrokeCapOption> StrokeCapOptions { get; private set; } = CreateStrokeCapOptions();

    public IReadOnlyList<StrokeDashStyleOption> StrokeDashStyleOptions { get; private set; } = CreateStrokeDashStyleOptions();

    public IReadOnlyList<StrokeLineJoinOption> StrokeLineJoinOptions { get; private set; } = CreateStrokeLineJoinOptions();

    private static StrokeCapOption[] CreateStrokeCapOptions() =>
        Enum.GetValues<CadStrokeCap>().Select(value => new StrokeCapOption(value, CadOptionText.Get(value))).ToArray();

    private static StrokeDashStyleOption[] CreateStrokeDashStyleOptions() =>
        Enum.GetValues<CadStrokeDashStyle>().Select(value => new StrokeDashStyleOption(value, CadOptionText.Get(value))).ToArray();

    private static StrokeLineJoinOption[] CreateStrokeLineJoinOptions() =>
        Enum.GetValues<CadStrokeLineJoin>().Select(value => new StrokeLineJoinOption(value, CadOptionText.Get(value))).ToArray();

    private void OnLanguageChanged()
    {
        _isRefreshing = true;
        try
        {
            StrokeCapOptions = CreateStrokeCapOptions();
            StrokeDashStyleOptions = CreateStrokeDashStyleOptions();
            StrokeLineJoinOptions = CreateStrokeLineJoinOptions();
            OnPropertyChanged(nameof(StrokeCapOptions));
            OnPropertyChanged(nameof(StrokeDashStyleOptions));
            OnPropertyChanged(nameof(StrokeLineJoinOptions));
        }
        finally
        {
            _isRefreshing = false;
        }
        RefreshFromEntities();
        OnPropertyChanged(nameof(SelectionCountText));
    }

    [ObservableProperty]
    public partial StrokeCapOption? SelectedStartCapOption { get; set; }

    [ObservableProperty]
    public partial StrokeCapOption? SelectedEndCapOption { get; set; }

    [ObservableProperty]
    public partial StrokeCapOption? SelectedDashCapOption { get; set; }

    [ObservableProperty]
    public partial StrokeDashStyleOption? SelectedDashStyleOption { get; set; }

    [ObservableProperty]
    public partial StrokeLineJoinOption? SelectedLineJoinOption { get; set; }

    public bool ColorControlsEnabled =>
        SupportsStrokeAppearance &&
        SelectedColorSourceOption?.Value == CadColorSource.Explicit;
    public bool LineWeightControlsEnabled => SupportsStrokeAppearance && UseByLayerLineWeight == false;
    public bool FillColorControlsEnabled =>
        SupportsFill && FillStyleCatalog.SupportsFillColor(SelectedFillStyleOption);

    // The properties toolbox passes the same array again while the selection is unchanged; comparing a million ids on
    // every refresh cost more than the refresh itself. Callers never change an array after passing it.
    public bool Matches(IEnumerable<EntityId> entityIds)
    {
        if (ReferenceEquals(entityIds, _matchedIds))
            return true;
        if (!_entityIdSet.SetEquals(entityIds))
            return false;
        _matchedIds = entityIds as EntityId[];
        return true;
    }

    public void RefreshFromEntities(CadEntityChangeKind? changes = null)
    {
        if (changes is { } editedKinds && TryRefreshEditedEntities(editedKinds))
            return;

        var entities = ResolveEntities();
        if (entities.Count < 2)
            return;

        _isRefreshing = true;
        try
        {
            if (changes is { } kinds && TryRefreshPropertyGroups(entities, kinds))
                return;

            var document = _documentViewModel.CadEditor.Document;
            var first = entities[0];
            var firstType = first.GetType();
            var firstLayerId = first.LayerId;
            var firstZIndex = first.ZIndex;
            var firstVisible = first.IsVisible;

            var isEditable = CadEntityAccessPolicy.IsEditable(document, first);
            var isSameType = true;
            var sameLayer = true;
            var sameZIndex = true;
            var sameVisibility = true;
            var firstLocked = first.IsLocked;
            var sameLock = true;
            var canChangeLock = CadDocumentViewModel.CanChangeEntityLock(document, first);
            var supportsStrokeAppearance = CadEntityCapabilities.SupportsGraphicStyle(first);
            var supportsStrokeStyle = CadEntityCapabilities.SupportsStrokeStyle(first);
            var supportsStartEndCaps = supportsStrokeStyle && CadEntityCapabilities.SupportsStartEndCaps(first);
            var supportsLineJoin = supportsStrokeStyle && CadEntityCapabilities.SupportsLineJoin(first);
            var supportsOpacity = CadEntityCapabilities.SupportsOpacity(first);
            var firstOpacity = supportsOpacity ? ResolveOpacity(first) : 0;
            var sameOpacity = supportsOpacity;
            var supportsFill = CadEntityCapabilities.SupportsFill(first);

            var supportsByBlock = false;
            var anyByBlock = false;
            var firstColorSource = first.ColorSource;
            var sameColorSource = true;
            var firstStrokeColor = default(CadColor);
            var sameStrokeColor = true;
            var firstUseLayerLineWeight = first.UseLayerLineWeight;
            var sameUseLayerLineWeight = true;
            var firstLineWeight = 0d;
            var sameLineWeight = true;
            if (supportsStrokeAppearance)
            {
                supportsByBlock = document.TryGetBlock(first.OwnerBlockId, out var firstOwnerBlock) &&
                                  firstOwnerBlock is { IsSystem: false };
                anyByBlock = firstColorSource == CadColorSource.ByBlock;
                firstStrokeColor = ResolveStrokeColor(first);
                firstLineWeight = ResolveLineWeight(first).Value;
            }

            var firstStrokeStyle = first.StrokeStyle;
            var sameStartCap = supportsStrokeStyle;
            var sameEndCap = supportsStrokeStyle;
            var sameDashCap = supportsStrokeStyle;
            var sameDashStyle = supportsStrokeStyle;
            var sameLineJoin = supportsStrokeStyle;

            for (var i = 1; i < entities.Count; i++)
            {
                var entity = entities[i];
                if (isEditable && !CadEntityAccessPolicy.IsEditable(document, entity))
                    isEditable = false;
                if (isSameType && entity.GetType() != firstType)
                    isSameType = false;
                if (sameLayer && !entity.LayerId.Equals(firstLayerId))
                    sameLayer = false;
                if (sameZIndex && entity.ZIndex != firstZIndex)
                    sameZIndex = false;
                if (sameVisibility && entity.IsVisible != firstVisible)
                    sameVisibility = false;
                if (sameLock && entity.IsLocked != firstLocked)
                    sameLock = false;
                if (canChangeLock && !CadDocumentViewModel.CanChangeEntityLock(document, entity))
                    canChangeLock = false;

                if (supportsStrokeAppearance)
                {
                    if (!CadEntityCapabilities.SupportsGraphicStyle(entity))
                    {
                        supportsStrokeAppearance = false;
                    }
                    else
                    {
                        if (supportsByBlock &&
                            (!document.TryGetBlock(entity.OwnerBlockId, out var ownerBlock) || ownerBlock is not { IsSystem: false }))
                            supportsByBlock = false;
                        if (!anyByBlock && entity.ColorSource == CadColorSource.ByBlock)
                            anyByBlock = true;
                        if (sameColorSource && entity.ColorSource != firstColorSource)
                            sameColorSource = false;
                        if (sameStrokeColor && ResolveStrokeColor(entity) != firstStrokeColor)
                            sameStrokeColor = false;
                        if (sameUseLayerLineWeight && entity.UseLayerLineWeight != firstUseLayerLineWeight)
                            sameUseLayerLineWeight = false;
                        if (sameLineWeight && !ResolveLineWeight(entity).Value.Equals(firstLineWeight))
                            sameLineWeight = false;
                    }
                }

                if (supportsStrokeStyle)
                {
                    if (!CadEntityCapabilities.SupportsStrokeStyle(entity))
                    {
                        supportsStrokeStyle = false;
                        supportsStartEndCaps = false;
                        supportsLineJoin = false;
                    }
                    else
                    {
                        if (supportsStartEndCaps && !CadEntityCapabilities.SupportsStartEndCaps(entity))
                            supportsStartEndCaps = false;
                        if (supportsLineJoin && !CadEntityCapabilities.SupportsLineJoin(entity))
                            supportsLineJoin = false;
                        var style = entity.StrokeStyle;
                        if (sameStartCap && style.StartCap != firstStrokeStyle.StartCap)
                            sameStartCap = false;
                        if (sameEndCap && style.EndCap != firstStrokeStyle.EndCap)
                            sameEndCap = false;
                        if (sameDashCap && style.DashCap != firstStrokeStyle.DashCap)
                            sameDashCap = false;
                        if (sameDashStyle && style.DashStyle != firstStrokeStyle.DashStyle)
                            sameDashStyle = false;
                        if (sameLineJoin && style.LineJoin != firstStrokeStyle.LineJoin)
                            sameLineJoin = false;
                    }
                }

                if (supportsOpacity)
                {
                    if (!CadEntityCapabilities.SupportsOpacity(entity))
                        supportsOpacity = false;
                    else if (sameOpacity && !ResolveOpacity(entity).Equals(firstOpacity))
                        sameOpacity = false;
                }

                if (supportsFill && !CadEntityCapabilities.SupportsFill(entity))
                    supportsFill = false;

                if (!isEditable && !isSameType && !sameLayer && !sameZIndex && !sameVisibility && !sameLock && !canChangeLock &&
                    !supportsStrokeAppearance && !supportsStrokeStyle && !supportsOpacity && !supportsFill)
                    break;
            }

            IsEditable = isEditable;
            IsLocked = sameLock ? firstLocked : null;
            HasMixedLock = !sameLock;
            CanChangeLock = canChangeLock;
            IsSameType = isSameType;
            EntityTypeName = isSameType
                ? GetEntityTypeDisplayName(firstType)
                : GetLocalizedText("MultipleEntityTypes", "Multiple entity types");

            ApplyLayerOptions(document, sameLayer ? firstLayerId : null);
            ZIndex = sameZIndex ? firstZIndex : null;
            HasMixedZIndex = !sameZIndex;
            IsVisible = sameVisibility ? firstVisible : null;
            HasMixedVisibility = !sameVisibility;

            SupportsStrokeAppearance = supportsStrokeAppearance;
            SupportsStrokeStyle = supportsStrokeStyle;
            SupportsStartEndCaps = supportsStartEndCaps;
            SupportsLineJoin = supportsLineJoin;
            if (supportsStrokeAppearance)
            {
                ApplyColorSourceProperties(supportsByBlock || anyByBlock, sameColorSource ? firstColorSource : null);
                StrokeColor = firstStrokeColor;
                HasMixedStrokeColor = !sameStrokeColor;
                UseByLayerLineWeight = sameUseLayerLineWeight ? firstUseLayerLineWeight : null;
                LineWeight = sameLineWeight ? firstLineWeight : null;
            }
            else
            {
                UseByLayerColor = null;
                ColorSourceOptions = [];
                SelectedColorSourceOption = null;
                HasMixedColorSource = false;
                HasMixedStrokeColor = false;
                UseByLayerLineWeight = null;
                LineWeight = null;
            }

            SupportsOpacity = supportsOpacity;
            Opacity = supportsOpacity && sameOpacity ? firstOpacity : null;

            ApplyFillProperties(entities, supportsFill);
            ApplyStrokeStyleProperties(
                supportsStrokeStyle,
                sameStartCap ? firstStrokeStyle.StartCap : null,
                sameEndCap ? firstStrokeStyle.EndCap : null,
                sameDashCap ? firstStrokeStyle.DashCap : null,
                sameDashStyle ? firstStrokeStyle.DashStyle : null,
                sameLineJoin ? firstStrokeStyle.LineJoin : null);
            RememberRead(FollowedGroups);
        }
        finally
        {
            _isRefreshing = false;
        }

        OnPropertyChanged(nameof(SelectionCountText));
        OnPropertyChanged(nameof(ColorControlsEnabled));
        OnPropertyChanged(nameof(LineWeightControlsEnabled));
        OnPropertyChanged(nameof(FillColorControlsEnabled));
    }

    // The groups of shown values that edits of a few entities are followed for without reading the whole selection.
    private const CadEntityChangeKind FollowedGroups =
        CadEntityChangeKind.Appearance | CadEntityChangeKind.Fill | CadEntityChangeKind.Opacity |
        CadEntityChangeKind.DrawOrder | CadEntityChangeKind.Visibility;

    private static readonly CadEntityChangeKind[] FollowedGroupList =
    [
        CadEntityChangeKind.Appearance, CadEntityChangeKind.Fill, CadEntityChangeKind.Opacity,
        CadEntityChangeKind.DrawOrder, CadEntityChangeKind.Visibility
    ];

    // A mixed group is followed while at most this many entities differ from the first one.
    private const int MaxFollowedOutliers = 4096;

    // Per group, as of its last full read: the first entity's values, and the entities that may differ from them (those
    // that did then, and those edited since). Every other selected entity has the first entity's values, so a value is
    // shared exactly when those few have it too. A group without values is not followed until its next full read.
    private readonly Dictionary<CadEntityChangeKind, HashSet<EntityId>> _editedSinceRead = [];
    private int? _readZIndex;
    private bool? _readVisible;
    private double? _readOpacity;
    private (FillStyleOption? Option, CadColor Color)? _readFill;
    private ReadAppearance? _readAppearance;

    private sealed record ReadAppearance(
        CadColorSource ColorSource,
        CadColor StrokeColor,
        bool UseLayerLineWeight,
        double LineWeight,
        CadStrokeStyle StrokeStyle);

    private void RememberRead(CadEntityChangeKind groups)
    {
        var first = FirstLiveEntity();
        foreach (var group in FollowedGroupList)
        {
            if ((groups & group) == 0)
                continue;
            _editedSinceRead.Remove(group);
            Forget(group);
            if (first is null)
                continue;
            Remember(group, first);
            if (IsShownShared(group))
            {
                _editedSinceRead[group] = [];
                continue;
            }
            // Mixed: find the few that differ from the first entity, or give up on following this group.
            HashSet<EntityId>? outliers = [];
            foreach (var id in _entityIds)
            {
                if (!_documentViewModel.CadEditor.Document.TryGetEntity(id, out var entity) || entity is not { IsErased: false } ||
                    !Differs(group, entity))
                {
                    continue;
                }
                if (!outliers.Add(id) || outliers.Count <= MaxFollowedOutliers)
                    continue;
                Forget(group);
                outliers = null;
                break;
            }
            if (outliers is not null)
                _editedSinceRead[group] = outliers;
        }
    }

    private void Remember(CadEntityChangeKind group, CadEntity first)
    {
        var document = _documentViewModel.CadEditor.Document;
        switch (group)
        {
            case CadEntityChangeKind.DrawOrder:
                _readZIndex = first.ZIndex;
                break;
            case CadEntityChangeKind.Visibility:
                _readVisible = first.IsVisible;
                break;
            case CadEntityChangeKind.Opacity:
                _readOpacity = ResolveOpacity(first);
                break;
            case CadEntityChangeKind.Fill:
                _readFill = (
                    FillStyleCatalog.FindFillStyleOption(document, FillStyleOptions, first.GetFillStyleId()),
                    FillStyleCatalog.ResolveFillColor(document, first.GetFillStyleId(), FillStyleCatalog.DefaultFillColor));
                break;
            case CadEntityChangeKind.Appearance:
                _readAppearance = new(
                    first.ColorSource, ResolveStrokeColor(first), first.UseLayerLineWeight, ResolveLineWeight(first).Value,
                    first.StrokeStyle);
                break;
        }
    }

    private void Forget(CadEntityChangeKind group)
    {
        switch (group)
        {
            case CadEntityChangeKind.DrawOrder: _readZIndex = null; break;
            case CadEntityChangeKind.Visibility: _readVisible = null; break;
            case CadEntityChangeKind.Opacity: _readOpacity = null; break;
            case CadEntityChangeKind.Fill: _readFill = null; break;
            case CadEntityChangeKind.Appearance: _readAppearance = null; break;
        }
    }

    // Whether the shown values of a group, as just read in full, are shared by every selected entity.
    private bool IsShownShared(CadEntityChangeKind group) => group switch
    {
        CadEntityChangeKind.DrawOrder => ZIndex is not null,
        CadEntityChangeKind.Visibility => IsVisible is not null,
        CadEntityChangeKind.Opacity => !SupportsOpacity || Opacity is not null,
        CadEntityChangeKind.Fill => !SupportsFill || SelectedFillStyleOption is not null && !HasMixedFillColor,
        CadEntityChangeKind.Appearance =>
            (!SupportsStrokeAppearance ||
             !HasMixedColorSource && !HasMixedStrokeColor && UseByLayerLineWeight is not null && LineWeight is not null) &&
            (!SupportsStrokeStyle ||
             SelectedStartCapOption is not null && SelectedEndCapOption is not null && SelectedDashCapOption is not null &&
             SelectedDashStyleOption is not null && SelectedLineJoinOption is not null),
        _ => false
    };

    // Whether an entity shows a value of the group other than the remembered first entity's.
    private bool Differs(CadEntityChangeKind group, CadEntity entity)
    {
        var document = _documentViewModel.CadEditor.Document;
        switch (group)
        {
            case CadEntityChangeKind.DrawOrder:
                return entity.ZIndex != _readZIndex;
            case CadEntityChangeKind.Visibility:
                return entity.IsVisible != _readVisible;
            case CadEntityChangeKind.Opacity:
                return SupportsOpacity && ResolveOpacity(entity) != _readOpacity;
            case CadEntityChangeKind.Fill:
                if (!SupportsFill || _readFill is not { } fill)
                    return false;
                var styleId = entity.GetFillStyleId();
                return !Equals(FillStyleCatalog.FindFillStyleOption(document, FillStyleOptions, styleId), fill.Option) ||
                       FillStyleCatalog.ResolveFillColor(document, styleId, FillStyleCatalog.DefaultFillColor) != fill.Color;
            case CadEntityChangeKind.Appearance:
                if (_readAppearance is not { } read)
                    return false;
                return SupportsStrokeAppearance &&
                       (entity.ColorSource != read.ColorSource || ResolveStrokeColor(entity) != read.StrokeColor ||
                        entity.UseLayerLineWeight != read.UseLayerLineWeight ||
                        ResolveLineWeight(entity).Value != read.LineWeight) ||
                       SupportsStrokeStyle && entity.StrokeStyle != read.StrokeStyle;
            default:
                return false;
        }
    }

    // After an edit of a few selected entities only the entities edited since the last full read are read (reading a
    // million selected entities after editing one took most of a refresh), and an edit the panel does not show
    // (geometry) changes nothing. A value that was mixed at the last full read, or edits of most of the selection, go
    // the slower way.
    private bool TryRefreshEditedEntities(CadEntityChangeKind kinds)
    {
        const CadEntityChangeKind notShown =
            CadEntityChangeKind.Geometry | CadEntityChangeKind.Rotation | CadEntityChangeKind.EmbeddedData;
        // A style added, renamed or removed can change the fill options themselves; those are rebuilt with the group.
        var stylesChanged = (_documentViewModel.CadEditor.LastDocumentChanges.TableChanges & CadDocumentTableChangeKind.Styles) != 0;
        if ((kinds & ~(notShown | FollowedGroups)) != 0 || (stylesChanged && (kinds & CadEntityChangeKind.Fill) != 0) ||
            EditedEntities() is not { } edited)
        {
            return false;
        }
        if (edited.Count == 0 || (kinds & FollowedGroups) == 0)
            return true;

        var document = _documentViewModel.CadEditor.Document;
        var followed = new List<(CadEntityChangeKind Group, List<CadEntity> Entities)>();
        foreach (var group in FollowedGroupList)
        {
            if ((kinds & group) == 0)
                continue;
            var ids = _editedSinceRead.TryGetValue(group, out var known) ? new HashSet<EntityId>(known) : [];
            foreach (var entity in edited)
                ids.Add(entity.Id);
            if (ids.Count * 2 >= _entityIds.Length || !CanFollow(group))
                return false;
            var entities = new List<CadEntity>(ids.Count);
            foreach (var id in ids)
            {
                if (!document.TryGetEntity(id, out var entity) || entity is not { IsErased: false })
                    return false;
                entities.Add(entity);
            }
            if (!HasOptionsFor(group, entities))
                return false;
            followed.Add((group, entities));
        }
        if (FirstLiveEntity() is not { } first)
            return false;

        _isRefreshing = true;
        try
        {
            foreach (var (group, entities) in followed)
            {
                _editedSinceRead[group] = entities.Select(entity => entity.Id).ToHashSet();
                Follow(group, entities, first);
            }
        }
        finally
        {
            _isRefreshing = false;
        }

        OnPropertyChanged(nameof(ColorControlsEnabled));
        OnPropertyChanged(nameof(LineWeightControlsEnabled));
        OnPropertyChanged(nameof(FillColorControlsEnabled));
        return true;
    }

    // A shown value can be followed when the last full read found it shared.
    private bool CanFollow(CadEntityChangeKind group) => group switch
    {
        CadEntityChangeKind.DrawOrder => _readZIndex is not null,
        CadEntityChangeKind.Visibility => _readVisible is not null,
        CadEntityChangeKind.Opacity => _readOpacity is not null,
        CadEntityChangeKind.Fill => _readFill is not null,
        CadEntityChangeKind.Appearance => _readAppearance is not null,
        _ => false
    };

    // An edited fill whose pattern has no option, or an edited By block colour without that option, needs new options.
    private bool HasOptionsFor(CadEntityChangeKind group, IReadOnlyList<CadEntity> entities)
    {
        if (group == CadEntityChangeKind.Fill && SupportsFill)
        {
            var document = _documentViewModel.CadEditor.Document;
            foreach (var entity in entities)
            {
                var options = new List<FillStyleOption>(FillStyleOptions);
                FillStyleCatalog.AddPatternOption(document, options, entity.GetFillStyleId());
                if (options.Count != FillStyleOptions.Count)
                    return false;
            }
        }
        return group != CadEntityChangeKind.Appearance || !SupportsStrokeAppearance ||
               ColorSourceOptions.Any(option => option.Value == CadColorSource.ByBlock) ||
               entities.All(entity => entity.ColorSource != CadColorSource.ByBlock);
    }

    // The entities outside the edited ones still have the read values, so the value is shared exactly when every
    // edited one has it too.
    private void Follow(CadEntityChangeKind group, IReadOnlyList<CadEntity> edited, CadEntity first)
    {
        var document = _documentViewModel.CadEditor.Document;
        switch (group)
        {
            case CadEntityChangeKind.DrawOrder:
                var sameZIndex = edited.All(entity => entity.ZIndex == _readZIndex);
                ZIndex = sameZIndex ? _readZIndex : null;
                HasMixedZIndex = !sameZIndex;
                break;
            case CadEntityChangeKind.Visibility:
                var sameVisibility = edited.All(entity => entity.IsVisible == _readVisible);
                IsVisible = sameVisibility ? _readVisible : null;
                HasMixedVisibility = !sameVisibility;
                break;
            case CadEntityChangeKind.Opacity when SupportsOpacity:
                Opacity = edited.All(entity => ResolveOpacity(entity) == _readOpacity) ? _readOpacity : null;
                break;
            case CadEntityChangeKind.Fill when SupportsFill:
                var (readOption, readColor) = _readFill!.Value;
                var sameStyle = edited.All(entity =>
                    Equals(FillStyleCatalog.FindFillStyleOption(document, FillStyleOptions, entity.GetFillStyleId()), readOption));
                var sameColor = edited.All(entity =>
                    FillStyleCatalog.ResolveFillColor(document, entity.GetFillStyleId(), FillStyleCatalog.DefaultFillColor) == readColor);
                SelectedFillStyleOption = sameStyle ? readOption : null;
                HasMixedFillStyle = !sameStyle;
                FillColor = FillStyleCatalog.ResolveFillColor(document, first.GetFillStyleId(), FillStyleCatalog.DefaultFillColor);
                HasMixedFillColor = !sameColor;
                break;
            case CadEntityChangeKind.Appearance:
                FollowAppearance(_readAppearance!, edited, first);
                break;
        }
    }

    private void FollowAppearance(ReadAppearance read, IReadOnlyList<CadEntity> edited, CadEntity first)
    {
        if (SupportsStrokeAppearance)
        {
            var sameSource = edited.All(entity => entity.ColorSource == read.ColorSource);
            ApplyColorSourceProperties(
                ColorSourceOptions.Any(option => option.Value == CadColorSource.ByBlock),
                sameSource ? read.ColorSource : null);
            StrokeColor = ResolveStrokeColor(first);
            HasMixedStrokeColor = !edited.All(entity => ResolveStrokeColor(entity) == read.StrokeColor);
            UseByLayerLineWeight = edited.All(entity => entity.UseLayerLineWeight == read.UseLayerLineWeight)
                ? read.UseLayerLineWeight
                : null;
            LineWeight = edited.All(entity => ResolveLineWeight(entity).Value == read.LineWeight) ? read.LineWeight : null;
        }

        if (!SupportsStrokeStyle)
            return;
        var style = read.StrokeStyle;
        ApplyStrokeStyleProperties(
            true,
            edited.All(entity => entity.StrokeStyle.StartCap == style.StartCap) ? style.StartCap : null,
            edited.All(entity => entity.StrokeStyle.EndCap == style.EndCap) ? style.EndCap : null,
            edited.All(entity => entity.StrokeStyle.DashCap == style.DashCap) ? style.DashCap : null,
            edited.All(entity => entity.StrokeStyle.DashStyle == style.DashStyle) ? style.DashStyle : null,
            edited.All(entity => entity.StrokeStyle.LineJoin == style.LineJoin) ? style.LineJoin : null);
    }

    // The selected entities the last document change edited, or null when it edited most of them (reading them all is
    // then as cheap) or one of them is gone.
    private List<CadEntity>? EditedEntities()
    {
        var editor = _documentViewModel.CadEditor;
        var edited = new List<CadEntity>();
        var seen = new HashSet<EntityId>();
        foreach (var change in editor.LastDocumentChanges.EntityChanges)
        {
            if (!_entityIdSet.Contains(change.EntityId) || !seen.Add(change.EntityId))
                continue;
            if (!editor.Document.TryGetEntity(change.EntityId, out var entity) || entity is not { IsErased: false } ||
                edited.Count * 2 >= _entityIds.Length)
            {
                return null;
            }
            edited.Add(entity);
        }
        return edited;
    }

    private CadEntity? FirstLiveEntity()
    {
        foreach (var id in _entityIds)
        {
            if (_documentViewModel.CadEditor.Document.TryGetEntity(id, out var entity) && entity is { IsErased: false })
                return entity;
        }
        return null;
    }

    private bool TryRefreshPropertyGroups(IReadOnlyList<CadEntity> entities,
        CadEntityChangeKind kinds)
    {
        // Geometry is not shown here, so a geometry edit leaves the panel as it is.
        const CadEntityChangeKind supported =
            CadEntityChangeKind.Appearance |
            CadEntityChangeKind.Fill |
            CadEntityChangeKind.Opacity |
            CadEntityChangeKind.DrawOrder |
            CadEntityChangeKind.Geometry |
            CadEntityChangeKind.Rotation |
            CadEntityChangeKind.EmbeddedData;
        if ((kinds & ~supported) != 0)
            return false;
        if ((kinds & CadEntityChangeKind.Appearance) != 0)
        {
            if (SupportsStrokeAppearance)
            {
                RefreshStrokeAppearanceProperties(entities);
            }
            RefreshStrokeStyleProperties(entities);
            OnPropertyChanged(nameof(ColorControlsEnabled));
            OnPropertyChanged(nameof(LineWeightControlsEnabled));
        }
        if ((kinds & CadEntityChangeKind.Fill) != 0)
        {
            RefreshFillProperties(entities);
            OnPropertyChanged(nameof(FillColorControlsEnabled));
        }
        if ((kinds & CadEntityChangeKind.Opacity) != 0)
            Opacity = SupportsOpacity ? GetCommonValue(entities, ResolveOpacity) : null;
        if ((kinds & CadEntityChangeKind.DrawOrder) != 0)
        {
            ZIndex = GetCommonValue(entities, entity => entity.ZIndex);
            HasMixedZIndex = ZIndex is null;
        }
        RememberRead(kinds & FollowedGroups);
        return true;
    }

    partial void OnSelectedLayerOptionChanged(EntityLayerOption? value)
    {
        if (_isRefreshing || value is null)
            return;

        var entities = ResolveEntities();
        if (entities.All(entity => entity.LayerId.Equals(value.LayerId)))
            return;

        _documentViewModel.CadEditor.ChangeEntitiesLayer(_entityIds, value.LayerId);
    }

    partial void OnZIndexChanged(int? value)
    {
        if (_isRefreshing || value is null)
            return;

        _documentViewModel.CadEditor.SetEntityZIndex(_entityIds, value.Value);
    }

    partial void OnIsVisibleChanged(bool? value)
    {
        if (_isRefreshing || value is null)
            return;

        _documentViewModel.CadEditor.SetEntityVisibility(_entityIds, value.Value);
    }

    // One command for the whole selection, so one undo step. A refused change shows the model's state again.
    partial void OnIsLockedChanged(bool? value)
    {
        if (_isRefreshing || value is not { } isLocked)
            return;

        var document = _documentViewModel.CadEditor.Document;
        var entities = ResolveEntities();
        var changed = new List<EntityId>(entities.Count);
        var refused = false;
        foreach (var entity in entities)
        {
            if (entity.IsLocked == isLocked)
                continue;
            if (!CadDocumentViewModel.CanChangeEntityLock(document, entity))
                refused = true;
            changed.Add(entity.Id);
        }

        if (document.IsReadOnly)
            _documentViewModel.ReportPropertyError(CadUiText.Get(LangKeys.CompatibilityReadOnly));
        else if (refused)
            _documentViewModel.ReportPropertyError(CadUiText.Get(LangKeys.LockOnLockedLayer));
        else if (changed.Count > 0)
        {
            try
            {
                _documentViewModel.CadEditor.SetEntityLocked(changed, isLocked);
                return;
            }
            catch (InvalidOperationException ex)
            {
                _documentViewModel.ReportPropertyError(ex.Message);
            }
        }
        RefreshFromEntities();
    }

    partial void OnUseByLayerColorChanged(bool? value)
    {
        OnPropertyChanged(nameof(ColorControlsEnabled));
        if (_isRefreshing || value is null || !SupportsStrokeAppearance)
            return;

        _documentViewModel.CadEditor.SetEntityUseLayerColor(_entityIds, value.Value);
    }

    partial void OnSelectedColorSourceOptionChanged(EntityColorSourceOption? value)
    {
        OnPropertyChanged(nameof(ColorControlsEnabled));
        if (_isRefreshing || value is null || !SupportsStrokeAppearance)
            return;

        var entities = ResolveEntities();
        if (entities.All(entity => entity.ColorSource == value.Value))
            return;

        _documentViewModel.CadEditor.SetEntityColorSource(_entityIds, value.Value);
    }

    partial void OnStrokeColorChanged(CadColor value)
    {
        if (_isRefreshing || !SupportsStrokeAppearance || UseByLayerColor != false)
            return;

        _documentViewModel.CadEditor.SetEntityColor(_entityIds, value);
    }

    partial void OnUseByLayerLineWeightChanged(bool? value)
    {
        OnPropertyChanged(nameof(LineWeightControlsEnabled));
        if (_isRefreshing || value is null || !SupportsStrokeAppearance)
            return;

        _documentViewModel.CadEditor.SetEntityLineWeight(
            _entityIds,
            value.Value
                ? CadLineWeight.ByLayer
                : new CadLineWeight(LineWeight is > 0 ? LineWeight.Value : CadLineWeight.Default.Value));
    }

    partial void OnLineWeightChanged(double? value)
    {
        if (_isRefreshing || !SupportsStrokeAppearance || UseByLayerLineWeight != false)
            return;

        // A weight must be positive and finite; show the current weights again instead.
        if (value is not > 0 || !double.IsFinite(value.Value))
        {
            RefreshFromEntities();
            return;
        }

        _documentViewModel.CadEditor.SetEntityLineWeight(_entityIds, new CadLineWeight(value.Value));
    }

    partial void OnOpacityChanged(double? value)
    {
        if (_isRefreshing || !SupportsOpacity || value is null)
            return;

        // The opacity command refuses NaN and infinity; show the current opacity again instead.
        if (!double.IsFinite(value.Value))
        {
            RefreshFromEntities();
            return;
        }

        _documentViewModel.CadEditor.SetEntityOpacity(_entityIds, Math.Clamp(value.Value, 0, 1));
    }

    partial void OnSelectedFillStyleOptionChanged(FillStyleOption? value)
    {
        OnPropertyChanged(nameof(FillColorControlsEnabled));
        if (_isRefreshing || !SupportsFill || value is null)
            return;

        FillStyleCatalog.ApplyFillStyle(_documentViewModel.CadEditor, _entityIds, value, FillColor, _documentViewModel.DrawingDefaults.StyleIds);
    }

    partial void OnFillColorChanged(CadColor value)
    {
        if (_isRefreshing || !FillColorControlsEnabled || SelectedFillStyleOption is null)
            return;

        FillStyleCatalog.ApplyFillStyle(
            _documentViewModel.CadEditor, _entityIds, SelectedFillStyleOption, value, _documentViewModel.DrawingDefaults.StyleIds);
    }

    partial void OnSelectedStartCapOptionChanged(StrokeCapOption? value) =>
        UpdateStrokeStyles(value is null ? null : value.Value, null, null, null, null);

    partial void OnSelectedEndCapOptionChanged(StrokeCapOption? value) =>
        UpdateStrokeStyles(null, value is null ? null : value.Value, null, null, null);

    partial void OnSelectedDashCapOptionChanged(StrokeCapOption? value) =>
        UpdateStrokeStyles(null, null, value is null ? null : value.Value, null, null);

    partial void OnSelectedDashStyleOptionChanged(StrokeDashStyleOption? value) =>
        UpdateStrokeStyles(null, null, null, value is null ? null : value.Value, null);

    partial void OnSelectedLineJoinOptionChanged(StrokeLineJoinOption? value) =>
        UpdateStrokeStyles(null, null, null, null, value is null ? null : value.Value);

    private IReadOnlyList<CadEntity> ResolveEntities()
    {
        _entities.Clear();
        foreach (var id in _entityIds)
        {
            if (_documentViewModel.CadEditor.Document.TryGetEntity(id, out var entity) &&
                entity is { IsErased: false })
                _entities.Add(entity);
        }
        return _entities;
    }

    private void ApplyLayerOptions(CadDocument document, LayerId? commonLayerId)
    {
        LayerOptions = document.Layers.Values
            .Where(layer => commonLayerId == layer.Id ||
                            CadEntityAccessPolicy.CanAddToLayer(document, layer.Id))
            .OrderBy(layer => document.DocumentSettings.LayerDrawingPriority.GetPriority(layer.Id))
            .ThenBy(layer => layer.Id.Value)
            .Select(layer => new EntityLayerOption(layer.Id, layer.Name, layer.Color))
            .ToArray();

        HasMixedLayer = commonLayerId is null;
        SelectedLayerOption = commonLayerId is { } layerId
            ? LayerOptions.FirstOrDefault(option => option.LayerId.Equals(layerId))
            : null;
    }

    private void RefreshFillProperties(IReadOnlyList<CadEntity> entities)
    {
        var supportsFill = true;
        for (var i = 0; i < entities.Count; i++)
        {
            if (!CadEntityCapabilities.SupportsFill(entities[i]))
            {
                supportsFill = false;
                break;
            }
        }
        ApplyFillProperties(entities, supportsFill);
    }

    private void ApplyFillProperties(IReadOnlyList<CadEntity> entities, bool supportsFill)
    {
        SupportsFill = supportsFill;
        if (!SupportsFill)
        {
            FillStyleOptions = [];
            SelectedFillStyleOption = null;
            HasMixedFillStyle = false;
            HasMixedFillColor = false;
            return;
        }

        var document = _documentViewModel.CadEditor.Document;
        var options = new List<FillStyleOption>(FillStyleCatalog.BuildFillStyleOptions(document));
        var styleCache = new Dictionary<StyleId, (FillStyleOption? Option, CadColor Color)>();
        (FillStyleOption? Option, CadColor Color) ResolveFill(StyleId? styleId)
        {
            if (styleId is { } id && styleCache.TryGetValue(id, out var cached))
                return cached;
            // A hatch pattern no built-in option stands for (from DXF, for example) gets its own option.
            FillStyleCatalog.AddPatternOption(document, options, styleId);
            var entry = (
                FillStyleCatalog.FindFillStyleOption(document, options, styleId),
                FillStyleCatalog.ResolveFillColor(document, styleId, FillStyleCatalog.DefaultFillColor));
            if (styleId is { } key)
                styleCache[key] = entry;
            return entry;
        }

        var firstStyleId = entities[0].GetFillStyleId();
        var (firstOption, firstColor) = ResolveFill(firstStyleId);
        var sameFillStyle = true;
        var sameFillColor = true;
        for (var i = 1; i < entities.Count; i++)
        {
            var styleId = entities[i].GetFillStyleId();
            if (Nullable.Equals(styleId, firstStyleId))
                continue;
            var (option, color) = ResolveFill(styleId);
            if (sameFillStyle && !Equals(firstOption, option))
                sameFillStyle = false;
            if (sameFillColor && color != firstColor)
                sameFillColor = false;
            if (!sameFillStyle && !sameFillColor)
                break;
        }

        // Options before the selection, so a combo box finds the selected option in its items.
        FillStyleOptions = options;
        SelectedFillStyleOption = sameFillStyle ? firstOption : null;
        HasMixedFillStyle = SelectedFillStyleOption is null;
        FillColor = firstColor;
        HasMixedFillColor = !sameFillColor;
    }

    private void RefreshStrokeAppearanceProperties(IReadOnlyList<CadEntity> entities)
    {
        var document = _documentViewModel.CadEditor.Document;
        var first = entities[0];
        var supportsByBlock = document.TryGetBlock(first.OwnerBlockId, out var firstOwnerBlock) &&
                              firstOwnerBlock is { IsSystem: false };
        var anyByBlock = first.ColorSource == CadColorSource.ByBlock;
        var firstSource = first.ColorSource;
        var sameSource = true;
        var firstStrokeColor = ResolveStrokeColor(first);
        var sameStrokeColor = true;
        var firstUseLayerLineWeight = first.UseLayerLineWeight;
        var sameUseLayerLineWeight = true;
        var firstLineWeight = ResolveLineWeight(first).Value;
        var sameLineWeight = true;

        for (var i = 1; i < entities.Count; i++)
        {
            var entity = entities[i];
            if (supportsByBlock &&
                (!document.TryGetBlock(entity.OwnerBlockId, out var ownerBlock) || ownerBlock is not { IsSystem: false }))
                supportsByBlock = false;
            if (!anyByBlock && entity.ColorSource == CadColorSource.ByBlock)
                anyByBlock = true;
            if (sameSource && entity.ColorSource != firstSource)
                sameSource = false;
            if (sameStrokeColor && ResolveStrokeColor(entity) != firstStrokeColor)
                sameStrokeColor = false;
            if (sameUseLayerLineWeight && entity.UseLayerLineWeight != firstUseLayerLineWeight)
                sameUseLayerLineWeight = false;
            if (sameLineWeight && !ResolveLineWeight(entity).Value.Equals(firstLineWeight))
                sameLineWeight = false;
            if (!supportsByBlock && anyByBlock && !sameSource && !sameStrokeColor && !sameUseLayerLineWeight && !sameLineWeight)
                break;
        }

        ApplyColorSourceProperties(supportsByBlock || anyByBlock, sameSource ? firstSource : null);
        StrokeColor = firstStrokeColor;
        HasMixedStrokeColor = !sameStrokeColor;
        UseByLayerLineWeight = sameUseLayerLineWeight ? firstUseLayerLineWeight : null;
        LineWeight = sameLineWeight ? firstLineWeight : null;
    }

    private void ApplyColorSourceProperties(bool includeByBlock, CadColorSource? commonSource)
    {
        var options = new List<EntityColorSourceOption>
        {
            new EntityColorSourceOption(
                CadColorSource.ByLayer,
                GetLocalizedText("ByLayer", "By layer")),
            new EntityColorSourceOption(
                CadColorSource.Explicit,
                GetLocalizedText("Explicit", "Explicit"))
        };
        if (includeByBlock)
        {
            options.Add(new EntityColorSourceOption(
                CadColorSource.ByBlock,
                GetLocalizedText("ByBlock", "By block")));
        }

        ColorSourceOptions = options;
        SelectedColorSourceOption = commonSource is { } source
            ? ColorSourceOptions.FirstOrDefault(option => option.Value == source)
            : null;
        HasMixedColorSource = commonSource is null;
        UseByLayerColor = commonSource is null
            ? null
            : commonSource == CadColorSource.ByLayer;
    }

    private void RefreshStrokeStyleProperties(IReadOnlyList<CadEntity> entities)
    {
        if (!SupportsStrokeStyle)
        {
            ApplyStrokeStyleProperties(false, null, null, null, null, null);
            return;
        }

        var first = entities[0].StrokeStyle;
        var sameStartCap = true;
        var sameEndCap = true;
        var sameDashCap = true;
        var sameDashStyle = true;
        var sameLineJoin = true;
        for (var i = 1; i < entities.Count; i++)
        {
            var style = entities[i].StrokeStyle;
            if (sameStartCap && style.StartCap != first.StartCap) sameStartCap = false;
            if (sameEndCap && style.EndCap != first.EndCap) sameEndCap = false;
            if (sameDashCap && style.DashCap != first.DashCap) sameDashCap = false;
            if (sameDashStyle && style.DashStyle != first.DashStyle) sameDashStyle = false;
            if (sameLineJoin && style.LineJoin != first.LineJoin) sameLineJoin = false;
            if (!sameStartCap && !sameEndCap && !sameDashCap && !sameDashStyle && !sameLineJoin)
                break;
        }

        ApplyStrokeStyleProperties(
            true,
            sameStartCap ? first.StartCap : null,
            sameEndCap ? first.EndCap : null,
            sameDashCap ? first.DashCap : null,
            sameDashStyle ? first.DashStyle : null,
            sameLineJoin ? first.LineJoin : null);
    }

    private void ApplyStrokeStyleProperties(
        bool supportsStrokeStyle,
        CadStrokeCap? startCap,
        CadStrokeCap? endCap,
        CadStrokeCap? dashCap,
        CadStrokeDashStyle? dashStyle,
        CadStrokeLineJoin? lineJoin)
    {
        if (!supportsStrokeStyle)
        {
            SelectedStartCapOption = null;
            SelectedEndCapOption = null;
            SelectedDashCapOption = null;
            SelectedDashStyleOption = null;
            SelectedLineJoinOption = null;
            return;
        }

        SelectedStartCapOption = startCap is { } sc ? StrokeCapOptions.FirstOrDefault(o => o.Value == sc) : null;
        SelectedEndCapOption = endCap is { } ec ? StrokeCapOptions.FirstOrDefault(o => o.Value == ec) : null;
        SelectedDashCapOption = dashCap is { } dc ? StrokeCapOptions.FirstOrDefault(o => o.Value == dc) : null;
        SelectedDashStyleOption = dashStyle is { } ds ? StrokeDashStyleOptions.FirstOrDefault(o => o.Value == ds) : null;
        SelectedLineJoinOption = lineJoin is { } lj ? StrokeLineJoinOptions.FirstOrDefault(o => o.Value == lj) : null;
    }

    private void UpdateStrokeStyles(
        CadStrokeCap? startCap,
        CadStrokeCap? endCap,
        CadStrokeCap? dashCap,
        CadStrokeDashStyle? dashStyle,
        CadStrokeLineJoin? lineJoin)
    {
        if (_isRefreshing || !SupportsStrokeStyle ||
            startCap is null && endCap is null && dashCap is null && dashStyle is null && lineJoin is null)
        {
            return;
        }

        _documentViewModel.CadEditor.UpdateEntityStrokeStyles(
            _entityIds,
            startCap,
            endCap,
            dashCap,
            dashStyle,
            lineJoin);
    }

    private CadColor ResolveStrokeColor(CadEntity entity)
    {
        var document = _documentViewModel.CadEditor.Document;
        var layer = document.GetLayer(entity.LayerId);
        if (entity.ColorSource != CadColorSource.Explicit)
            return ResolveGraphicStyle(document, layer.DefaultGraphicStyleId)?.StrokeColor ?? layer.Color;

        return ResolveGraphicStyle(document, entity.GetGraphicStyleId())?.StrokeColor ??
               ResolveGraphicStyle(document, layer.DefaultGraphicStyleId)?.StrokeColor ??
               layer.Color;
    }

    private CadLineWeight ResolveLineWeight(CadEntity entity)
    {
        if (entity.LineWeight is { IsByLayer: false } lineWeight && lineWeight.Value > 0)
            return lineWeight;

        var document = _documentViewModel.CadEditor.Document;
        var layer = document.GetLayer(entity.LayerId);
        var style = ResolveGraphicStyle(document, entity.GetGraphicStyleId() ?? layer.DefaultGraphicStyleId);
        return style?.LineWeight is { IsByLayer: false } styleWeight && styleWeight.Value > 0
            ? styleWeight
            : CadLineWeight.Default;
    }

    private static CadGraphicStyle? ResolveGraphicStyle(CadDocument document, StyleId? styleId) =>
        styleId is { } id && document.TryGetStyle(id, out var style) && style is CadGraphicStyle graphic
            ? graphic
            : null;

    private static double ResolveOpacity(CadEntity entity) => entity switch
    {
        CadImage image => image.Opacity,
        CadOleObject oleObject => oleObject.Opacity,
        _ => 1
    };

    private static T? GetCommonValue<T>(IReadOnlyList<CadEntity> entities, Func<CadEntity, T> selector)
        where T : struct, IEquatable<T>
    {
        var first = selector(entities[0]);
        for (var i = 1; i < entities.Count; i++)
        {
            if (!selector(entities[i]).Equals(first))
                return null;
        }
        return first;
    }

    private static string GetEntityTypeDisplayName(Type entityType)
    {
        var descriptor = CadSelectionEntityTypeCatalog.All.FirstOrDefault(item => item.EntityType == entityType);
        return descriptor is null
            ? entityType.Name.RemovePrefix("Cad")
            : GetLocalizedText(descriptor.ResourceKey, descriptor.FallbackName);
    }

    private static string GetLocalizedText(string resourceKey, string fallback) =>
        CadUiText.GetOrDefault(resourceKey, fallback);
}

internal static class MultiEntityPropertyStringExtensions
{
    public static string RemovePrefix(this string value, string prefix) =>
        value.StartsWith(prefix, StringComparison.Ordinal) ? value[prefix.Length..] : value;
}
