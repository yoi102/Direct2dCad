using System.Printing;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using Direct2dCad.Lang;
using Direct2dCad.ViewModels.Services.Platform.Printing;
using Direct2dCad.wpf.Services.Printing;

namespace Direct2dCad.wpf.Views.Dialogs;

public partial class CadPrintPreviewDialog
{
    private const double PreviewMaximumSide = 600.0;

    private readonly IReadOnlyList<CadPrinterChoice> _printers;
    private readonly CadPrintRequest _request;
    private int _previewVersion;
    private bool _closed;
    private readonly SemaphoreSlim _previewGate = new(1, 1);
    // The printer driver's settings the user confirmed for the selected printer, and the last validated preview.
    private byte[]? _driverTicket;
    private PageMediaSize? _customDriverMediaSize;
    private bool _preserveDriverResolution;
    private bool _syncingDriver;
    private CadValidatedPrintPreview? _preview;

    internal CadPrintPreviewDialog(
        ImageSource preview,
        string documentName,
        IReadOnlyList<CadPrinterChoice> printers,
        PageOrientation initialOrientation,
        CadPrintRequest request)
    {
        ArgumentNullException.ThrowIfNull(preview);
        ArgumentNullException.ThrowIfNull(printers);
        _request = request;
        InitializeComponent();
        Closed += (_, _) => { _closed = true; _previewVersion++; };

        _printers = printers;
        DocumentNameText.Text = documentName;
        PreviewImage.Source = preview;

        OrientationCombo.SelectedValue = initialOrientation;
        DpiInput.Value = CadPrintService.DefaultRenderDpi;
        ScalingCombo.SelectedIndex = 0;
        RangeCombo.Visibility = request.IsModelSpace ? Visibility.Visible : Visibility.Collapsed;
        RangeLabel.Visibility = RangeCombo.Visibility;
        RangeCombo.SelectedIndex = 0;

        PrinterCombo.ItemsSource = _printers;
        PrinterCombo.SelectedItem = _printers.FirstOrDefault(printer => printer.IsDefault) ?? _printers[0];
    }

    internal CadPrintPreviewSelection? Selection { get; private set; }

    private void PrinterCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (PrinterCombo.SelectedItem is not CadPrinterChoice printer)
            return;

