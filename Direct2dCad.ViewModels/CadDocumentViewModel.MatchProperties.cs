using System.Globalization;
using CommunityToolkit.Mvvm.Input;
using Direct2dCad.Commands;
using Direct2dCad.Db;
using Direct2dCad.Db.Cad;
using Direct2dCad.Db.Data.Entities;
using Direct2dCad.Db.Geometry;
using Direct2dCad.Editor;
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

    // Scanning a selection of 1M entities took about 25 ms and every drawing UX refresh asks again, so the answers are
    // kept until the document or the selection changes.
    private (CadEditor Editor, long DocumentVersion, long SelectionVersion, bool CanExplode, bool HasLocked)? _selectionScan;

    public bool CanExplodeSelection => CanEditDocument && ScanSelection().CanExplode;

    private (bool CanExplode, bool HasLocked) ScanSelection()
    {
        var editor = CadEditor;
        if (_selectionScan is { } scan && ReferenceEquals(scan.Editor, editor) && scan.SelectionVersion == editor.Selection.Version &&
            (scan.DocumentVersion == editor.DocumentChangeVersion ||
             unchecked(scan.DocumentVersion + 1) == editor.DocumentChangeVersion && KeepsLockAndExplodability(editor.LastDocumentChanges)))
        {
            _selectionScan = scan with { DocumentVersion = editor.DocumentChangeVersion };
            return (scan.CanExplode, scan.HasLocked);
        }

        var document = editor.Document;
        var canExplode = false;
        var hasLocked = false;
        foreach (var id in editor.Selection.EntityIds)
        {
            if (!document.TryGetEntity(id, out var entity) || entity is not { IsErased: false })
                continue;
            if (entity.IsLocked)
                hasLocked = true;
            else if (!canExplode && ExplodeEntitiesCommand.CanExplode(entity) && CadEntityAccessPolicy.IsEditable(document, entity))
                canExplode = true;
            if (canExplode && hasLocked)
                break;
        }
        _selectionScan = (editor, editor.DocumentChangeVersion, editor.Selection.Version, canExplode, hasLocked);
        return (canExplode, hasLocked);
    }

    // Only an entity created, erased, locked or moved to another layer, or a layer or structure change, can change
    // whether selected entities are locked or can be exploded; a style is just added or edited.
    private static bool KeepsLockAndExplodability(CadDocumentChangeSet changes)
    {
        const CadEntityChangeKind affecting =
            CadEntityChangeKind.Created | CadEntityChangeKind.Deleted | CadEntityChangeKind.Metadata | CadEntityChangeKind.Layer;
        if ((changes.TableChanges & ~CadDocumentTableChangeKind.Styles) != CadDocumentTableChangeKind.None ||
            changes.AffectsDocumentStructure)
        {
            return false;
        }
        foreach (var change in changes.EntityChanges)
        {
            if ((change.Kind & affecting) != 0)
                return false;
        }
        return true;
    }

    private void BeginMatchPropertiesInteraction(CadCanvasToolMode mode)
    {
        _matchSourceEntityId = null;
        if (mode != CadCanvasToolMode.MatchProperties)
            return;

        if (CadEditor.Selection.EntityIds.Count == 1)
        {
            var id = CadEditor.Selection.EntityIds.First();
            if (CadEditor.Document.TryGetEntity(id, out var entity) && entity is { IsErased: false })
            {
                _matchSourceEntityId = id;
                NotifyMatchSourceLayerKept(entity);
            }
        }
    }

    // A source on a locked or frozen layer is only read, but nothing can be moved onto its layer: MatchPropertiesCommand
    // then leaves every target on its own layer and copies the rest. Say so once, when the source is chosen.
    private void NotifyMatchSourceLayerKept(Db.Data.Entities.CadEntity source)
    {
        if (CadEntityAccessPolicy.CanAddToLayer(CadEditor.Document, source.LayerId) ||
            !CadEditor.Document.TryGetLayer(source.LayerId, out var layer) || layer is null)
        {
            return;
        }

        _snackbarService.Enqueue(
            string.Format(CultureInfo.CurrentCulture, CadUiText.Get("MatchSourceLayerLockedFormat"), layer.Name),
            level: CadMessageLevel.Information);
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
                NotifyMatchSourceLayerKept(CadEditor.Document.GetEntity(id));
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

    public (int ExplodedCount, int CreatedCount) ExplodeSelection() => ExplodeSelection(ShowInSnackbar);

    // The toolbar and menus report in the snackbar; the command line reports in its own output instead.
    private void ShowInSnackbar(string message, CadMessageLevel level) => _snackbarService.Enqueue(message, level: level);

    private (int ExplodedCount, int CreatedCount) ExplodeSelection(Action<string, CadMessageLevel> report)
    {
        if (!CanEditDocument)
        {
            report(CadUiText.Get(LangKeys.CompatibilityReadOnly), CadMessageLevel.Warning);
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
            report(CadUiText.Get("NothingToExplode"), CadMessageLevel.Information);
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
            report(message, CadMessageLevel.Information);
            return (command.ExplodedEntityIds.Count, command.CreatedEntityIds.Count);
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or NotSupportedException)
        {
            // Like the other edit tools: a localized headline, with the command's own text as the detail.
            ReportEditError(ex, ExplodeFailureMessage(ex));
            report(StepInputError, CadMessageLevel.Error);
            return (0, 0);
        }
    }

    private static string ExplodeFailureMessage(Exception ex) => CadUiText.Get(
        ex.Message.Contains("non-uniformly scaled", StringComparison.OrdinalIgnoreCase) ? "ExplodeNonUniformBlock"
        : ex.Message.Contains("mirrored block", StringComparison.OrdinalIgnoreCase) ? "ExplodeMirroredBlock"
        : "ExplodeFailed");

    public PurgeDocumentCommand? PurgeUnused() => PurgeUnused(ShowInSnackbar);

    private PurgeDocumentCommand? PurgeUnused(Action<string, CadMessageLevel> report)
    {
        if (!CanEditDocument)
        {
            report(CadUiText.Get(LangKeys.CompatibilityReadOnly), CadMessageLevel.Warning);
            return null;
        }

        // Asked again on redo: the edited block, current layer and drawing defaults can change after an undo.
        var command = CadEditor.PurgeUnused(() => new PurgeProtection(
            EditingBlockId ?? (CadCanvasToolMode == CadCanvasToolMode.InsertBlock ? _insertBlockDefinitionId : null),
            DrawingLayerId,
            // The drawing defaults point at fill and text styles that stay unused until something is drawn.
            DrawingDefaults.StyleIds));
        if (command.TotalPurgedCount == 0)
        {
            report(CadUiText.Get("NothingToPurge"), CadMessageLevel.Information);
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
        report(message, CadMessageLevel.Information);
        return command;
    }

    public bool HasLockedSelectedEntities => CanEditDocument && ScanSelection().HasLocked;

    // The lock command refuses to lock an entity on a locked or frozen layer; unlocking is always possible.
    internal static bool CanChangeEntityLock(CadDocument document, CadEntity entity) =>
        !document.IsReadOnly && !entity.IsErased &&
        (entity.IsLocked ||
         document.TryGetLayer(entity.LayerId, out var layer) && layer is { IsLocked: false, IsFrozen: false });

    // LOCK and UNLOCK: one undo step. Locking leaves out entities on locked or frozen layers and says how many.
    private (bool Succeeded, string Message) SetSelectionLocked(bool isLocked)
    {
        if (!CanEditDocument)
            return (false, CadUiText.Get(LangKeys.CompatibilityReadOnly));

        var document = CadEditor.Document;
        var selected = 0;
        var skipped = 0;
        var changed = new List<EntityId>();
        foreach (var id in CadEditor.Selection.EntityIds)
        {
            if (!document.TryGetEntity(id, out var entity) || entity is not { IsErased: false })
                continue;
            selected++;
            if (entity.IsLocked == isLocked)
                continue;
            if (CanChangeEntityLock(document, entity))
                changed.Add(id);
            else
                skipped++;
        }

        if (selected == 0)
            return (false, CadUiText.Get(LangKeys.L10nTerminalNothingSelected));
        if (changed.Count == 0)
            return (false, CadUiText.Get(skipped > 0 ? LangKeys.LockOnLockedLayer
                : isLocked ? LangKeys.L10nTerminalAlreadyLocked : LangKeys.L10nTerminalAlreadyUnlocked));

        try
        {
            CadEditor.SetEntityLocked(changed, isLocked);
        }
        catch (InvalidOperationException ex)
        {
            return (false, ex.Message);
        }
        RaiseInteractionStateChanged();
        RequestRender();
        var message = !isLocked ? CadUiText.Format(LangKeys.L10nTerminalUnlockedFormat, changed.Count)
            : skipped > 0 ? CadUiText.Format(LangKeys.L10nTerminalLockedSkippedFormat, changed.Count, skipped)
            : CadUiText.Format(LangKeys.L10nTerminalLockedFormat, changed.Count);
        PublishInteractionActivity(message);
        return (true, message);
    }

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
