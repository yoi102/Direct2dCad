using Direct2dCad.Lang;

namespace Direct2dCad.ViewModels.Services.Platform;

/// <summary>One file-type choice of an open or save dialog: a localized label and its wildcard patterns.</summary>
public sealed record CadFileDialogFilter(string Label, string Patterns, bool ShowPatterns = true)
{
    public string DisplayName => ShowPatterns ? $"{Label} ({Patterns})" : Label;
}

/// <summary>The file-type choices both hosts offer, in the UI language.</summary>
public static class CadFileDialogFilters
{
    public static CadFileDialogFilter Drawing => new(CadUiText.Get(LangKeys.L10nFileFilterDrawing), "*.d2cad");
    public static CadFileDialogFilter CadFiles => new(CadUiText.Get(LangKeys.L10nFileFilterCad), "*.d2cad;*.dxf");
    public static CadFileDialogFilter Dxf => new(CadUiText.Get(LangKeys.L10nFileFilterDxf), "*.dxf");
    public static CadFileDialogFilter Svg => new(CadUiText.Get(LangKeys.L10nFileFilterSvg), "*.svg");
    public static CadFileDialogFilter Pdf => new(CadUiText.Get(LangKeys.L10nFileFilterPdf), "*.pdf");
    public static CadFileDialogFilter Png => new(CadUiText.Get(LangKeys.L10nFileFilterPng), "*.png");
    public static CadFileDialogFilter Images => new(CadUiText.Get(LangKeys.L10nFileFilterImages),
        "*.png;*.jpg;*.jpeg;*.bmp;*.gif;*.tif;*.tiff;*.webp", ShowPatterns: false);
    public static CadFileDialogFilter AllFiles => new(CadUiText.Get(LangKeys.L10nFileFilterAll), "*.*");

    /// <summary>The WPF/WinForms form: "Label (*.x)|*.x|...". A '|' in a translation would split the list, so it is dropped.</summary>
    public static string ToWpfFilter(params CadFileDialogFilter[] filters) =>
        string.Join("|", filters.Select(filter => $"{filter.DisplayName.Replace("|", "", StringComparison.Ordinal)}|{filter.Patterns}"));

    /// <summary>The Win32 OPENFILENAME form: "Label\0patterns\0" for each filter.</summary>
    public static string ToWin32Filter(params CadFileDialogFilter[] filters) =>
        string.Concat(filters.Select(filter => $"{filter.DisplayName.Replace("\0", "", StringComparison.Ordinal)}\0{filter.Patterns}\0"));
}
