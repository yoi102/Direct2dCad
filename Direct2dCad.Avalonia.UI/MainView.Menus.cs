using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using CommunityToolkit.Mvvm.Input;
using Direct2dCad.Avalonia.Services;
using Direct2dCad.ViewModels;

namespace Direct2dCad.Avalonia;

public partial class MainView
{
    private void ApplicationIconClicked(object? sender, RoutedEventArgs e) => ShowApplicationMenu();
    private void ApplicationIconContextRequested(object? sender, ContextRequestedEventArgs e)
    {
        ShowApplicationMenu();
        e.Handled = true;
    }

    private void ShowApplicationMenu()
    {
        if (_hostOptions.ShowApplicationMenu is not null)
        {
            var screen = ApplicationIconButton.PointToScreen(new Point(0, ApplicationIconButton.Bounds.Height));
            _hostOptions.ShowApplicationMenu(new Point(screen.X, screen.Y));
        }
    }

    private ContextMenu CreateDocumentMenu(EditorTabViewModel document)
    {
        var menu = new ContextMenu();
        MenuItem Item(string key, System.Windows.Input.ICommand command, object? parameter = null)
        {
            var item = new MenuItem { Command = command, CommandParameter = parameter };
            Loc.Track(item, MenuItem.HeaderProperty, key);
            menu.Items.Add(item);
            return item;
        }
        var save = Item("Save", document.SaveFileCommand);
        var saveAs = Item("SaveAs", document.SaveAsFileCommand);
        var folder = Item("OpenContainingFolder", _model.OpenFileFolderCommand, document.CurrentFilePath);
        menu.Items.Add(new Separator());
        var close = Item("Close", _model.CloseEditorDocumentCommand, document);
        Item("CloseOtherDocuments", _model.CloseOtherEditorDocumentsCommand, document);
        Item("CloseAllDocuments", _model.CloseAllEditorDocumentsCommand);
        menu.Opening += (_, _) =>
        {
            _model.ActivateEditorDocumentCommand.Execute(document);
            folder.CommandParameter = document.CurrentFilePath;
            save.InputGesture = AvaloniaShortcuts.ToKeyGesture(Direct2dCad.ViewModels.Services.Input.CadShortcuts.FindById("app.Save"));
            saveAs.InputGesture = AvaloniaShortcuts.ToKeyGesture(Direct2dCad.ViewModels.Services.Input.CadShortcuts.FindById("app.SaveAs"));
            close.InputGesture = AvaloniaShortcuts.ToKeyGesture(Direct2dCad.ViewModels.Services.Input.CadShortcuts.FindById("app.CloseDocument"));
            foreach (var item in menu.Items.OfType<MenuItem>())
                if (item.Command is IRelayCommand relay) relay.NotifyCanExecuteChanged();
        };
        return menu;
    }
}
