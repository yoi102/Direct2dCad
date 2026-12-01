using System.Globalization;
using CommunityToolkit.Mvvm.Input;
using Direct2dCad.Commands;
using Direct2dCad.Db;
using Direct2dCad.Db.Cad;
using Direct2dCad.Db.Geometry;
using Direct2dCad.Lang;
using Direct2dCad.Rendering.Transient;
using Direct2dCad.ViewModels.Enums;
using Direct2dCad.ViewModels.Services.Platform.Notifications;

namespace Direct2dCad.ViewModels;

public partial class CadDocumentViewModel
{
    private EntityId? _matchSourceEntityId;

    public bool IsMatchPropertiesTool => CadCanvasToolMode == CadCanvasToolMode.MatchProperties;

    private string MatchPropertiesInstruction =>
        CadUiText.Get(_matchSourceEntityId is null ? "MatchSelectSource" : "MatchSelectTarget");

    private string MatchPropertiesPrompt =>
        CadUiText.Get("MatchProperties") + ": " + MatchPropertiesInstruction;

    public bool CanExplodeSelection =>
        CanEditDocument &&
        CadEditor.Selection.EntityIds.Any(id =>
            CadEditor.Document.TryGetEntity(id, out var entity) &&
            entity is { IsErased: false } &&
            ExplodeEntitiesCommand.CanExplode(entity) &&
            CadEntityAccessPolicy.IsEditable(CadEditor.Document, entity));

    private void BeginMatchPropertiesInteraction(CadCanvasToolMode mode)
    {
        _matchSourceEntityId = null;
        if (mode != CadCanvasToolMode.MatchProperties)
            return;

        if (CadEditor.Selection.EntityIds.Count == 1)
        {
            var id = CadEditor.Selection.EntityIds.First();
            if (CadEditor.Document.TryGetEntity(id, out var entity) && entity is { IsErased: false })
                _matchSourceEntityId = id;
        }
    }

    private void ClearMatchPropertiesInteraction() => _matchSourceEntityId = null;

    private bool PruneMatchPropertiesSource()
    {
        if (!IsMatchPropertiesTool || _matchSourceEntityId is not { } id)
            return false;
        if (CadEditor.Document.TryGetEntity(id, out var entity) && entity is { IsErased: false })
            return false;
        _matchSourceEntityId = null;
        return true;
    }

    private bool HandleMatchPropertiesPoint(CadPointD world)
    {
        if (!IsMatchPropertiesTool)
            return false;

        try
        {
            var hit = PickMatchEntity(world, requireEditable: _matchSourceEntityId is not null);
            if (hit is not { } id)
            {
                StepInputError = MatchPropertiesInstruction;
                NotifyDrawingUx();
                return false;
            }

            if (_matchSourceEntityId is null)
            {
                _matchSourceEntityId = id;
                CadEditor.Selection.Replace([id]);
                StepInputError = "";
                NotifyDrawingUx();
                RequestOverlayRender(updateHandleScene: true);
                return true;
            }

            if (id.Equals(_matchSourceEntityId.Value))
                return true;

            CadEditor.MatchProperties(_matchSourceEntityId.Value, [id]);
            StepInputError = "";
            NotifyDrawingUx();
            RequestOverlayRender(updateHandleScene: true);
            return true;
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or NotSupportedException)
        {
            ReportEditError(ex);
            return false;
        }
    }

    private bool CompleteMatchPropertiesInteraction()
    {
        if (!IsMatchPropertiesTool)
            return false;
        SetToolMode(CadCanvasToolMode.Select);
        return true;
    }

    private EntityId? PickMatchEntity(CadPointD world, bool requireEditable)
    {
        var document = CadEditor.Document;
        var tolerance = 8 / Math.Max(InteractionZoom, 1e-9);
        var bounds = CadRectD.FromCenter(world, tolerance * 2, tolerance * 2);
        return _entityBoundsQuery(CadEditor.ActiveOwnerBlockId, bounds)
            .Select(document.GetEntity)
            .Where(e => !e.IsErased && CanSelectEntity(e) &&
                        (!requireEditable || CadEntityAccessPolicy.IsEditable(document, e)))
            .OrderByDescending(e => document.DocumentSettings.LayerDrawingPriority.GetPriority(e.LayerId))
            .ThenByDescending(e => e.ZIndex)
            .ThenByDescending(e => document.GetEntityInsertionIndex(e.Id))
            .FirstOrDefault(e => Direct2dCad.HitTesting.CadEntityHitTester.HitTestEdge(document, e, world, tolerance, CreateHitTestOptions(), out _))?.Id;
    }

