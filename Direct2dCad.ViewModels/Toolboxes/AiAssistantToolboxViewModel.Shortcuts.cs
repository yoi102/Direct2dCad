using Direct2dCad.ViewModels.Services.Input;

namespace Direct2dCad.ViewModels.Toolboxes;

public partial class AiAssistantToolboxViewModel
{
    /// <summary>The prompt gestures of both hosts; returns whether the key was consumed.</summary>
    /// <param name="isRepeat">The key is auto-repeating. A held Enter never sends again.</param>
    /// <param name="clipboardHasAttachment">The host's clipboard probe for an image or files.</param>
    public bool HandlePromptShortcut(CadShortcutAction action, bool isRepeat, Func<bool> clipboardHasAttachment)
    {
        ArgumentNullException.ThrowIfNull(clipboardHasAttachment);
        switch (action)
        {
            case CadShortcutAction.PasteAttachment:
                // Without an attachment (or while busy) the editor pastes clipboard text as usual.
                if (!PasteFileCommand.CanExecute(null) || !clipboardHasAttachment()) return false;
                PasteFileCommand.Execute(null);
                return true;
            case CadShortcutAction.SendPrompt:
                // A disabled send still owns this gesture, so it cannot confirm a drawing underneath.
                if (!isRepeat && SendCommand.CanExecute(null)) SendCommand.Execute(null);
                return true;
            case CadShortcutAction.Cancel:
                // Escape stops a running request; otherwise it cancels the CAD interaction as anywhere else.
                if (isRepeat || !StopCommand.CanExecute(null)) return false;
                StopCommand.Execute(null);
                return true;
            default:
                return false;
        }
    }
}
