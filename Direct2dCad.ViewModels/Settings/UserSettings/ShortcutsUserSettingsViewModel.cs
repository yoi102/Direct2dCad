using System.Collections.ObjectModel;
using System.Globalization;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Direct2dCad.Client.Common.Settings;
using Direct2dCad.Lang;
using Direct2dCad.ViewModels.Services.Input;

namespace Direct2dCad.ViewModels.Settings.UserSettings;

public sealed record ShortcutCategoryFilterOption(CadShortcutCategory? Category, string DisplayName);

public sealed partial class ShortcutBindingItemViewModel : ObservableObject
{
    public ShortcutBindingItemViewModel(
        CadShortcutDefinition definition,
        string displayName,
        string categoryName,
        string scopeName,
        CadKey key,
        CadKeyModifiers modifiers)
    {
        Definition = definition ?? throw new ArgumentNullException(nameof(definition));
        DisplayName = displayName;
        CategoryName = categoryName;
        ScopeName = scopeName;
        Key = key;
        Modifiers = modifiers;
        DefaultGestureDisplay = definition.DefaultKey == CadKey.None
            ? "—"
            : CadShortcuts.FormatGesture(definition.DefaultKey, definition.DefaultModifiers);
    }

    public CadShortcutDefinition Definition { get; }
    public string Id => Definition.Id;
    public CadShortcutScope Scope => Definition.Scope;
    public CadShortcutCategory Category => Definition.Category;
    public string DisplayName { get; }
    public string CategoryName { get; }
    public string ScopeName { get; }
    public string DefaultGestureDisplay { get; }
    public CadKey DefaultKey => Definition.DefaultKey;
    public CadKeyModifiers DefaultModifiers => Definition.DefaultModifiers;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(DisplayGesture))]
    [NotifyPropertyChangedFor(nameof(IsModified))]
    [NotifyPropertyChangedFor(nameof(HasBinding))]
    public partial CadKey Key { get; private set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(DisplayGesture))]
    [NotifyPropertyChangedFor(nameof(IsModified))]
    public partial CadKeyModifiers Modifiers { get; private set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(DisplayGesture))]
    public partial bool IsRecording { get; set; }

    public bool HasBinding => Key != CadKey.None;

    public bool IsModified => Key != DefaultKey || Modifiers != DefaultModifiers;

    public string DisplayGesture
    {
        get
        {
            if (IsRecording)
                return CadUiText.Get("ShortcutPressKeys");
            return Key == CadKey.None
                ? CadUiText.Get("ShortcutUnassigned")
                : CadShortcuts.FormatGesture(Key, Modifiers);
        }
    }

    internal void SetBinding(CadKey key, CadKeyModifiers modifiers)
    {
        Key = key;
        Modifiers = key == CadKey.None ? CadKeyModifiers.None : modifiers;
    }
}

public sealed partial class ShortcutsUserSettingsViewModel : UserSettingsSectionViewModel
{
    private readonly List<ShortcutBindingItemViewModel> _allItems = [];
    private (ShortcutBindingItemViewModel Target, CadKey Key, CadKeyModifiers Modifiers, ShortcutBindingItemViewModel[] Conflicts)? _pendingConflict;

    public ShortcutsUserSettingsViewModel(CadShortcutSettings settings)
        : base(Localized("Shortcuts"))
    {
        CategoryOptions =
        [
            new(null, Localized("ShortcutCategoryAll")),
            new(CadShortcutCategory.FileAndWindow, CategoryTitle(CadShortcutCategory.FileAndWindow)),
            new(CadShortcutCategory.Toolboxes, CategoryTitle(CadShortcutCategory.Toolboxes)),
            new(CadShortcutCategory.CanvasEditing, CategoryTitle(CadShortcutCategory.CanvasEditing)),
            new(CadShortcutCategory.DraftingAndView, CategoryTitle(CadShortcutCategory.DraftingAndView)),
            new(CadShortcutCategory.DrawingTools, CategoryTitle(CadShortcutCategory.DrawingTools)),
            new(CadShortcutCategory.EditingTools, CategoryTitle(CadShortcutCategory.EditingTools)),
            new(CadShortcutCategory.AnnotationAndBlocks, CategoryTitle(CadShortcutCategory.AnnotationAndBlocks))
        ];
        SelectedCategory = CategoryOptions[0];
        Load(settings);
    }

