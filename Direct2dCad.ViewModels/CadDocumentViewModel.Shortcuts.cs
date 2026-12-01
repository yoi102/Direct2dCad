using Direct2dCad.Db.Cad.Settings;
using Direct2dCad.ViewModels.Enums;
using Direct2dCad.ViewModels.Services.Input;

namespace Direct2dCad.ViewModels;

/// <summary>What a host does after <see cref="CadDocumentViewModel.HandleDynamicInputShortcut"/> decided on a key.</summary>
public enum CadDynamicInputKeyOutcome
{
    /// <summary>The key is not a dynamic-input gesture here; let it continue to the canvas or the window.</summary>
    NotHandled,
    /// <summary>Consumed; nothing more for the host to do.</summary>
    Handled,
    /// <summary>The input was submitted; return focus to the canvas.</summary>
    FocusCanvas,
    /// <summary>Cancel the interaction through the canvas (so it can end its own gesture) and focus it.</summary>
    CancelInteraction,
    /// <summary>Focus the next or previous field, see <see cref="CadDocumentViewModel.NextDynamicInputField"/>.</summary>
    NextField,
    PreviousField
}

public partial class CadDocumentViewModel
{
    private CadGridType _lastVisibleGridType = CadGridType.Lines;

    /// <summary>
    /// The canvas gestures of both hosts. The host translates its key to <paramref name="action"/>, handles its own
    /// popups (the radial menu) first and applies the returned capture and cursor request.
    /// <see cref="CadCanvasInteractionResult.Handled"/> says whether the key was consumed; an unhandled Tab, for
    /// example, moves keyboard focus out of the canvas.
    /// </summary>
    /// <param name="isRepeat">The key is auto-repeating. A held Enter or Escape never confirms or cancels again.</param>
    /// <param name="endPointerGesture">The host's capture cleanup, run before Escape cancels the interaction.</param>
    public CadCanvasInteractionResult HandleShortcut(CadShortcutAction action, bool isRepeat, Action? endPointerGesture = null) =>
        HandleShortcut(new CadShortcut(CadShortcutScope.Canvas, action, CadKey.None), isRepeat, endPointerGesture);

    /// <summary>Executes a resolved canvas <see cref="CadShortcut"/>, including tool-mode activation and drafting-aid toggles.</summary>
    public CadCanvasInteractionResult HandleShortcut(CadShortcut shortcut, bool isRepeat, Action? endPointerGesture = null)
    {
        ArgumentNullException.ThrowIfNull(shortcut);
        switch (shortcut.Action)
        {
            case CadShortcutAction.Cancel:
                return isRepeat ? CadCanvasInteractionResult.HandledOnly : CancelInteraction(endPointerGesture);
            case CadShortcutAction.Confirm:
                // The canvas owns Enter even with nothing to confirm, so it cannot activate a control behind it.
                if (isRepeat) return CadCanvasInteractionResult.HandledOnly;
                if (TryConfirmInteraction(out var confirmed)) return confirmed with { Handled = true };
                return TryRepeatLastTool(out var repeated) ? repeated : CadCanvasInteractionResult.HandledOnly;
            case CadShortcutAction.ZoomIn:
                return ZoomByFactor(KeyboardZoomFactor);
            case CadShortcutAction.ZoomOut:
                return ZoomByFactor(1.0 / KeyboardZoomFactor);
            case CadShortcutAction.ZoomSelection:
                if (isRepeat) return CadCanvasInteractionResult.HandledOnly;
                return ZoomToSelection() is { Handled: true } zoomed ? zoomed : CadCanvasInteractionResult.HandledOnly;
            case CadShortcutAction.PreviousPoint:
                return UndoCurrentDrawingStep();
            case CadShortcutAction.Reselect:
                // R is only a gesture while a curve edit, transform, measure, or match tool is active.
                if (!IsCurveEditTool && !IsTransformTool && !IsMeasureTool && !IsMatchPropertiesTool) return CadCanvasInteractionResult.NotHandled;
                ReselectEditObjectsCommand.Execute(null);
                return CadCanvasInteractionResult.HandledOnly;
            case CadShortcutAction.Delete:
                return DeleteSelection();
            case CadShortcutAction.NextSelection or CadShortcutAction.PreviousSelection:
                // Unhandled when there is nothing to cycle, so Tab still leaves the canvas.
                return CycleSelection(shortcut.Action == CadShortcutAction.PreviousSelection);
            case CadShortcutAction.SelectAll:
                return SelectAllEntities();
            case CadShortcutAction.ClearSelection:
                return ClearSelection();
            case CadShortcutAction.Undo:
                Undo();
                return CadCanvasInteractionResult.HandledOnly;
            case CadShortcutAction.Redo:
                Redo();
                return CadCanvasInteractionResult.HandledOnly;
            case CadShortcutAction.Copy:
                CopySelection();
                return CadCanvasInteractionResult.HandledOnly;
            case CadShortcutAction.Cut:
                if (CopySelection() is not null) DeleteSelection();
                return CadCanvasInteractionResult.HandledOnly;
            case CadShortcutAction.Paste:
                return BeginClipboardPastePreview();
            case CadShortcutAction.FitToWindow:
                if (!isRepeat) FitToWindow();
                return CadCanvasInteractionResult.HandledOnly;
            case CadShortcutAction.ToggleObjectSnap:
                if (!isRepeat && CanEditDocument) IsObjectSnapEnabled = !IsObjectSnapEnabled;
                return CadCanvasInteractionResult.HandledOnly;
            case CadShortcutAction.ToggleGridDisplay:
                if (!isRepeat && CanEditDocument) ToggleGridDisplay();
                return CadCanvasInteractionResult.HandledOnly;
            case CadShortcutAction.ToggleOrtho:
                if (!isRepeat && CanEditDocument) IsOrthoEnabled = !IsOrthoEnabled;
                return CadCanvasInteractionResult.HandledOnly;
            case CadShortcutAction.ToggleGridSnap:
                if (!isRepeat && CanEditDocument) IsGridSnapEnabled = !IsGridSnapEnabled;
                return CadCanvasInteractionResult.HandledOnly;
            case CadShortcutAction.TogglePolar:
                if (!isRepeat && CanEditDocument) IsPolarEnabled = !IsPolarEnabled;
                return CadCanvasInteractionResult.HandledOnly;
            case CadShortcutAction.ActivateToolMode:
                if (string.IsNullOrWhiteSpace(shortcut.ToolMode) ||
                    !Enum.TryParse<CadCanvasToolMode>(shortcut.ToolMode, out var mode))
                    return CadCanvasInteractionResult.NotHandled;
                if (isRepeat)
                    return CadCanvasInteractionResult.HandledOnly;
                if (!CanEditDocument && mode is not (CadCanvasToolMode.Select or CadCanvasToolMode.Measure))
                    return CadCanvasInteractionResult.HandledOnly;
                endPointerGesture?.Invoke();
                return SetToolMode(mode);
            default:
                return CadCanvasInteractionResult.NotHandled;
        }
    }

