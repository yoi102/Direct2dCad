using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Input.Platform;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Direct2dCad.ViewModels.Services.Input;
using Direct2dCad.ViewModels.Toolboxes;
namespace Direct2dCad.Avalonia.Views.Toolboxes;

public partial class TerminalView : UserControl
{
    private readonly DispatcherTimer _timer = new() { Interval = TimeSpan.FromMilliseconds(50) };
    private ScrollViewer? _outputScroll;
    private bool _following = true, _programmaticScroll;
    public TerminalView()
    {
        InitializeComponent();
        Output.AddHandler(KeyDownEvent, CopyOutput, RoutingStrategies.Tunnel);
        Input.AddHandler(KeyDownEvent, TerminalKey, RoutingStrategies.Tunnel);
        _timer.Tick += (_, _) =>
        {
            AttachScroll();
            if (DataContext is not CommandLineToolboxViewModel vm || !vm.HasPendingEntries)
                return;
            var follow = _following;
            if (follow)
                _programmaticScroll = true;
            if (vm.FlushPendingEntries(100) <= 0)
            {
                _programmaticScroll = false;
                return;
            }
            if (follow)
                Dispatcher.UIThread.Post(ScrollToLatest, DispatcherPriority.Background);
            else
                NewOutput.IsVisible = true;
        };
        AttachedToVisualTree += (_, _) => _timer.Start();
        DetachedFromVisualTree += (_, _) =>
        {
            _timer.Stop();
            if (_outputScroll is not null)
                _outputScroll.ScrollChanged -= OutputScrolled;
            _outputScroll = null;
        };
    }
    private void AttachScroll()
    {
        if (_outputScroll is not null && _outputScroll.IsAttachedToVisualTree())
            return;
        var scroll = Output.GetVisualDescendants().OfType<ScrollViewer>().FirstOrDefault();
        if (ReferenceEquals(scroll, _outputScroll))
            return;
        if (_outputScroll is not null)
            _outputScroll.ScrollChanged -= OutputScrolled;
        _outputScroll = scroll;
        if (scroll is not null)
            scroll.ScrollChanged += OutputScrolled;
    }
    private void OutputScrolled(object? sender, ScrollChangedEventArgs e)
    {
        if (_programmaticScroll || _outputScroll is null || Math.Abs(e.OffsetDelta.Y) < .01)
            return;
        _following = _outputScroll.Extent.Height - _outputScroll.Viewport.Height - _outputScroll.Offset.Y <= 2;
        if (_following)
            NewOutput.IsVisible = false;
    }
    private void ScrollToLatest()
    {
        AttachScroll();
        if (_following)
            _outputScroll?.ScrollToEnd();
        Dispatcher.UIThread.Post(() => _programmaticScroll = false, DispatcherPriority.Background);
    }
    // Ctrl+C copies the selected output lines with their times, as in the WPF terminal. Text selected inside one line
    // is left to that line's own copy.
    private void CopyOutput(object? sender, KeyEventArgs e)
    {
        if (e.Handled || e.Key != Key.C || e.KeyModifiers != KeyModifiers.Control || e.Source is SelectableTextBlock { SelectedText.Length: > 0 })
            return;
        var text = OutputText(Output.SelectedItems?.OfType<CadCommandLineEntryViewModel>() ?? []);
        if (text.Length == 0 || TopLevel.GetTopLevel(this)?.Clipboard is not { } clipboard)
            return;
        CopyToClipboardAsync(clipboard, text);
        e.Handled = true;
    }
    private static async void CopyToClipboardAsync(IClipboard clipboard, string text)
    {
        try
        {
            await clipboard.SetTextAsync(text);
        }
        catch (Exception exception)
        {
            Services.AppCrashLog.Write(exception, "Terminal clipboard copy");
        }
    }
    internal static string OutputText(IEnumerable<CadCommandLineEntryViewModel> entries) =>
        string.Join(Environment.NewLine, entries.Select(entry => $"{entry.Timestamp:HH:mm:ss} {entry.Text}"));
    private void FollowOutput(object? sender, global::Avalonia.Interactivity.RoutedEventArgs e)
    {
        _following = true;
        NewOutput.IsVisible = false;
        _programmaticScroll = true;
        ScrollToLatest();
        Input.Focus();
    }
    private void TerminalKey(object? sender, KeyEventArgs e)
    {
        if (e.Handled || DataContext is not CommandLineToolboxViewModel vm)
            return;
        // Gestures and their semantics are shared with the WPF terminal.
        if (Services.AvaloniaShortcuts.Find(CadShortcutScope.Terminal, e.Key, e.KeyModifiers) is not { } shortcut)
            return;
        var outcome = vm.HandleShortcut(shortcut.Action, Services.CadConfirmationKeys.IsRepeat(e));
        if (outcome == CadTerminalKeyOutcome.NotHandled)
        {
            // The window cancels the CAD interaction; the canvas takes the focus back.
            if (shortcut.Action == CadShortcutAction.Cancel)
                MainWindow.Of(this)?.FocusCanvas();
            return;
        }
        if (outcome == CadTerminalKeyOutcome.SuggestionMoved && vm.SelectedSuggestion is { } selected)
            Suggestions.ScrollIntoView(selected);
        if (outcome is CadTerminalKeyOutcome.CaretToEnd or CadTerminalKeyOutcome.SuggestionMoved)
            Input.CaretIndex = Input.Text?.Length ?? 0;
        e.Handled = true;
    }
    private void AcceptSuggestion(object? sender, global::Avalonia.Interactivity.RoutedEventArgs e)
    {
        // A single click on a suggestion accepts it, as in the WPF terminal.
        if (e.Source is not global::Avalonia.Visual source ||
            source.FindAncestorOfType<ListBoxItem>(includeSelf: true) is not { DataContext: { } item })
            return;
        if (DataContext is CommandLineToolboxViewModel vm)
        {
            vm.SelectedSuggestion = item as string ?? vm.SelectedSuggestion;
            vm.AcceptSelectedSuggestion();
        }
        Input.Focus();
        Input.CaretIndex = Input.Text?.Length ?? 0;
    }
}
