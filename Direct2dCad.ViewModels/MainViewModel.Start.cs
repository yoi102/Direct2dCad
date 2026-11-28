using AvalonDock.Core;
using Direct2dCad.Lang;
using Direct2dCad.ViewModels.Start;

namespace Direct2dCad.ViewModels;

/// <summary>Opening files that come from outside the dialogs: the command line, drag and drop, the welcome page.</summary>
public partial class MainViewModel
{
    /// <summary>Raised with the full path of each drawing opened, or DXF file imported, by the user.</summary>
    public event EventHandler<string>? FileOpened;

    /// <summary>Opens each fully qualified drawing or DXF path in turn; any other path is ignored.</summary>
    public async Task OpenFilesAsync(IEnumerable<string> paths)
    {
        ArgumentNullException.ThrowIfNull(paths);
        foreach (var path in paths.ToArray())
            await OpenFileAtAsync(path);
    }

    /// <summary>Opens a drawing, or imports a DXF file through the usual flow (with its unit question).</summary>
    public Task OpenFileAtAsync(string path)
    {
        if (!CadStartFiles.IsOpenablePath(path))
            return Task.CompletedTask;
        var fullPath = Path.GetFullPath(path.Trim());
        return CadStartFiles.GetKind(fullPath) == CadStartFileKind.Dxf
            ? ImportDxfFileAsync(fullPath)
            : OpenDrawingFileAsync(fullPath);
    }

    /// <summary>Opens the built-in sample in a new tab, unsaved like any new drawing.</summary>
    public EditorTabViewModel OpenSampleDrawing()
    {
        var document = CadSampleDrawing.Create(CadUiText.Get("StartSampleDrawingName"));
        var tab = _dockLayoutService.OpenOrActivateDocument(e => false,
            () => _editorTabFactory.Create(newTab => newTab.Load(document, string.Empty)));
        CurrentEditorTabViewModel = tab;
        DocumentExplorer.RefreshDocuments();
        return tab;
    }

    private void OnFileOpened(string path) => FileOpened?.Invoke(this, path);
}
