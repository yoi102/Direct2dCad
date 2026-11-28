using Direct2dCad.ViewModels.Services.Input;

namespace Direct2dCad.ViewModels.Toolboxes;

/// <summary>What a host does after <see cref="CommandLineToolboxViewModel.HandleShortcut"/> handled a key.</summary>
public enum CadTerminalKeyOutcome
{
    /// <summary>Not a terminal gesture here; let the editor or the window have the key.</summary>
    NotHandled,
    /// <summary>Consumed; nothing more for the host to do.</summary>
    Handled,
    /// <summary>The command text changed; put the caret at its end.</summary>
    CaretToEnd,
    /// <summary>The selected suggestion changed; bring it into view and put the caret at the end.</summary>
    SuggestionMoved
}

public partial class CommandLineToolboxViewModel
{
    /// <summary>The command-input gestures of both hosts.</summary>
    /// <param name="isRepeat">The key is auto-repeating. A held Enter or Escape never submits or cancels again.</param>
    public CadTerminalKeyOutcome HandleShortcut(CadShortcutAction action, bool isRepeat)
    {
        if (isRepeat && action is CadShortcutAction.Confirm or CadShortcutAction.Cancel) return CadTerminalKeyOutcome.Handled;
        switch (action)
        {
            case CadShortcutAction.Confirm:
                // Only an explicitly selected suggestion is accepted; otherwise Enter runs the typed text.
                if (SelectedSuggestion is not null && AcceptSelectedSuggestion()) return CadTerminalKeyOutcome.CaretToEnd;
                SubmitCommandInput();
                return CadTerminalKeyOutcome.Handled;
            case CadShortcutAction.SuggestionUp or CadShortcutAction.SuggestionDown:
                var down = action == CadShortcutAction.SuggestionDown;
                if (HasSuggestions && !IsNavigatingHistory)
                {
                    if (down) SelectNextSuggestion(); else SelectPreviousSuggestion();
                    return CadTerminalKeyOutcome.SuggestionMoved;
                }
                if (down) ShowNextCommand(); else ShowPreviousCommand();
                return CadTerminalKeyOutcome.CaretToEnd;
            case CadShortcutAction.Complete:
                if (!HasSuggestions) return CadTerminalKeyOutcome.NotHandled; // Normal focus navigation when there is nothing to complete.
                CompleteCommand();
                return CadTerminalKeyOutcome.CaretToEnd;
            case CadShortcutAction.Cancel:
                if (HasSuggestions) DismissSuggestions();
                else if (IsCommandExecuting) CancelCurrentCommand(preserveDraft: true);
                else return CadTerminalKeyOutcome.NotHandled; // The window cancels the CAD interaction and returns focus to its canvas.
                return CadTerminalKeyOutcome.Handled;
            default:
                return CadTerminalKeyOutcome.NotHandled;
        }
    }
}
