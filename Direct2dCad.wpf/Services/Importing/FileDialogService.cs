using Direct2dCad.ViewModels.Services.Platform;
using Microsoft.Win32;

namespace Direct2dCad.wpf.Services.Importing;

internal class FileDialogService : IFileDialogService
{
    public string? OpenDxfFile()
    {
        var dialog = new OpenFileDialog { Filter = CadFileDialogFilters.ToWpfFilter(CadFileDialogFilters.Dxf), DefaultExt = ".dxf" };
        return dialog.ShowDialog() == true ? dialog.FileName : null;
    }
    public string? ExportDxfFile(string fileName)
    {
        var dialog = new SaveFileDialog
        {
            Filter = CadFileDialogFilters.ToWpfFilter(CadFileDialogFilters.Dxf),
            DefaultExt = ".dxf",
            AddExtension = true,
            FileName = fileName,
            OverwritePrompt = false
        };
        return dialog.ShowDialog() == true ? dialog.FileName : null;
    }
    public string? SaveAsD2cad(string fileName)
    {
        var dialog = new SaveFileDialog
        {
            Filter = CadFileDialogFilters.ToWpfFilter(CadFileDialogFilters.Drawing, CadFileDialogFilters.AllFiles),
            DefaultExt = ".d2cad",
            AddExtension = true,
            FileName = fileName
        };

        if (dialog.ShowDialog() != true)
            return null;

        return dialog.FileName;
    }
    public string? OpenD2cadFile()
    {
        var dialog = new OpenFileDialog
        {
            Filter = CadFileDialogFilters.ToWpfFilter(CadFileDialogFilters.Drawing, CadFileDialogFilters.AllFiles),
            DefaultExt = ".d2cad"
        };

        if (dialog.ShowDialog() != true)
            return null;

        return dialog.FileName;
    }
    public string? ChooseCompatibleCopyPath(string fileName)
    {
        var dialog = new SaveFileDialog
        {
            Filter = CadFileDialogFilters.ToWpfFilter(CadFileDialogFilters.Drawing),
            DefaultExt = ".d2cad",
            AddExtension = true,
            FileName = fileName,
            OverwritePrompt = false
        };
        return dialog.ShowDialog() == true ? dialog.FileName : null;
    }

    public string? OpenFile()
    {
        var dialog = new OpenFileDialog
        {
            Filter = CadFileDialogFilters.ToWpfFilter(CadFileDialogFilters.AllFiles)
        };

        return dialog.ShowDialog() == true ? dialog.FileName : null;
    }

    public string? OpenImageFile()
    {
        var dialog = new OpenFileDialog
        {
            Filter = CadFileDialogFilters.ToWpfFilter(CadFileDialogFilters.Images, CadFileDialogFilters.AllFiles),
            DefaultExt = ".png"
        };

        if (dialog.ShowDialog() != true)
            return null;

        return dialog.FileName;
    }
}
