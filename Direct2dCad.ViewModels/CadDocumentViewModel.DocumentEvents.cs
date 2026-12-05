using Direct2dCad.Db.Cad;
using Direct2dCad.Editor;
using Direct2dCad.Editor.Commands;
using Direct2dCad.Rendering;
using Direct2dCad.ViewModels.Enums;
using Direct2dCad.ViewModels.Services.Events;
using Direct2dCad.ViewModels.Services.Rendering;
using Direct2dCad.ViewModels.Services.Styling;

namespace Direct2dCad.ViewModels;

public partial class CadDocumentViewModel
{
    private void OnDocumentChanged(object? sender, CadDocumentChangeSet e)
    {
        if (e.IsDerivedGeometry)
        {
            _overlayScenes.ApplyDocumentChanges(e, CadEditor.Selection.EntityIds);
            var derivedInvalidation = CreateDocumentInvalidation(e);
            if (_renderResources.IsApplyingTextMeasurementChanges)
                _deferredDocumentInvalidation = _deferredDocumentInvalidation.Union(derivedInvalidation);
            else
                RequestRender(derivedInvalidation);
            return;
        }
        if (e.DocumentChanged) LastInteractionAtUtc = DateTimeOffset.UtcNow;
        if (e.DocumentChanged && IsBooleanTool && !_committingBoolean) SetToolMode(CadCanvasToolMode.Select);
        _overlayScenes.ApplyDocumentChanges(e, CadEditor.Selection.EntityIds);
        var documentInvalidation = CreateDocumentInvalidation(e);
        _paste.InvalidatePreviewTemplate();
        EnsureActiveLayoutViewportStillExists();
        EnsureBlockInteractionStillValid();
        if (e.AffectsDocumentStructure || (e.TableChanges & CadDocumentTableChangeKind.BlockMetadata) != 0)
            OnPropertyChanged(nameof(EditingBlockName));
        if ((e.AffectsDocumentStructure || e.AffectsLayerAccess) &&
            !CadEntityAccessPolicy.CanAddToLayer(CadEditor.Document, DrawingLayerId))
        {
            _drawingState.Clear();
        }
        // An undo, redo or other edit of a dragged entity makes the drag's handle and preview stale.
        if (_gripDrag.ActiveDrag is { } drag &&
            (!CadEditor.Document.TryGetEntity(drag.Handle.EntityId, out var draggedEntity) ||
             draggedEntity is null ||
             !CadEntityAccessPolicy.IsEditable(CadEditor.Document, draggedEntity) ||
             e.EntityChanges.Any(change => change.EntityId == drag.Handle.EntityId || drag.HiddenEntityIds.Contains(change.EntityId))))
        {
            _gripDrag.Clear();
            _objectSnap.Clear();
            _dynamicInputStep = null;
            OnPropertyChanged(nameof(IsGripEditing));
        }
        if (e.DocumentChanged)
        {
            // Any edit (property panel, command line, AI/MCP tool, undo) may erase or lock what a tool holds.
            PruneEditTargets();
            PruneTransformTargets();
            PruneMatchPropertiesSource();
        }

        if (e.DocumentChanged)
        {
            if (PruneSelectionToFilter(e))
                ClearInteractionState(clearClipboard: false, render: false);
            RaiseInteractionStateChanged();
        }

        if (_renderResources.IsApplyingTextMeasurementChanges)
        {
            _deferredDocumentInvalidation =
                _deferredDocumentInvalidation.Union(documentInvalidation);
        }
        else
        {
            RequestRender(documentInvalidation);
        }

        if (e.AffectsViewSettings)
        {
            // Document unit/precision are persisted with the document and are
            // restored by document undo/redo. Keep status-bar bindings in sync
            // when the command is undone outside SetDocumentSettings().
            OnPropertyChanged(nameof(DocumentUnit));
            OnPropertyChanged(nameof(DocumentLengthPrecision));
            OnPropertyChanged(nameof(DocumentAnglePrecision));
            OnPropertyChanged(nameof(CurrentPointerWorldXDisplay));
            OnPropertyChanged(nameof(CurrentPointerWorldYDisplay));
            RaiseInteractionStateChanged();
            PublishViewSettingsChanged();
        }
    }

    private void OnEditorStateChanged(object? sender, CadEditorCommandResult e)
    {
        if (e.SelectionChanged)
        {
            PruneSelectionToFilter();
            RaiseInteractionStateChanged(includeSnapSettings: false);
        }
    }

    private void OnCommandActivity(object? sender, CadCommandActivity activity)
    {
        _commandActivityPublisher.Publish(new CadCommandActivityMessage(
            this,
            CadEditor.Document.Name,
            activity));
    }

    private void PublishInteractionActivity(string name)
    {
        _interactionActivityPublisher.Publish(new CadInteractionActivityMessage(
            this,
            CadEditor.Document.Name,
            name));
    }

    private void RaiseInteractionStateChanged(
        bool clearBlockDefinitionSelection = false,
        bool includeSnapSettings = true)
    {
        NotifyDrawingUx(includeSnapSettings);
        OnPropertyChanged(nameof(SelectionCountDisplay));
        _interactionStateChangedPublisher.Publish(
            new CadDocumentInteractionStateChangedMessage(
                this,
                clearBlockDefinitionSelection));
    }

    private void PublishViewSettingsChanged()
    {
        _viewSettingsChangedPublisher.Publish(new CadDocumentViewSettingsChangedMessage(this));
    }

    private CadRenderInvalidation CreateDocumentInvalidation(CadDocumentChangeSet changes)
    {
        return _documentInvalidation.CreateInvalidation(
            CadEditor.Document,
            changes,
            CreateDocumentInvalidationCalculator());
    }

    private CadRenderInvalidationCalculator CreateDocumentInvalidationCalculator()
    {
        // Document damage is in paper units, not the active model viewport's units.
        var style = new CadPreviewStyleService(CadEditor.Document, UserSettings,
            keepEntityStrokeWidthScreenConstant: ActiveLayoutId is null);
        return new(CadEditor.Document, CadEditor.Viewport,
            RenderSession.TargetWidth, RenderSession.TargetHeight,
            style.CreateEntityPreviewStyle, ActiveLayoutId, CadEditor.ActiveOwnerBlockId);
    }
}