    public IReadOnlyList<ShortcutCategoryFilterOption> CategoryOptions { get; }
    public IReadOnlyList<ShortcutBindingItemViewModel> AllItems => _allItems;
    public ObservableCollection<ShortcutBindingItemViewModel> FilteredItems { get; } = [];

    [ObservableProperty] public partial string SearchText { get; set; } = string.Empty;
    [ObservableProperty] public partial ShortcutCategoryFilterOption SelectedCategory { get; set; }
    [ObservableProperty] public partial ShortcutBindingItemViewModel? RecordingItem { get; private set; }
    [ObservableProperty] public partial string? ConflictMessage { get; private set; }
    [ObservableProperty] public partial bool HasPendingConflict { get; private set; }

    public bool HasConflictMessage => !string.IsNullOrWhiteSpace(ConflictMessage);

    partial void OnConflictMessageChanged(string? value) => OnPropertyChanged(nameof(HasConflictMessage));
    partial void OnSearchTextChanged(string value) => RefreshFilter();
    partial void OnSelectedCategoryChanged(ShortcutCategoryFilterOption value) => RefreshFilter();

    private void Load(CadShortcutSettings? settings)
    {
        StopRecording();
        ClearConflict();
        _allItems.Clear();
        foreach (var definition in CadShortcuts.Definitions)
        {
            var (key, modifiers) = CadShortcuts.ResolveBinding(definition, settings);
            _allItems.Add(new ShortcutBindingItemViewModel(
                definition,
                ResolveCommandName(definition),
                CategoryTitle(definition.Category),
                ScopeTitle(definition.Scope),
                key,
                modifiers));
        }

        RefreshFilter();
    }

    [RelayCommand]
    private void BeginRecording(ShortcutBindingItemViewModel? item)
    {
        if (item is null)
            return;

        if (ReferenceEquals(RecordingItem, item))
        {
            StopRecording();
            return;
        }

        ClearConflict();
        StopRecording();
        item.IsRecording = true;
        RecordingItem = item;
    }

    [RelayCommand]
    private void CancelRecording()
    {
        StopRecording();
    }

    [RelayCommand]
    private void ClearBinding(ShortcutBindingItemViewModel? item)
    {
        if (item is null)
            return;

        StopRecording();
        ClearConflict();
        item.SetBinding(CadKey.None, CadKeyModifiers.None);
        RefreshFilter();
    }

    [RelayCommand]
    private void ResetItem(ShortcutBindingItemViewModel? item)
    {
        if (item is null)
            return;

        StopRecording();
        ClearConflict();
        if (item.DefaultKey == CadKey.None)
        {
            item.SetBinding(CadKey.None, CadKeyModifiers.None);
            RefreshFilter();
            return;
        }

        TryAssign(item, item.DefaultKey, item.DefaultModifiers);
    }

    [RelayCommand]
    private void ReplaceConflictingBinding()
    {
        if (_pendingConflict is not { } pending)
            return;

        foreach (var conflict in pending.Conflicts)
            conflict.SetBinding(CadKey.None, CadKeyModifiers.None);

        pending.Target.SetBinding(pending.Key, pending.Modifiers);
        ClearConflict();
        RefreshFilter();
    }

    [RelayCommand]
    private void ResetAllShortcuts()
    {
        ResetToDefaults();
    }

    public bool TryCaptureGesture(CadKey key, CadKeyModifiers modifiers)
    {
        if (RecordingItem is not { } target)
            return false;

        if (key == CadKey.None)
            return true;

        if (key == CadKey.Escape && modifiers == CadKeyModifiers.None)
        {
            StopRecording();
            ClearConflict();
            return true;
        }

        StopRecording();
        TryAssign(target, key, modifiers);
        return true;
    }