    public void ToggleGridDisplay()
    {
        if (!CanEditDocument)
            return;

        var current = CadEditor.Document.ViewSettings.Grid.Type;
        if (current != CadGridType.None)
        {
            _lastVisibleGridType = current;
            CadEditor.SetGridType(CadGridType.None);
        }
        else
        {
            CadEditor.SetGridType(_lastVisibleGridType == CadGridType.None ? CadGridType.Lines : _lastVisibleGridType);
        }
    }

    /// <summary>Escape: first releases dynamic-input locks, then ends the host gesture and cancels the interaction.</summary>
    public CadCanvasInteractionResult CancelInteraction(Action? endPointerGesture = null)
    {
        if (TryClearDynamicInputLocks()) return CadCanvasInteractionResult.HandledOnly;
        endPointerGesture?.Invoke();
        return Escape();
    }

    /// <summary>
    /// Enter's confirmation: completes the drawing, grip edit or paste placement in progress. Returns
    /// <see langword="false"/> when there is nothing to confirm; invalid or incomplete input still owns the
    /// confirmation and shows its prompt.
    /// </summary>
    public bool TryConfirmInteraction(out CadCanvasInteractionResult result)
    {
        result = CadCanvasInteractionResult.NotHandled;
        if ((!CanEditDocument && !IsMeasureTool) || !HasActiveDrawingTool && !IsGripEditing && !IsPastePreviewActive) return false;
        result = CompleteCurrentDrawing();
        return true;
    }

    /// <summary>
    /// The dynamic-input gestures of both hosts, checked before the canvas sees the key.
    /// </summary>
    /// <param name="isInputVisible">The host currently shows the dynamic-input fields.</param>
    /// <param name="isInputFocused">Keyboard focus is in one of those fields.</param>
    public CadDynamicInputKeyOutcome HandleDynamicInputShortcut(CadShortcutAction action, bool isRepeat,
        bool isInputVisible, bool isInputFocused)
    {
        if (action == CadShortcutAction.NextSnapCandidate)
        {
            if (!HasSnapCandidates) return CadDynamicInputKeyOutcome.NotHandled;
            CycleSnapCandidateCommand.Execute(null);
            return CadDynamicInputKeyOutcome.Handled;
        }
        if (action is CadShortcutAction.ToggleObjectSnap or CadShortcutAction.ToggleGridDisplay or
            CadShortcutAction.ToggleOrtho or CadShortcutAction.ToggleGridSnap or CadShortcutAction.TogglePolar)
        {
            HandleShortcut(action, isRepeat);
            return CadDynamicInputKeyOutcome.Handled;
        }
        if (!HasDynamicInput || !isInputVisible) return CadDynamicInputKeyOutcome.NotHandled;
        return action switch
        {
            CadShortcutAction.NextField => CadDynamicInputKeyOutcome.NextField,
            CadShortcutAction.PreviousField => CadDynamicInputKeyOutcome.PreviousField,
            CadShortcutAction.Confirm when isInputFocused => !isRepeat && SubmitDynamicInput()
                ? CadDynamicInputKeyOutcome.FocusCanvas : CadDynamicInputKeyOutcome.Handled,
            CadShortcutAction.Cancel when isInputFocused => isRepeat
                ? CadDynamicInputKeyOutcome.Handled : CadDynamicInputKeyOutcome.CancelInteraction,
            _ => CadDynamicInputKeyOutcome.NotHandled,
        };
    }

    /// <summary>The field Tab / Shift+Tab focuses; with no field focused, the first or the last one.</summary>
    public static int NextDynamicInputField(int focusedIndex, int count, bool backwards)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(count);
        if (focusedIndex < 0 || focusedIndex >= count) return backwards ? count - 1 : 0;
        return (focusedIndex + (backwards ? count - 1 : 1)) % count;
    }
}
