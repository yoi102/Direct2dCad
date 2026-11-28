using Direct2dCad.Lang;
using Direct2dCad.ViewModels.Localization;

namespace Direct2dCad.ViewModels;

public partial class EditorTabViewModel
{
    /// <summary>"Undo Add Arc": the menu tooltip names what Undo reverts, in the UI language.</summary>
    public string UndoToolTip => CadCommandDisplayNames.Undo(CadDocumentViewModel.CadEditor.DocumentCommands.NextUndoName);

    /// <summary>"Redo Add Arc", or "Nothing to redo".</summary>
    public string RedoToolTip => CadCommandDisplayNames.Redo(CadDocumentViewModel.CadEditor.DocumentCommands.NextRedoName);

    private void InitializeLocalizedText()
    {
        // Every history change notifies the undo and redo commands, so their names follow it.
        UndoCommand.CanExecuteChanged += (_, _) => OnPropertyChanged(nameof(UndoToolTip));
        RedoCommand.CanExecuteChanged += (_, _) => OnPropertyChanged(nameof(RedoToolTip));
        CadUiText.Track(this, static tab => tab.RefreshLocalizedText());
    }

    /// <summary>Re-reads the text this tab builds from resources after the UI language changes.</summary>
    internal void RefreshLocalizedText()
    {
        if (_disposed) return;
        RefreshBooleanAvailability();
        CadDocumentViewModel.RefreshLocalizedText();
        OnPropertyChanged(nameof(UndoToolTip));
        OnPropertyChanged(nameof(RedoToolTip));
    }
}
