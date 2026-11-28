using AvalonDock.Core;
using CommunityToolkit.Mvvm.ComponentModel;
using Direct2dCad.Db;
using Direct2dCad.Db.Data.Entities;
using Direct2dCad.ViewModels.Enums;
using Direct2dCad.ViewModels.Services.Events;
using Direct2dCad.ViewModels.Services.Platform;
using Direct2dCad.ViewModels.Toolboxes.EntityProperty;
using MessagePipe;

namespace Direct2dCad.ViewModels.Toolboxes;

public partial class EntityPropertiesToolboxViewModel : CadToolboxViewModelBase, IDisposable
{

    private readonly IDisposable _interactionStateChangedSubscription;
    private readonly IDisposable _blockDefinitionSelectionChangedSubscription;
    private readonly ISystemFontCatalog _systemFontCatalog;
    private readonly ISnackbarService _snackbarService;
    private BlockId? _selectedBlockDefinitionId;
    private (Editor.CadEditor Editor, long DocumentVersion, long SelectionVersion,
        BlockId Owner, BlockId? Definition, CadCanvasToolMode Mode)? _lastSelectionRefresh;

    public EntityPropertiesToolboxViewModel(
        IToolboxLayoutSettingsStore toolboxLayoutSettingsStore,
        IToolboxIconProvider toolboxIconProvider,
        ISubscriber<CadDocumentInteractionStateChangedMessage> interactionStateChangedSubscriber,
        ISubscriber<CadBlockDefinitionSelectionChangedMessage> blockDefinitionSelectionChangedSubscriber,
        ISystemFontCatalog systemFontCatalog,
        ISnackbarService snackbarService)
        : base(toolboxLayoutSettingsStore, "toolbox.entity-properties", DockZone.LeftBottom, isOpenByDefault: true)
    {
        _systemFontCatalog = systemFontCatalog ?? throw new ArgumentNullException(nameof(systemFontCatalog));
        _snackbarService = snackbarService ?? throw new ArgumentNullException(nameof(snackbarService));
        TitleKey = Direct2dCad.Lang.LangKeys.Property;
        _interactionStateChangedSubscription = interactionStateChangedSubscriber.Subscribe(OnInteractionStateChanged);
        _blockDefinitionSelectionChangedSubscription = blockDefinitionSelectionChangedSubscriber.Subscribe(
            OnBlockDefinitionSelectionChanged);
        Icon = toolboxIconProvider.Git;
        Shortcut = "Ctrl+Shift+G";
        CanClose = false;

    }
    [ObservableProperty]
    public partial ObservableObject? Entity { get; set; }

    private CadDocumentViewModel? _documentViewModel;
    public CadDocumentViewModel? DocumentViewModel => _documentViewModel;
    public void Attach(CadDocumentViewModel? documentViewModel)
    {
        if (ReferenceEquals(_documentViewModel, documentViewModel))
        {
            Refresh();
            return;
        }

        _selectedBlockDefinitionId = null;
        _documentViewModel = documentViewModel;
        OnPropertyChanged(nameof(DocumentViewModel));
        Entity = null;
        _lastSelectionRefresh = null;

        Refresh();
    }

    private void OnInteractionStateChanged(CadDocumentInteractionStateChangedMessage message)
    {
        if (!ReferenceEquals(message.DocumentViewModel, _documentViewModel))
            return;

        if (message.ClearBlockDefinitionSelection)
            _selectedBlockDefinitionId = null;
        Refresh();
    }

    private void OnBlockDefinitionSelectionChanged(CadBlockDefinitionSelectionChangedMessage message)
    {
        if (!ReferenceEquals(message.DocumentViewModel, _documentViewModel))
            return;

        _selectedBlockDefinitionId = message.BlockId;
        Refresh();
    }

    public void Dispose()
    {
        _interactionStateChangedSubscription.Dispose();
        _blockDefinitionSelectionChangedSubscription.Dispose();
    }

    protected override void OnLanguageChanged()
    {
        base.OnLanguageChanged();
        if (_documentViewModel is null)
            return;
        _lastSelectionRefresh = null;
        Refresh();
    }