    private void AddMatchPropertiesPreview(List<CadTransientItem> items)
    {
        if (!IsMatchPropertiesTool)
            return;

        if (_matchSourceEntityId is { } sourceId &&
            CadEditor.Document.TryGetEntity(sourceId, out var source) &&
            source is { IsErased: false })
        {
            items.Add(new CadTransientEntityReference(sourceId, default, EditSourceStyle, UseSourceAppearance: false));
        }

        if (_currentMousePoint is not null &&
            PickMatchEntity(ScreenToWorld(_currentMousePoint.Value), requireEditable: _matchSourceEntityId is not null) is { } hovered &&
            hovered != _matchSourceEntityId)
        {
            var style = _matchSourceEntityId is null ? EditSourceStyle : EditResultStyle;
            items.Add(new CadTransientEntityReference(hovered, default, style, UseSourceAppearance: false));
        }
    }

    public (int ExplodedCount, int CreatedCount) ExplodeSelection()
    {
        if (!CanEditDocument)
        {
            _snackbarService.Enqueue(CadUiText.Get(LangKeys.CompatibilityReadOnly), level: CadMessageLevel.Warning);
            return (0, 0);
        }

        var targets = CadEditor.Selection.EntityIds
            .Where(id => CadEditor.Document.TryGetEntity(id, out var e) &&
                         e is { IsErased: false } &&
                         ExplodeEntitiesCommand.CanExplode(e) &&
                         CadEntityAccessPolicy.IsEditable(CadEditor.Document, e))
            .ToArray();

        if (targets.Length == 0)
        {
            _snackbarService.Enqueue(CadUiText.Get("NothingToExplode"), level: CadMessageLevel.Information);
            return (0, 0);
        }

        try
        {
            var command = CadEditor.ExplodeEntities(targets);
            CadEditor.Selection.Replace(command.CreatedEntityIds);
            RaiseInteractionStateChanged();
            RequestRender();
            var message = string.Format(
                CultureInfo.CurrentCulture,
                CadUiText.Get("ExplodedFormat"),
                command.ExplodedEntityIds.Count,
                command.CreatedEntityIds.Count);
            PublishInteractionActivity(message);
            _snackbarService.Enqueue(message);
            return (command.ExplodedEntityIds.Count, command.CreatedEntityIds.Count);
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or NotSupportedException)
        {
            _snackbarService.Enqueue(ex.Message, level: CadMessageLevel.Error);
            return (0, 0);
        }
    }

    public PurgeDocumentCommand? PurgeUnused()
    {
        if (!CanEditDocument)
        {
            _snackbarService.Enqueue(CadUiText.Get(LangKeys.CompatibilityReadOnly), level: CadMessageLevel.Warning);
            return null;
        }

        var command = CadEditor.PurgeUnused(
            protectedBlockId: EditingBlockId ?? (CadCanvasToolMode == CadCanvasToolMode.InsertBlock ? _insertBlockDefinitionId : null),
            protectedLayerId: DrawingLayerId,
            // The drawing defaults point at fill and text styles that stay unused until something is drawn.
            protectedStyleIds: DrawingDefaults.StyleIds);
        if (command.TotalPurgedCount == 0)
        {
            _snackbarService.Enqueue(CadUiText.Get("NothingToPurge"), level: CadMessageLevel.Information);
            return command;
        }

        RaiseInteractionStateChanged();
        RequestRender();
        var message = string.Format(
            CultureInfo.CurrentCulture,
            CadUiText.Get("PurgedFormat"),
            command.TotalPurgedCount,
            command.PurgedBlockCount,
            command.PurgedLayerCount,
            command.PurgedStyleCount,
            command.PurgedHatchPatternCount,
            command.PurgedLineTypeCount);
        PublishInteractionActivity(message);
        _snackbarService.Enqueue(message);
        return command;
    }

    public bool HasLockedSelectedEntities =>
        CanEditDocument &&
        CadEditor.Selection.EntityIds.Any(id =>
            CadEditor.Document.TryGetEntity(id, out var entity) &&
            entity is { IsErased: false, IsLocked: true });

    [RelayCommand(CanExecute = nameof(HasLockedSelectedEntities))]
    private void UnlockSelectedEntities()
    {
        if (!CanEditDocument)
            return;

        var lockedIds = CadEditor.Selection.EntityIds
            .Where(id => CadEditor.Document.TryGetEntity(id, out var entity) && entity is { IsErased: false, IsLocked: true })
            .ToArray();
        if (lockedIds.Length == 0)
            return;

        CadEditor.DocumentCommands.Execute(new SetEntityLockedCommand(lockedIds, false));

        RaiseInteractionStateChanged();
        RequestRender();
    }

    public bool TryBeginBlockInsertionByName(string blockName)
    {
        if (string.IsNullOrWhiteSpace(blockName))
            return false;
        var trimmed = blockName.Trim();
        var definition = CadEditor.Document.Blocks.Values.FirstOrDefault(b =>
            !b.IsSystem && string.Equals(b.Name, trimmed, StringComparison.OrdinalIgnoreCase));
        if (definition is null)
            return false;
        return BeginBlockInsertion(definition.Id).Handled;
    }
}