    private void TryAssign(ShortcutBindingItemViewModel target, CadKey key, CadKeyModifiers modifiers)
    {
        if (!CadShortcuts.IsGestureAllowed(target.Scope, key, modifiers, out var errorKey))
        {
            _pendingConflict = null;
            HasPendingConflict = false;
            ConflictMessage = Localized(errorKey ?? "ShortcutReservedKey");
            return;
        }

        var conflicts = _allItems
            .Where(other =>
                !ReferenceEquals(other, target) &&
                other.Key == key &&
                other.Modifiers == modifiers &&
                CadShortcuts.ScopesConflict(other.Scope, target.Scope))
            .ToArray();

        if (conflicts.Length > 0)
        {
            var gesture = CadShortcuts.FormatGesture(key, modifiers);
            var names = string.Join(", ", conflicts.Select(c => c.DisplayName));
            _pendingConflict = (target, key, modifiers, conflicts);
            ConflictMessage = string.Format(
                CultureInfo.CurrentUICulture,
                Localized("ShortcutConflictFormat"),
                gesture,
                names);
            HasPendingConflict = true;
            return;
        }

        ClearConflict();
        target.SetBinding(key, modifiers);
        RefreshFilter();
    }

    internal override bool TryApplyTo(CadUserSettings settings)
    {
        StopRecording();
        ClearConflict();
        var bindings = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var item in _allItems)
        {
            if (!item.IsModified)
                continue;
            bindings[item.Id] = item.Key == CadKey.None
                ? string.Empty
                : CadShortcuts.FormatGesture(item.Key, item.Modifiers);
        }

        settings.Shortcuts = new CadShortcutSettings { Bindings = bindings };
        return true;
    }

    internal override void ResetToDefaults()
    {
        Load(null);
    }

    private void StopRecording()
    {
        if (RecordingItem is { } active)
        {
            active.IsRecording = false;
            RecordingItem = null;
        }
    }

    private void ClearConflict()
    {
        _pendingConflict = null;
        HasPendingConflict = false;
        ConflictMessage = null;
    }

    private void RefreshFilter()
    {
        var query = SearchText?.Trim() ?? string.Empty;
        var category = SelectedCategory?.Category;
        FilteredItems.Clear();
        foreach (var item in _allItems)
        {
            if (category is not null && item.Category != category.Value)
                continue;
            if (!string.IsNullOrEmpty(query) &&
                !item.DisplayName.Contains(query, StringComparison.OrdinalIgnoreCase) &&
                !item.CategoryName.Contains(query, StringComparison.OrdinalIgnoreCase) &&
                !item.DisplayGesture.Contains(query, StringComparison.OrdinalIgnoreCase) &&
                !item.Id.Contains(query, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }
            FilteredItems.Add(item);
        }
    }

    private static string ResolveCommandName(CadShortcutDefinition definition) =>
        CadUiText.GetOrDefault(definition.ResourceKey, definition.Id);

    private static string CategoryTitle(CadShortcutCategory category) => category switch
    {
        CadShortcutCategory.FileAndWindow => Localized("ShortcutCategoryFileAndWindow"),
        CadShortcutCategory.Toolboxes => Localized("ShortcutCategoryToolboxes"),
        CadShortcutCategory.CanvasEditing => Localized("ShortcutCategoryCanvasEditing"),
        CadShortcutCategory.DraftingAndView => Localized("ShortcutCategoryDraftingAndView"),
        CadShortcutCategory.DrawingTools => Localized("ShortcutCategoryDrawingTools"),
        CadShortcutCategory.EditingTools => Localized("ShortcutCategoryEditingTools"),
        CadShortcutCategory.AnnotationAndBlocks => Localized("ShortcutCategoryAnnotationAndBlocks"),
        _ => category.ToString()
    };

    private static string ScopeTitle(CadShortcutScope scope) => scope == CadShortcutScope.Application
        ? Localized("ShortcutScopeApplication")
        : Localized("ShortcutScopeCanvas");
}