    private void Refresh()
    {
        if (_documentViewModel is null)
        {
            Entity = null;
            _lastSelectionRefresh = null;
            return;
        }

        if (_documentViewModel.IsPastePreviewActive ||
            _documentViewModel.CadCanvasToolMode != CadCanvasToolMode.Select)
            _lastSelectionRefresh = null;

        // A drawing tool, paste or block insertion shows its preview whatever is selected.
        var toolPanel = EntityPropertyPanelBuilders.Build(EntityPropertyPanelBuilders.ToolModes,
            CreateRequest(_documentViewModel, [], null, null));
        if (toolPanel is not null)
        {
            Show(toolPanel);
            return;
        }

        if (!BeginSelectionRefresh(_documentViewModel, out var propertyChanges))
            return;

        var document = _documentViewModel.CadEditor.Document;
        var activeOwnerBlockId = _documentViewModel.CadEditor.ActiveOwnerBlockId;
        var validSelectedEntityIds = _documentViewModel.CadEditor.Selection.EntityIds
            .Where(entityId =>
                document.TryGetEntity(entityId, out var selectedEntity) &&
                selectedEntity is { IsErased: false } &&
                selectedEntity.OwnerBlockId.Equals(activeOwnerBlockId))
            .ToArray();
        var selectedEntity = validSelectedEntityIds.Length == 1 &&
            document.TryGetEntity(validSelectedEntityIds[0], out var entity) ? entity : null;
        Show(EntityPropertyPanelBuilders.Build(EntityPropertyPanelBuilders.Selection,
            CreateRequest(_documentViewModel, validSelectedEntityIds, selectedEntity, propertyChanges)));
    }

    private EntityPropertyPanelRequest CreateRequest(CadDocumentViewModel documentViewModel,
        IReadOnlyList<EntityId> selectedEntityIds, CadEntity? selectedEntity, CadEntityChangeKind? propertyChanges) =>
        new(documentViewModel, Entity, selectedEntityIds, selectedEntity, _selectedBlockDefinitionId, propertyChanges,
            _systemFontCatalog, _snackbarService);

    // A refreshed panel is the one already shown, so only a new panel replaces it.
    private void Show(ObservableObject? panel)
    {
        if (!ReferenceEquals(Entity, panel))
            Entity = panel;
    }

    // Decides whether the selection panel needs rebuilding or refreshing. Returns false when nothing it shows
    // can have changed since the last refresh. propertyChanges is set when only entity properties changed, so a
    // multi-selection panel can refresh just those.
    private bool BeginSelectionRefresh(CadDocumentViewModel documentViewModel, out CadEntityChangeKind? propertyChanges)
    {
        propertyChanges = null;
        var editor = documentViewModel.CadEditor;
        var refreshState = (editor, editor.DocumentChangeVersion, editor.Selection.Version,
            editor.ActiveOwnerBlockId, _selectedBlockDefinitionId, documentViewModel.CadCanvasToolMode);
        if (_lastSelectionRefresh == refreshState)
            return false;
        if (_lastSelectionRefresh is { } last && ReferenceEquals(last.Editor, editor) &&
            last.SelectionVersion == editor.Selection.Version && last.Owner == editor.ActiveOwnerBlockId &&
            last.Definition == _selectedBlockDefinitionId && last.Mode == documentViewModel.CadCanvasToolMode &&
            unchecked(last.DocumentVersion + 1) == editor.DocumentChangeVersion &&
            _selectedBlockDefinitionId is null && !RequiresSelectionRefresh(editor))
        {
            _lastSelectionRefresh = refreshState;
            return false;
        }
        if (_lastSelectionRefresh is { } previous && !ReferenceEquals(previous.Editor, editor))
            Entity = null;
        if (_lastSelectionRefresh is { } prior && ReferenceEquals(prior.Editor, editor) &&
            prior.SelectionVersion == editor.Selection.Version && prior.Owner == editor.ActiveOwnerBlockId &&
            unchecked(prior.DocumentVersion + 1) == editor.DocumentChangeVersion &&
            editor.LastDocumentChanges.TableChanges == CadDocumentTableChangeKind.None
            && !editor.LastDocumentChanges.AffectsDocumentStructure
            && !editor.LastDocumentChanges.AffectsViewSettings
            &&
            !editor.LastDocumentChanges.AffectsLayouts && !editor.LastDocumentChanges.AffectsLayoutStructure)
        {
            propertyChanges = CadEntityChangeKind.None;
            foreach (var change in editor.LastDocumentChanges.EntityChanges)
                propertyChanges |= change.Kind;
        }
        _lastSelectionRefresh = refreshState;
        return true;
    }

    private bool RequiresSelectionRefresh(Editor.CadEditor editor)
    {
        var changes = editor.LastDocumentChanges;
        if (changes.TableChanges != CadDocumentTableChangeKind.None
            || changes.AffectsDocumentStructure
            || changes.AffectsViewSettings
            || changes.AffectsLayouts
            ||
            changes.AffectsLayoutStructure || Entity is BlockReferencePropertyViewModel)
            return true;
        foreach (var change in changes.EntityChanges)
        {
            if (editor.Selection.Contains(change.EntityId))
                return true;
            // A definition edit can also change the bounds of selected references.
            if (editor.Document.TryGetEntity(change.EntityId, out var entity) && entity is not null &&
                editor.Document.TryGetBlock(entity.OwnerBlockId, out var owner) && owner is { IsSystem: false })
                return true;
        }
        return false;
    }
}
