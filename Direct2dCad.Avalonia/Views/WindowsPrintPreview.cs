using System.Runtime.InteropServices;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Direct2dCad.Avalonia.Controls;
using Direct2dCad.Avalonia.Services;
using Direct2dCad.Db.Geometry;
using Direct2dCad.Desktop.Printing;
using Direct2dCad.ViewModels.Services.Platform.Printing;

namespace Direct2dCad.Avalonia.Views;

internal sealed partial class WindowsPrintPreview : IDisposable
{
    public Window Window { get; }
    public WindowsPrinterSettings Printer { get; private set; } = null!;
    public CadRectD Bounds { get; private set; }
    public CadRectD Printable { get; private set; }
    public double PageWidth { get; private set; }
    public double PageHeight { get; private set; }
    public CadPaperScaling Scaling => (CadPaperScaling)Math.Max(0, _scale.SelectedIndex);
    public double Percent => (double)(_percent.Value ?? 100);
    public int Dpi => (int)(_dpi.Value ?? 300);
    public int ResolvedDpi { get; private set; } = 300;
    private readonly CadPrintRequest _request;
    private readonly ComboBox _printers = new(), _paper = new(), _orientation = new(), _scale = new(), _range = new();
    private readonly CadNumericUpDown _copies = new() { Minimum = 1, Maximum = 999, Value = 1 }, _dpi = new()
    {
        Minimum = 72,
        Maximum = 1200,
        Increment = 50,
        Value = 300
    }, _percent = new() { Minimum = .01m, Maximum = 10000, Value = 100, FormatString = "0.##'%'" };
    private readonly TextBlock _message = new() { TextWrapping = TextWrapping.Wrap };
    private readonly Image _image = new() { Stretch = Stretch.Uniform };
    private readonly Button _print = new() { MinWidth = 112, IsDefault = true, IsEnabled = false };
    private Bitmap? _bitmap;
    // What the shown preview was drawn for: copies and the print resolution leave the page as it is.
    private (CadRectD, CadPrintPlacement, double, double)? _previewKey;
    private bool _syncing, _disposed;