        // Driver settings belong to the printer they were made for.
        _driverTicket = null;
        _customDriverMediaSize = null;
        _preserveDriverResolution = false;
        DriverSettingsButton.IsEnabled = true;
        PaperSizeCombo.ItemsSource = printer.PaperSizes;
        PaperSizeCombo.SelectedItem = printer.PaperSizes.FirstOrDefault(paper => paper.IsDefault) ??
                                      printer.PaperSizes.FirstOrDefault();
        UpdatePreviewPageSize();
    }

    private void PaperSizeCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!_syncingDriver)
            _customDriverMediaSize = null;
        UpdatePreviewPageSize();
    }

    private void OrientationCombo_SelectionChanged(object sender, SelectionChangedEventArgs e) =>
        UpdatePreviewPageSize();

    private async void UpdatePreviewPageSize()
    {
        if (PaperSizeCombo.SelectedItem is not CadPaperSizeChoice paper ||
            OrientationCombo.SelectedValue is not PageOrientation orientation)
        {
            return;
        }

        if (PrinterCombo.SelectedItem is not CadPrinterChoice printer || ScalingCombo is null || PercentInput is null || PrintButton is null) return;
        var version = ++_previewVersion; Selection = null; PrintButton.IsEnabled = false;
        PercentInput.Visibility = ScalingCombo.SelectedIndex == 2 ? Visibility.Visible : Visibility.Collapsed;
        try
        {
            await Task.Delay(100);
            if (_closed || version != _previewVersion) return;
            var candidate = CreateCandidate(printer, paper, orientation);
            await _previewGate.WaitAsync();
            CadValidatedPrintPreview result;
            try
            {
                if (_closed || version != _previewVersion) return;
                result = await CadPrintService.ValidatePreviewAsync(_request, candidate, _preview);
            }
            finally { _previewGate.Release(); }
            if (_closed || version != _previewVersion) return;
            _preview = result;
            // A preview that could not be drawn says why, but the validated settings still print.
            Selection = result.Selection; PreviewImage.Source = result.Image; PrintButton.IsEnabled = true;
            ClippingText.Text = result.PreviewError ??
                CadUiText.Get(result.Selection.Placement!.IsClipped ? "PrintClipped" : "PrintInsideBounds");
            SetPageAspect(result.Selection.PageWidth, result.Selection.PageHeight);
        }
        catch (Exception ex) { if (!_closed && version == _previewVersion) ClippingText.Text = ex.Message; }
    }

    private CadPrintPreviewSelection CreateCandidate(CadPrinterChoice printer, CadPaperSizeChoice paper, PageOrientation orientation) =>
        new(printer.QueueName, _customDriverMediaSize ?? paper.MediaSize, orientation,
            Math.Clamp((int)Math.Round(CopiesInput.Value ?? 1), 1, 999), Math.Clamp((int)Math.Round(DpiInput.Value ?? 300), 72, 1200))
        {
            Scaling = (CadPaperScaling)Math.Max(0, ScalingCombo.SelectedIndex),
            Percent = PercentInput.Value ?? 100,
            UseCurrentView = RangeCombo.SelectedIndex == 1,
            DriverTicket = _driverTicket,
            PreserveDriverMediaSize = _customDriverMediaSize is not null,
            PreserveDriverResolution = _preserveDriverResolution
        };

    // The driver's own printing preferences (tray, duplex, colour, quality...), as the Avalonia preview offers them.
    private void DriverSettings_Click(object sender, RoutedEventArgs e)
    {
        if (PrinterCombo.SelectedItem is not CadPrinterChoice printer ||
            PaperSizeCombo.SelectedItem is not CadPaperSizeChoice paper ||
            OrientationCombo.SelectedValue is not PageOrientation orientation)
        {
            return;
        }

        try
        {
            var owner = new System.Windows.Interop.WindowInteropHelper(this).Handle;
            var current = CreateCandidate(printer, paper, orientation);
            if (CadPrintService.EditDriverSettings(current, owner) is not { } choice)
                return;
            var chosen = CadPrintService.ApplyDriverChoice(current, choice);
            _driverTicket = chosen.DriverTicket;
            // Show what the driver chose; preserve custom driver paper sizes and non-numeric quality presets.
            _syncingDriver = true;
            try
            {
                OrientationCombo.SelectedValue = chosen.Orientation;
                if (printer.PaperSizes.FirstOrDefault(size => CadPrintService.IsSamePaperSize(size.MediaSize, chosen.MediaSize)) is { } chosenPaper)
                {
                    _customDriverMediaSize = null;
                    PaperSizeCombo.SelectedItem = chosenPaper;
                }
                else
                {
                    _customDriverMediaSize = choice.MediaSize;
                }
                CopiesInput.Value = chosen.Copies;
                _preserveDriverResolution = choice.Dpi is null;
                if (choice.Dpi is not null)
                    DpiInput.Value = chosen.RenderDpi;
            }
            finally
            {
                _syncingDriver = false;
            }
            UpdatePreviewPageSize();
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            ClippingText.Text = ex.Message;
        }
    }

    private void OptionsChanged(object sender, RoutedEventArgs e)
    {
        if (!_syncingDriver && ReferenceEquals(sender, DpiInput))
            _preserveDriverResolution = false;
        UpdatePreviewPageSize();
    }
    private void SetPageAspect(double width, double height)
    {

        var aspect = width / Math.Max(height, double.Epsilon);
        if (aspect >= 1.0)
        {
            PreviewPageBorder.Width = PreviewMaximumSide;
            PreviewPageBorder.Height = PreviewMaximumSide / aspect;
        }
        else
        {
            PreviewPageBorder.Width = PreviewMaximumSide * aspect;
            PreviewPageBorder.Height = PreviewMaximumSide;
        }
    }

    private void Print_Click(object sender, RoutedEventArgs e)
    {
        if (Selection?.ValidatedTicket is null)
        {
            return;
        }

        DialogResult = true;
    }

    private void Cancel_Click(object sender, RoutedEventArgs e)
    {
        DialogResult = false;
    }

}

internal sealed record CadPrinterChoice(
    string QueueName,
    string DisplayName,
    bool IsDefault,
    IReadOnlyList<CadPaperSizeChoice> PaperSizes)
{
    public override string ToString() => DisplayName;
}

internal sealed record CadPaperSizeChoice(
    PageMediaSize MediaSize,
    string DisplayName,
    double Width,
    double Height,
    bool IsDefault)
{
    public override string ToString() => DisplayName;
}

internal sealed record CadPrintPreviewSelection(
    string QueueName,
    PageMediaSize MediaSize,
    PageOrientation Orientation,
    int Copies,
    int RenderDpi)
{
    public CadPaperScaling Scaling { get; init; } = CadPaperScaling.ActualSize;
    public double Percent { get; init; } = 100;
    public bool UseCurrentView { get; init; }
    /// <summary>The settings confirmed in the printer driver's own dialog (PrintTicket XML): the ticket's baseline.</summary>
    public byte[]? DriverTicket { get; init; }
    public bool PreserveDriverMediaSize { get; init; }
    public bool PreserveDriverResolution { get; init; }
    public byte[]? ValidatedTicket { get; init; }
    public CadPrintPlacement? Placement { get; init; }
    public double PageWidth { get; init; }
    public double PageHeight { get; init; }
}

/// <summary>A validated selection and its preview; <see cref="PreviewError"/> instead of an image when it could not be drawn.</summary>
internal sealed record CadValidatedPrintPreview(CadPrintPreviewSelection Selection, ImageSource? Image, string? PreviewError = null);
