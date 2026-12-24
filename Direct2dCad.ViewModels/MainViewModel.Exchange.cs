using AvalonDock.Core;
using CommunityToolkit.Mvvm.Input;
using Direct2dCad.IO;
using Direct2dCad.IO.Dxf;
using Direct2dCad.Lang;
using Direct2dCad.ViewModels.Localization;
namespace Direct2dCad.ViewModels;

public partial class MainViewModel
{
    [RelayCommand]
    private async Task ImportDxfAsync()
    {
        var path = await _fileDialogService.OpenDxfFileAsync(); if (path is null) return;
        await ImportDxfFileAsync(path);
    }
    /// <summary>Imports <paramref name="path"/> as a new unsaved drawing, asking for its unit when the file does not say.</summary>
    public async Task ImportDxfFileAsync(string path)
    {
        try
        {
            var focus = _dockLayoutService.ActiveDockable; var storage = new CadDxfStorage(); CadDxfResult result;
            var revision = await Task.Run(() =>
            {
                if (new FileInfo(path).Length > storage.Limits.MaximumBytes) throw new InvalidDataException("DXF exceeds the file budget.");
                return CadFileRevision.Capture(path);
            });
            try { result = await OpenOperation.RunAsync(CadUiText.Get("ImportDxf"), ct => storage.ImportAsync(path, token: ct)); }
            catch (CadDxfUnitRequiredException)
            {
                var unit = await _dialogService.ChooseDxfSourceUnitAsync(); if (unit is null) return;
                await Task.Run(revision.Verify);
                result = await OpenOperation.RunAsync(CadUiText.Get("ImportDxf"), ct => storage.ImportAsync(path, unit, ct));
            }
            var changedFocus = !ReferenceEquals(focus, _dockLayoutService.ActiveDockable); var finalFocus = _dockLayoutService.ActiveDockable;
            var tab = _dockLayoutService.OpenOrActivateDocument(e => false, () => _editorTabFactory.Create(t => t.Load(result.Document, string.Empty)));
            if (changedFocus) _dockLayoutService.ActiveDockable = finalFocus; else CurrentEditorTabViewModel = tab;
            DocumentExplorer.RefreshDocuments(); OnFileOpened(path);
            _snackbarService.Enqueue(string.Format(CadUiText.Get("DxfImported"), result.Imported, result.Unsupported.Values.Sum()));
            if (result.Unsupported.Count > 0) _snackbarService.Enqueue(string.Join("; ", CadDxfReportText.Lines(result.Unsupported)));
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) { await CadErrorMessages.ShowAsync(_dialogService, CadFailedOperation.ImportDxf, ex); }
    }
}
