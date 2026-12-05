using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Direct2dCad.Db;
using Direct2dCad.Db.Cad;
using Direct2dCad.Db.Geometry;
using Direct2dCad.Editor;
using Direct2dCad.Lang;
using Direct2dCad.Rendering.Transient;
using Direct2dCad.ViewModels.Enums;
using Direct2dCad.ViewModels.Services.Platform.Notifications;

namespace Direct2dCad.ViewModels;

public partial class CadDocumentViewModel
{
    [ObservableProperty]
    public partial bool KeepInsertingBlock { get; set; }

    public CadCanvasInteractionResult BeginBlockInsertion(
        BlockId definitionBlockId,
        double rotationRadians = 0,
        double scaleX = 1,
        double scaleY = 1)
    {
        var definition = CadEditor.Document.GetBlock(definitionBlockId);
        if (definition.IsSystem)
            throw new InvalidOperationException("System space blocks cannot be inserted.");
        if (!IsValidBlockScale(scaleX) || !IsValidBlockScale(scaleY))
            throw new ArgumentOutOfRangeException(nameof(scaleX), "Block scale must be finite and non-zero.");

        if (!SetToolMode(CadCanvasToolMode.InsertBlock).Handled)
            return CadCanvasInteractionResult.NotHandled;
        _insertBlockDefinitionId = definitionBlockId;
        _insertBlockRotationRadians = rotationRadians;
        _insertBlockScaleX = scaleX;
        _insertBlockScaleY = scaleY;
        RaiseInteractionStateChanged();
        RequestOverlayRender();
        return CadCanvasInteractionResult.HandledOnly;
    }

    public bool UpdateBlockInsertionTransform(
        double rotationDegrees,
        double scaleX,
        double scaleY)
    {
        if (CadCanvasToolMode != CadCanvasToolMode.InsertBlock ||
            _insertBlockDefinitionId is null)
        {
            return false;
        }

        if (!double.IsFinite(rotationDegrees))
            throw new ArgumentOutOfRangeException(nameof(rotationDegrees));
        if (!IsValidBlockScale(scaleX) || !IsValidBlockScale(scaleY))
            throw new ArgumentOutOfRangeException(nameof(scaleX), "Block scale must be finite and non-zero.");

        var rotationRadians = rotationDegrees * Math.PI / 180.0;
        if (_insertBlockRotationRadians.Equals(rotationRadians) &&
            _insertBlockScaleX.Equals(scaleX) &&
            _insertBlockScaleY.Equals(scaleY))
        {
            return true;
        }

        _insertBlockRotationRadians = rotationRadians;
        _insertBlockScaleX = scaleX;
        _insertBlockScaleY = scaleY;
        RaiseInteractionStateChanged();
        RequestOverlayRender();
        return true;
    }

    private static bool IsValidBlockScale(double value) =>
        double.IsFinite(value) && Math.Abs(value) > 1e-9;

    public void EditBlockDefinition(BlockId blockId)
    {
        if (CadEditor.Document.IsReadOnly)
            throw new InvalidOperationException(CadEditor.Document.CompatibilityNotice ?? "The document is read-only.");
        var block = CadEditor.Document.GetBlock(blockId);
        if (block.IsSystem || block.IsReadOnly)
            throw new InvalidOperationException($"Block is read-only: {block.Name}");

        if (ActiveLayoutId is null && !IsEditingBlock)
            _spaceViewportState.Capture(CadEditor.Viewport, layoutId: null);
        ActivateModelSpace();
        CadEditor.ActiveOwnerBlockId = blockId;
        SetEditingBlock(blockId);
        CadEditor.Selection.Clear();
        ClearInteractionState(clearClipboard: false, render: false);
        FitToWindow();
        RaiseInteractionStateChanged();
        PublishInteractionActivity($"{CadUiText.Get(LangKeys.EditBlock)}: {block.Name}");
    }

    [RelayCommand]
    public void ExitBlockEditing()
    {
        if (!IsEditingBlock)
            return;
        ActivateModelSpace();
        PublishInteractionActivity(CadUiText.Get(LangKeys.ExitBlockEditor));
    }

    // Undo, redo or a tool can remove the block that is being edited or inserted. Leave those
    // states, otherwise new entities would target a missing owner block.
    private void EnsureBlockInteractionStillValid()
    {
        if (EditingBlockId is { } editingBlockId && !CadEditor.Document.Blocks.ContainsKey(editingBlockId))
            ActivateModelSpace();

        if (_insertBlockDefinitionId is { } insertBlockId && !CadEditor.Document.Blocks.ContainsKey(insertBlockId))
            SetToolMode(CadCanvasToolMode.Select);
    }

    private void SetEditingBlock(BlockId? blockId)
    {
        if (EditingBlockId == blockId)
            return;
        EditingBlockId = blockId;
        OnPropertyChanged(nameof(EditingBlockId));
        OnPropertyChanged(nameof(IsEditingBlock));
        OnPropertyChanged(nameof(EditingBlockName));
    }

    private void CommitBlockInsertion(CadPointD screen) =>
        CommitBlockInsertionAtWorld(ScreenToWorld(screen, snapToGrid: true));

    private bool CommitBlockInsertionAtWorld(CadPointD position)
    {
        if (_insertBlockDefinitionId is not { } definitionBlockId ||
            !EnsureLayerAcceptsEntities(DrawingLayerId))
        {
            return false;
        }

        // Undo or another tool can remove the definition while the insertion waits for a click.
        if (!CadEditor.Document.TryGetBlock(definitionBlockId, out var definition) || definition is null)
        {
            SetToolMode(CadCanvasToolMode.Select);
            RaiseInteractionStateChanged();
            return false;
        }

        EntityId entityId;
        try
        {
            entityId = CadEditor.InsertBlockReference(
                definitionBlockId,
                position,
                DrawingLayerId,
                _insertBlockRotationRadians,
                _insertBlockScaleX,
                _insertBlockScaleY,
                definition.Name);
        }
        catch (InvalidOperationException ex)
        {
            // For example a block inserted into itself while it is being edited. The command
            // leaves the document unchanged; tell the user instead of failing the click.
            _snackbarService.Enqueue(ex.Message, level: CadMessageLevel.Error);
            return false;
        }

        CadEditor.Selection.Replace([entityId]);
        if (KeepInsertingBlock)
        {
            ClearDynamicInputLocks();
            RaiseInteractionStateChanged();
            RequestOverlayRender(updateHandleScene: true);
            return true;
        }
        SetToolMode(CadCanvasToolMode.Select);
        RaiseInteractionStateChanged();
        return true;
    }

    private void AddBlockInsertionPreview(List<CadTransientItem> items, CadPointD position)
    {
        if (CadCanvasToolMode != CadCanvasToolMode.InsertBlock ||
            _insertBlockDefinitionId is not { } definitionBlockId)
        {
            return;
        }

        items.Add(new CadTransientBlockReference(
            definitionBlockId,
            position,
            _insertBlockRotationRadians,
            _insertBlockScaleX,
            _insertBlockScaleY,
            DrawingLayerId,
            CadColorSource.ByLayer,
            GraphicStyleId: null,
            CreatePreviewStyleService().CreateSelectionWindowStyle()));
    }
}
