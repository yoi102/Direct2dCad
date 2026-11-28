using Direct2dCad.Db.Geometry;
using Direct2dCad.Lang;
using Direct2dCad.Rendering.Transient;
using Direct2dCad.ViewModels.Services.Interactions;

namespace Direct2dCad.ViewModels;

public partial class CadDocumentViewModel
{
    private bool TryBeginGripDrag(CadPointD screen)
    {
        _overlayScenes.UpdateHandleScene(
            CadEditor,
            activeHandleItems: null,
            CreateHandleSceneBuildOptions(),
            InteractionZoom);

        if (!_gripDrag.TryBegin(
                CadEditor,
                _overlayScenes.HandleScene,
                _worldToScreen,
                _screenToWorld,
                screen))
            return false;

        _selectionDrag.Clear();
        _paste.Clear(clearClipboard: false);
        _dynamicInputStep = null;
        _objectSnap.Clear();
        _dynamicInputPointer = _gripDrag.ActiveDrag!.DraggedGripPosition;
        NotifyDrawingUx();
        OnPropertyChanged(nameof(IsGripEditing));
        RequestOverlayRender(updateHandleScene: true);
        return true;
    }

    private void AddGripDragPreview(List<CadTransientItem> items)
    {
        if (!_gripDrag.IsActive)
            return;

        CreateGripDragPreviewBuilder().AddPreview(items, _gripDrag.ActiveDrag);
    }

    private CadGripDragPreviewBuilder CreateGripDragPreviewBuilder()
    {
        return new CadGripDragPreviewBuilder(CadEditor, CreatePreviewStyleService(), CreateTextMeasurementService());
    }

    private void CommitGripDrag(CadPointD screen, bool preserveNumericPoint = false)
    {
        if (!preserveNumericPoint)
        {
            UpdateGripDynamicInputPointer(ScreenToWorld(screen));
            if (!TryGetDynamicInputPoint(out _)) { DynamicInputError = CadUiText.Get("InvalidDynamicInput"); return; }
        }
        var numericPoint = _gripDrag.ActiveDrag!.CurrentPointerWorld;
        if (!_gripDrag.Commit(
                CadEditor,
                CreateGripDragCommitter(),
                _ => numericPoint,
                screen))
        {
            RequestOverlayRender(updateHandleScene: true);
        }
        _dynamicInputStep = null;
        _objectSnap.Clear();
        NotifyDrawingUx();
        OnPropertyChanged(nameof(IsGripEditing));
    }

    private CadCanvasInteractionResult CommitActiveGripDrag(CadPointD screen)
    {
        CommitGripDrag(screen);
        return new CadCanvasInteractionResult(
            true,
            ReleaseMouseCapture: !_gripDrag.IsActive,
            Cursor: CanvasCursor);
    }

    private CadCanvasInteractionResult KeepActiveGripDragAfterRelease(CadPointD screen)
    {
        UpdateGripDynamicInputPointer(ScreenToWorld(screen));
        RequestOverlayRender(updateHandleScene: true);
        return new CadCanvasInteractionResult(
            true,
            ReleaseMouseCapture: true,
            Cursor: CadCanvasCursorKind.Hand);
    }

    private CadGripDragCommitter CreateGripDragCommitter()
    {
        return new CadGripDragCommitter(CadEditor, CreateTextMeasurementService());
    }
}
