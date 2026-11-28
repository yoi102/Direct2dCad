using Direct2dCad.Db;
using Direct2dCad.Db.Cad;
using Direct2dCad.Editor;
using Direct2dCad.ViewModels.Services.Platform.Notifications;

namespace Direct2dCad.ViewModels;

public partial class CadDocumentViewModel
{
    public LayerId DrawingLayerId
    {
        get => ResolveDrawingLayerId();
        set
        {
            var previousLayerId = ResolveDrawingLayerId();
            var resolvedLayerId = ResolveExistingDrawingLayerId(value);
            if (_layerChoice.DrawingLayerId.Equals(resolvedLayerId))
                return;

            var newLayer = CadEditor.Document.GetLayer(resolvedLayerId);
            _layerChoice.DrawingLayerId = resolvedLayerId;
            OnPropertyChanged();
            UpdateDrawingDefaultsForLayerSelection(newLayer);
            RaiseInteractionStateChanged();
            RequestOverlayRender();
        }
    }

    public LayerId PasteTargetLayerId
    {
        get => ResolveExistingPasteTargetLayerId();
        set
        {
            var resolvedLayerId = ResolveExistingDrawingLayerId(value);
            if (_layerChoice.PasteTargetLayerId.Equals(resolvedLayerId))
                return;

            _layerChoice.PasteTargetLayerId = resolvedLayerId;
            OnPropertyChanged();
            RaiseInteractionStateChanged();
            RequestOverlayRender();
        }
    }

    public void UpdateDrawingDefaultsForLayerAppearance(
        LayerId layerId,
        CadColor newColor,
        CadLineWeight newLineWeight)
    {
        if (!layerId.Equals(ResolveDrawingLayerId()))
            return;

        DrawingDefaults.UpdateLayerDefaults(
            newColor,
            ResolveDrawingLineWeightDisplayValue(newLineWeight));
    }

    private void UpdateDrawingDefaultsForLayerSelection(CadLayer newLayer)
    {
        DrawingDefaults.UpdateLayerDefaults(
            ResolveLayerStrokeColor(newLayer),
            ResolveDrawingLineWeightDisplayValue(newLayer.LineWeight));
    }

    private LayerId ResolveDrawingLayerId() => _layerChoice.ResolveDrawingLayerId(CadEditor.Document);

    private LayerId ResolveExistingDrawingLayerId(LayerId layerId) =>
        CadDrawingLayerChoice.ResolveExisting(CadEditor.Document, layerId);

    private LayerId ResolveExistingPasteTargetLayerId() => _layerChoice.ResolvePasteTargetLayerId(CadEditor.Document);

    private CadLayer ResolveDrawingLayer()
    {
        return CadEditor.Document.GetLayer(ResolveDrawingLayerId());
    }

    private bool EnsureLayerAcceptsEntities(LayerId layerId)
    {
        if (CadDrawingLayerChoice.DescribeRejection(CadEditor.Document, layerId) is not { } rejection)
            return true;

        _snackbarService.Enqueue(rejection, level: CadMessageLevel.Warning);
        return false;
    }

    private void OnDrawingDefaultsChanged(object? sender, EventArgs e)
    {
        RaiseInteractionStateChanged();
        RequestOverlayRender();
    }
}
