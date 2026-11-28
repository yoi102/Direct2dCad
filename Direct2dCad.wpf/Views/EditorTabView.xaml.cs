using System.Windows;
using System.Windows.Controls;
using Direct2dCad.ViewModels;

namespace Direct2dCad.wpf.Views;

/// <summary>
/// Interaction logic for EditorTabView.xaml
/// </summary>
public partial class EditorTabView : UserControl, IDisposable
{
    private EditorTabViewModel? _boundViewModel;
    private bool _disposed;

    public EditorTabView()
    {
        InitializeComponent();
        DataContextChanged += OnDataContextChanged;
        CadShortcuts.Changed += OnShortcutsChanged;
        Loaded += OnLoaded;
    }

    private void OnLoaded(object sender, RoutedEventArgs e) => RefreshContextMenuGestures();

    private void OnShortcutsChanged(object? sender, EventArgs e)
    {
        if (_disposed)
            return;
        if (Dispatcher.CheckAccess())
            RefreshContextMenuGestures();
        else
            Dispatcher.BeginInvoke(RefreshContextMenuGestures);
    }

    private void OnDataContextChanged(object sender, DependencyPropertyChangedEventArgs e)
    {
        if (_boundViewModel is not null)
            _boundViewModel.Disposed -= OnViewModelDisposed;
        _boundViewModel = _disposed ? null : e.NewValue as EditorTabViewModel;
        if (_boundViewModel is not null)
            _boundViewModel.Disposed += OnViewModelDisposed;
        RefreshContextMenuGestures();
    }

    private void RefreshContextMenuGestures()
    {
        if (_disposed || _boundViewModel is null ||
            TryFindResource("CadCanvasContextMenu") is not ContextMenu menu)
            return;

        UpdateMenuItems(menu.Items, _boundViewModel);
    }

    private static void UpdateMenuItems(ItemCollection items, EditorTabViewModel vm)
    {
        foreach (var item in items.OfType<MenuItem>())
        {
            if (item.Items.Count > 0)
                UpdateMenuItems(item.Items, vm);

            if (item.Command is null)
                continue;

            if (ReferenceEquals(item.Command, vm.SetCadCanvasToolModeCommand) &&
                item.CommandParameter is string toolMode)
            {
                item.InputGestureText = CadShortcuts.ForToolMode(toolMode)?.DisplayGesture ?? string.Empty;
                continue;
            }

            string? shortcutId = null;
            if (ReferenceEquals(item.Command, vm.UndoCommand)) shortcutId = "canvas.Undo";
            else if (ReferenceEquals(item.Command, vm.RedoCommand)) shortcutId = "canvas.Redo";
            else if (ReferenceEquals(item.Command, vm.SaveFileCommand)) shortcutId = "app.Save";
            else if (ReferenceEquals(item.Command, vm.SaveAsFileCommand)) shortcutId = "app.SaveAs";
            else if (ReferenceEquals(item.Command, vm.PrintCommand)) shortcutId = "app.Print";
            else if (ReferenceEquals(item.Command, vm.DeleteSelectedEntitiesCommand)) shortcutId = "canvas.Delete";
            else if (ReferenceEquals(item.Command, vm.CopySelectedEntitiesCommand)) shortcutId = "canvas.Copy";
            else if (ReferenceEquals(item.Command, vm.CutSelectedEntitiesCommand)) shortcutId = "canvas.Cut";
            else if (ReferenceEquals(item.Command, vm.PasteEntitiesCommand)) shortcutId = "canvas.Paste";
            else if (ReferenceEquals(item.Command, vm.SelectAllEntitiesCommand)) shortcutId = "canvas.SelectAll";
            else if (ReferenceEquals(item.Command, vm.ClearSelectionCommand)) shortcutId = "canvas.ClearSelection";
            else if (ReferenceEquals(item.Command, vm.FitToWindowCommand)) shortcutId = "canvas.FitToWindow";
            else if (ReferenceEquals(item.Command, vm.BooleanUnionCommand)) shortcutId = "canvas.BooleanUnion";
            else if (ReferenceEquals(item.Command, vm.BooleanIntersectionCommand)) shortcutId = "canvas.BooleanIntersection";
            else if (ReferenceEquals(item.Command, vm.BooleanDifferenceCommand)) shortcutId = "canvas.BooleanDifference";
            else if (ReferenceEquals(item.Command, vm.CreateBlockFromSelectionCommand)) shortcutId = "canvas.CreateBlock";

            if (shortcutId is not null)
                item.InputGestureText = CadShortcuts.GetDisplayGesture(shortcutId);
        }
    }

    private void OnViewModelDisposed(object? sender, EventArgs e) => Dispose();

    public void Dispose()
    {
        if (_disposed)
            return;
        _disposed = true;
        Loaded -= OnLoaded;
        CadShortcuts.Changed -= OnShortcutsChanged;
        DataContextChanged -= OnDataContextChanged;
        if (_boundViewModel is not null)
        {
            _boundViewModel.Disposed -= OnViewModelDisposed;
            _boundViewModel = null;
        }
        cadDocumentView.Dispose();
    }
}