    /// <summary>How many times the page preview was drawn (the smoke harness checks what does not redraw it).</summary>
    internal int PreviewRenderCount { get; private set; }
    private static string T(string key) => Direct2dCad.Lang.CadUiText.Get(key);
    internal WindowsPrintPreview(CadPrintRequest request)
    {
        _request = request;
        var names = WindowsPrinterSettings.Printers();
        if (names.Count == 0)
            throw new IOException(T("NoPrintersAvailable"));
        Window = new Window
        {
            Title = T("PrintPreview"),
            Width = 1100,
            Height = 780,
            MinWidth = 820,
            MinHeight = 580,
            ShowInTaskbar = false,
            WindowStartupLocation = WindowStartupLocation.CenterOwner
        };
        var root = new Grid { Margin = new Thickness(18), RowDefinitions = RowDefinitions.Parse("Auto,*,Auto") };
        var heading = new StackPanel { Spacing = 5, Margin = new Thickness(2, 0, 2, 14) };
        heading.Children.Add(
            new TextBlock { Text = request.DocumentName, FontSize = 18, FontWeight = FontWeight.SemiBold, TextTrimming = TextTrimming.CharacterEllipsis });
        heading.Children.Add(new TextBlock { Text = T("PrintPreviewDescription"), Opacity = .72, TextWrapping = TextWrapping.Wrap });
        root.Children.Add(heading);
        var workspace = new Grid { ColumnDefinitions = ColumnDefinitions.Parse("280,16,*") };
        Grid.SetRow(workspace, 1);
        root.Children.Add(workspace);
        var options = new StackPanel { Margin = new Thickness(0, 0, 40, 0) };
        options.Children.Add(
            new TextBlock { Text = T("PrinterSettings"), FontSize = 16, FontWeight = FontWeight.SemiBold, Margin = new Thickness(0, 0, 0, 18) });
        void Option(string key, Control control, string id)
        {
            options.Children.Add(new TextBlock { Text = T(key), Margin = new Thickness(0, 0, 0, 5) });
            control.Margin = new Thickness(0, 0, 0, 16);
            control.MinHeight = 32;
            global::Avalonia.Automation.AutomationProperties.SetAutomationId(control, id);
            options.Children.Add(control);
        }
        _printers.ItemsSource = names;
        _orientation.ItemsSource = new[] { T("Portrait"), T("Landscape") };
        _scale.ItemsSource = new[] { T("PrintActualSize"), T("PrintFit"), T("PrintCustom") };
        _scale.SelectedIndex = 0;
        _range.ItemsSource = new[] { T("PrintExtents"), T("PrintCurrentView") };
        _range.SelectedIndex = 0;
        Option("Printer", _printers, "PrintPreviewPrinterCombo");
        Option("PaperSize", _paper, "PrintPreviewPaperSizeCombo");
        Option("Orientation", _orientation, "PrintPreviewOrientationCombo");
        Option("Copies", _copies, "PrintPreviewCopiesInput");
        Option("PaperScaling", _scale, "PrintScalingCombo");
        options.Children.Add(_percent);
        if (request.IsModelSpace)
            Option("PrintRange", _range, "PrintRangeCombo");
        _message.Margin = new Thickness(0, 10);
        options.Children.Add(_message);
        var details = new StackPanel();
        details.Children.Add(new TextBlock { Text = T("PrintResolution") });
        details.Children.Add(_dpi);
        global::Avalonia.Automation.AutomationProperties.SetAutomationId(_dpi, "PrintPreviewDpiInput");
        options.Children.Add(new Expander { Header = T("ViewDetails"), Content = details, HorizontalContentAlignment = HorizontalAlignment.Stretch });
        var driver = new Button { Content = T("PrinterSettings"), HorizontalAlignment = HorizontalAlignment.Stretch, Margin = new Thickness(0, 10, 0, 0) };
        options.Children.Add(driver);
        options.Children.Add(
            new TextBlock { Text = T("PrintPreviewPrinterNote"), TextWrapping = TextWrapping.Wrap, Opacity = .68, Margin = new Thickness(0, 20, 0, 0) });
        var optionsScroll = new ScrollViewer { Content = options, AllowAutoHide = false };
        global::Avalonia.Automation.AutomationProperties.SetAutomationId(optionsScroll, "PrintOptionsScrollViewer");
        var optionsBorder = new Border
        {
            Padding = new Thickness(18),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(3),
            Child = optionsScroll
        };
        optionsBorder.Bind(Border.BorderBrushProperty, optionsBorder.GetResourceObservable("MaterialBodyBrush"));
        workspace.Children.Add(optionsBorder);
        var imageBorder = new Border { Background = Brushes.White, BorderBrush = Brushes.Gray, BorderThickness = new Thickness(1), Child = _image };
        var viewbox = new Viewbox { Child = imageBorder, Stretch = Stretch.Uniform };
        var canvas = new Border
        {
            Background = new SolidColorBrush(Color.Parse("#25272B")),
            Padding = new Thickness(24),
            BorderBrush = Brushes.Gray,
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(3),
            Child = viewbox
        };
        Grid.SetColumn(canvas, 2);
        workspace.Children.Add(canvas);
        var cancel = new Button { Content = T("Cancel"), MinWidth = 88, IsCancel = true };
        _print.Content = T("Print");
        var actions = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            HorizontalAlignment = HorizontalAlignment.Right,
            Spacing = 8,
            Margin = new Thickness(0, 16, 0, 0)
        };
        actions.Children.Add(cancel);
        actions.Children.Add(_print);
        Grid.SetRow(actions, 2);
        root.Children.Add(actions);
        Window.Content = CadWindowChrome.Wrap(Window, root);
        global::Avalonia.Automation.AutomationProperties.SetAutomationId(Window, "PrintPreviewDialog");
        global::Avalonia.Automation.AutomationProperties.SetAutomationId(_image, "PrintPreviewImage");
        global::Avalonia.Automation.AutomationProperties.SetAutomationId(_print, "PrintFromPreviewButton");
        cancel.Click += (_, _) => Window.Close(false);
        _print.Click += (_, _) =>
        {
            if (_print.IsEnabled)
                Window.Close(true);
        };
        _printers.SelectionChanged += (_, _) =>
        {
            if (_syncing || _printers.SelectedItem is not string name)
                return;
            try
            {
                var next = new WindowsPrinterSettings(name);
                Printer?.Dispose();
                Printer = next;
                driver.IsEnabled = true;
                // The preview starts in the drawing's orientation, as WPF's does, and keeps the user's choice across
                // printers; only the driver's own settings dialog sets it from the driver.
                SynchronizeDriver(_orientation.SelectedIndex < 0 ? CadPrintPages.PrefersLandscape(_request.PaperBounds) : _orientation.SelectedIndex == 1);
                Update();
            }
            catch (Exception ex)
            {
                // Drop the previous printer so changing another control cannot re-enable Print against the wrong device.
                Printer?.Dispose();
                Printer = null!;
                driver.IsEnabled = false;
                _syncing = true;
                try
                {
                    _paper.ItemsSource = null;
                    _paper.SelectedItem = null;
                }
                finally { _syncing = false; }
                _print.IsEnabled = false;
                _message.Text = ex.Message;
            }
        };
        _paper.SelectionChanged += (_, _) =>
        {
            if (!_syncing) _customDriverPaper = false;
            Update();
        };
        foreach (var combo in new[] { _orientation, _scale, _range })
            combo.SelectionChanged += (_, _) => Update();
        _dpi.ValueChanged += (_, _) =>
        {
            if (!_syncing) _customDriverDpi = false;
            Update();
        };
        foreach (var input in new[] { _copies, _percent })
            input.ValueChanged += (_, _) => Update();
        driver.Click += (_, _) =>
        {
            if (Printer is null)
                return;
            try
            {
                if (Printer.ShowDriverSettings(Window.TryGetPlatformHandle()?.Handle ?? Window.Owner?.TryGetPlatformHandle()?.Handle ?? 0))
                {
                    SynchronizeDriver();
                    Update();
                }
            }
            catch (Exception ex)
            {
                _print.IsEnabled = false;
                _message.Text = ex.Message;
            }
        };
        // Start with the default printer when available; if it is offline or broken, fall back to the next usable
        // printer (matching WPF's CadPrintService.GetInstalledPrinters) instead of blocking Print Preview entirely.
        var defaultPrinter = WindowsPrinterSettings.DefaultPrinter();
        var candidates = names
            .OrderByDescending(name => string.Equals(name, defaultPrinter, StringComparison.OrdinalIgnoreCase))
            .ToArray();
        foreach (var candidate in candidates)
        {
            _printers.SelectedItem = candidate;
            if (Printer is not null)
                break;
        }
        if (Printer is null)
            throw new IOException(_message.Text);
    }
    private bool _customDriverPaper;
    private bool _customDriverDpi;

    private void SynchronizeDriver(bool? landscape = null)
    {
        _syncing = true;
        try
        {
            _paper.ItemsSource = Printer.Papers;
            var matchedPaper = Printer.Papers.FirstOrDefault(p => p.Id == Printer.PaperId);
            _customDriverPaper = matchedPaper is null;
            // A driver paper that is not in the list shows no selection: showing the first paper said one size and
            // printed another, and picking that very paper raised no change to clear the driver's.
            _paper.SelectedItem = matchedPaper;
            _orientation.SelectedIndex = (landscape ?? Printer.Landscape) ? 1 : 0;
            _copies.Value = Printer.Copies;
            if (Printer.Dpi is { } dpi)
            {
                _customDriverDpi = false;
                _dpi.Value = dpi;
            }
            else
            {
                _customDriverDpi = true;
            }
        }
        finally { _syncing = false; }
    }
    private void Update()
    {
        if (_syncing || _disposed || Printer is null)
            return;
        var paper = _paper.SelectedItem as WindowsPaper;
        if (paper is null && !_customDriverPaper)
            return;
        _print.IsEnabled = false;
        _percent.IsVisible = Scaling == CadPaperScaling.Custom;
        nint dc = 0;
        try
        {
            Printer.Apply(
                _customDriverPaper ? null : paper!.Id,
                _orientation.SelectedIndex == 1,
                (int)(_copies.Value ?? 1),
                _customDriverDpi ? null : Dpi);
            dc = Printer.CreateContext();
            var dx = GetDeviceCaps(dc, 88);
            var dy = GetDeviceCaps(dc, 90);
            if (dx <= 0 || dy <= 0)
                throw new IOException("Invalid printer resolution.");
            ResolvedDpi = Math.Clamp(_customDriverDpi ? Math.Max(dx, dy) : (Printer.Dpi ?? Math.Max(dx, dy)), 72, 1200);
            PageWidth = GetDeviceCaps(dc, 110) * 96d / dx;
            PageHeight = GetDeviceCaps(dc, 111) * 96d / dy;
            Printable = CadRectD.FromXYWH(
                GetDeviceCaps(dc, 112) * 96d / dx, GetDeviceCaps(dc, 113) * 96d / dy, GetDeviceCaps(dc, 8) * 96d / dx, GetDeviceCaps(dc, 10) * 96d / dy);
            if (PageWidth <= 0 || PageHeight <= 0 || Printable.IsEmpty)
                throw new IOException("Invalid printable page.");
            Bounds = _request.IsModelSpace && _range.SelectedIndex == 1 ? _request.CurrentViewBounds ?? _request.PaperBounds : _request.PaperBounds;
            var placement = CadPrintPlacement.Calculate(Bounds, Printable, Scaling, Percent);
            var clipped = placement.Output.MinX < Printable.MinX - .01
                || placement.Output.MaxX > Printable.MaxX + .01
                || placement.Output.MinY < Printable.MinY - .01
                || placement.Output.MaxY > Printable.MaxY + .01;
            _message.Text = T(clipped ? "PrintClipped" : "PrintInsideBounds");
            // The settings are valid: a preview that cannot be drawn says why, but does not stop printing (as in WPF).
            _print.IsEnabled = true;
            // Copies and the print resolution reach the DEVMODE above but not the page: the preview has its own
            // resolution (CadPrintPages.PreviewDpi), so it is drawn again only when the page changed.
            var key = (Bounds, placement, PageWidth, PageHeight);
            if (_bitmap is null || _previewKey != key)
                DrawPreview(placement, key);
        }
        catch (Exception ex) { _message.Text = ex.Message; }
        finally
        {
            if (dc != 0)
                DeleteDC(dc);
        }
    }

    private void DrawPreview(CadPrintPlacement placement, (CadRectD, CadPrintPlacement, double, double) key)
    {
        try
        {
            // The printed page itself (CadPrintPages), as the WPF preview draws it: only the range prints.
            var page = CadRectD.FromXYWH(0, 0, PageWidth, PageHeight);
            var frame = CadPrintPages.RenderPreview(_request, Bounds, placement, page, out var ratio);
            PreviewRenderCount++;
            var width = frame.PixelWidth;
            var height = frame.PixelHeight;
            var left = Math.Clamp((int)Math.Ceiling(Printable.MinX * ratio), 0, width - 1);
            var right = Math.Clamp((int)Math.Floor(Printable.MaxX * ratio), left, width - 1);
            var top = Math.Clamp((int)Math.Ceiling(Printable.MinY * ratio), 0, height - 1);
            var bottom = Math.Clamp((int)Math.Floor(Printable.MaxY * ratio), top, height - 1);
            for (var y = 0; y < height; y++)
            {
                for (var x = 0; x < width; x++)
                {
                    var offset = y * frame.Stride + x * 4;
                    if (x < left || x > right || y < top || y > bottom)
                        frame.Pixels.AsSpan(offset, 4).Fill(255);
                    else if (x == left || x == right || y == top || y == bottom)
                    {
                        frame.Pixels[offset] = 60;
                        frame.Pixels[offset + 1] = 60;
                        frame.Pixels[offset + 2] = 220;
                        frame.Pixels[offset + 3] = 255;
                    }
                }
            }
            var next = new WriteableBitmap(
                new PixelSize(width, height),
                new Vector(96, 96),
                global::Avalonia.Platform.PixelFormat.Bgra8888,
                global::Avalonia.Platform.AlphaFormat.Premul);
            using (var locked = next.Lock())
            {
                var rowBytes = width * 4;
                for (var y = 0; y < height; y++)
                    Marshal.Copy(frame.Pixels, y * frame.Stride, locked.Address + y * locked.RowBytes, rowBytes);
            }
            _image.Source = next;
            _bitmap?.Dispose();
            _bitmap = next;
            _previewKey = key;
            _image.Width = width;
            _image.Height = height;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            _image.Source = null;
            _bitmap?.Dispose();
            _bitmap = null;
            _previewKey = null;
            _message.Text = ex.Message;
        }
    }
    public void Dispose()
    {
        if (_disposed)
            return;
        _disposed = true;
        _image.Source = null;
        _bitmap?.Dispose();
        Printer?.Dispose();
    }
    [LibraryImport("gdi32.dll")]
    private static partial int GetDeviceCaps(nint dc, int index);
    [LibraryImport("gdi32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool DeleteDC(nint dc);
}


