using CommunityToolkit.Mvvm.Input;

namespace Direct2dCad.ViewModels;

public partial class EditorTabViewModel
{
    public bool CanExplodeSelection => CadDocumentViewModel.CanExplodeSelection;

    public bool CanPurgeUnused => CadDocumentViewModel.CanEditDocument;

    [RelayCommand(CanExecute = nameof(CanExplodeSelection))]
    private void ExplodeSelection() => CadDocumentViewModel.ExplodeSelection();

    [RelayCommand(CanExecute = nameof(CanPurgeUnused))]
    private void PurgeUnused() => CadDocumentViewModel.PurgeUnused();

    private void NotifyExplodePurgeCommands()
    {
        OnPropertyChanged(nameof(CanExplodeSelection));
        OnPropertyChanged(nameof(CanPurgeUnused));
        ExplodeSelectionCommand.NotifyCanExecuteChanged();
        PurgeUnusedCommand.NotifyCanExecuteChanged();
    }
}
