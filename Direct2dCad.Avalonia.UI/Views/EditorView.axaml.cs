using System.ComponentModel;
using Avalonia;
using Direct2dCad.Avalonia.Controls;
using Direct2dCad.ViewModels;
using global::Avalonia.Controls;
using global::Avalonia.Input;
using global::Avalonia.Interactivity;
using global::Avalonia.Threading;
using global::Avalonia.VisualTree;

namespace Direct2dCad.Avalonia.Views;

public partial class EditorView : UserControl, IDisposable
{
    public EditorTabViewModel Model { get; } = null!;
    public CadCanvas Canvas { get; } = null!;
    private bool _disposed;
    private readonly Border _cursorBadge = new()
    {
        Width = 28,
        Height = 28,
        Padding = new Thickness(4),
        CornerRadius = new CornerRadius(4),
        BorderThickness = new Thickness(1),
        BorderBrush = global::Avalonia.Media.Brushes.Gray,
        Background = new global::Avalonia.Media.SolidColorBrush(global::Avalonia.Media.Color.Parse("#D0202429")),
        IsVisible = false,
        IsHitTestVisible = false
    };
    private readonly Generated.CursorIconResources _cursorIcons = new();
    private bool _badgeShown;
    private string? _badgeKey;
    public EditorView() => InitializeComponent();
    public EditorView(EditorTabViewModel model)
    {
        InitializeComponent();
        DataContext = Model = model;
        Canvas = new CadCanvas(model.CadDocumentViewModel, model.ExecuteRadialMenuActionCommand);
        CanvasSurface.Children.Insert(0, Canvas);
        var badgeLayer = new global::Avalonia.Controls.Canvas { IsHitTestVisible = false };
        badgeLayer.Children.Add(_cursorBadge);
        CanvasSurface.Children.Add(badgeLayer);
        global::Avalonia.Automation.AutomationProperties.SetAutomationId(_cursorBadge, "CanvasToolBadge");
        Canvas.CursorBadgeChanged += UpdateCursorBadge;
        Canvas.PointerPositionChanged += PositionFields;
        model.CadDocumentViewModel.DynamicInputFields.CollectionChanged += DynamicFieldsChanged;
        CanvasSurface.AddHandler(PointerPressedEvent, (_, e) =>
        {
            if (e.Source == Overlay)
            {
                Canvas.Focus();
                e.Handled = true;
            }
        }, RoutingStrategies.Bubble);
        // Like WPF (CadEditParametersView.RequestCanvasFocus), a click on an edit-panel button or toggle hands the
        // keyboard back to the canvas, so Enter does not click the button again and canvas keys reach the canvas.
        // Click is raised before the button runs its command, so the command still executes.
        EditHudHost.AddHandler(Button.ClickEvent, EditHudClicked);
        AddHandler(KeyDownEvent, DynamicKey, RoutingStrategies.Tunnel);
        AddHandler(TextInputEvent, TextEntry, RoutingStrategies.Tunnel);
        model.CadDocumentViewModel.PropertyChanged += DocumentChanged;
        // The canvas class keeps its default peer; these properties make it a named drawing pane whose help text is the current tool and step.
        global::Avalonia.Automation.AutomationProperties.SetControlTypeOverride(Canvas, global::Avalonia.Automation.Peers.AutomationControlType.Pane);
        global::Avalonia.Automation.AutomationProperties.SetIsControlElementOverride(Canvas, true);
        Loc.Track(Canvas, global::Avalonia.Automation.AutomationProperties.NameProperty, Direct2dCad.Lang.LangKeys.A11yDrawingCanvas);
        UpdateCanvasHelp();
        Canvas.ContextMenu = new Generated.EditorContextMenu { DataContext = model };
        Canvas.TraceMenu(Canvas.ContextMenu);
        RefreshContextMenuGestures();
        Direct2dCad.ViewModels.Services.Input.CadShortcuts.Changed += OnShortcutsChanged;
        Direct2dCad.Lang.CadUiText.Track(this, static view => view.PostRefreshShortcutTips());
    }
    private void EditHudClicked(object? sender, RoutedEventArgs e)
    {
        if (!_disposed)
            Canvas.Focus();
    }
    private void OnShortcutsChanged(object? sender, EventArgs e) => PostRefreshShortcutTips();
    private void PostRefreshShortcutTips()
    {
        if (!_disposed)
            Dispatcher.UIThread.Post(RefreshContextMenuGestures);
    }
    private void RefreshContextMenuGestures()
    {
        if (_disposed)
            return;
        var fitLabel = Direct2dCad.Lang.CadUiText.Get("Fit");
        var fitGesture = Direct2dCad.ViewModels.Services.Input.CadShortcuts.GetDisplayGesture("canvas.FitToWindow");
        ToolTip.SetTip(FitCanvasButton, string.IsNullOrEmpty(fitGesture) ? fitLabel : $"{fitLabel} ({fitGesture})");
        if (Canvas.ContextMenu is null)
            return;
        UpdateContextMenuGestures(Canvas.ContextMenu.Items, Model);
    }
    private static void UpdateContextMenuGestures(System.Collections.IEnumerable items, EditorTabViewModel vm)
    {
        foreach (var item in items.OfType<MenuItem>())
        {
            if (item.Items.Count > 0)
                UpdateContextMenuGestures(item.Items, vm);

            if (item.Command is null)
                continue;

            if (ReferenceEquals(item.Command, vm.SetCadCanvasToolModeCommand) &&
                item.CommandParameter is string toolMode)
            {
                item.InputGesture = Services.AvaloniaShortcuts.ToKeyGesture(
                    Direct2dCad.ViewModels.Services.Input.CadShortcuts.ForToolMode(toolMode));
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
                item.InputGesture = Services.AvaloniaShortcuts.ToKeyGesture(
                    Direct2dCad.ViewModels.Services.Input.CadShortcuts.FindById(shortcutId));
        }
    }
    private Point _dynamicPointer;
    private bool _positioningFields;
    private void UpdateCursorBadge(Point point, bool shown)
    {
        _badgeShown = shown;
        _cursorBadge.IsVisible = shown;
        if (!shown)
            return;
        var key = Model.CadDocumentViewModel.IsPastePreviewActive ? "Paste" : Model.CadDocumentViewModel.CadCanvasToolMode.ToString();
        if (key != _badgeKey)
        {
            _badgeKey = key;
            if (_cursorIcons.Resources.TryGetValue(key, out var resource)
                && resource is global::Avalonia.Controls.Templates.IDataTemplate template
                && template.Build(null) is Control icon)
            {
                icon.Width = icon.Height = 20;
                _cursorBadge.Child = icon;
            }
            else
                _cursorBadge.Child = new CadIcon { Kind = "CursorDefaultOutline", Foreground = global::Avalonia.Media.Brushes.White, Width = 20, Height = 20 };
        }
        var x = point.X + 16;
        var y = point.Y + 16;
        if (x + 28 > CanvasSurface.Bounds.Width)
            x = point.X - 44;
        if (y + 28 > CanvasSurface.Bounds.Height)
            y = point.Y - 44;
        global::Avalonia.Controls.Canvas.SetLeft(_cursorBadge, Math.Max(0, x));
        global::Avalonia.Controls.Canvas.SetTop(_cursorBadge, Math.Max(0, y));
        PositionFields(point);
    }
    private void DynamicFieldsChanged(object? sender, System.Collections.Specialized.NotifyCollectionChangedEventArgs e) =>
        Dispatcher.UIThread.Post(() =>
        {
            if (!_disposed)
                PositionFields(_dynamicPointer);
        }, DispatcherPriority.Background);
    private void UpdateCanvasHelp()
    {
        if (_disposed)
            return;
        var document = Model.CadDocumentViewModel;
        global::Avalonia.Automation.AutomationProperties.SetHelpText(
            Canvas,
            string.Format(Direct2dCad.Lang.CadUiText.Get(Direct2dCad.Lang.LangKeys.A11yCanvasToolStepFormat),
            document.CurrentToolNameDisplay, document.HasActiveDrawingTool ? document.CurrentStepPrompt : string.Empty).Trim());
    }
    private void DocumentChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (_disposed)
            return;
        if (e.PropertyName is nameof(CadDocumentViewModel.CurrentToolNameDisplay)
            or nameof(CadDocumentViewModel.CurrentStepPrompt)
            or nameof(CadDocumentViewModel.HasActiveDrawingTool))
            Dispatcher.UIThread.Post(UpdateCanvasHelp, DispatcherPriority.Background);
        if (e.PropertyName is nameof(CadDocumentViewModel.HasEditHudSurface))
            Dispatcher.UIThread.Post(() =>
            {
                if (!_disposed)
                    FitCanvasButton.VerticalAlignment = Model.CadDocumentViewModel.HasEditHudSurface
                        ? global::Avalonia.Layout.VerticalAlignment.Bottom
                        : global::Avalonia.Layout.VerticalAlignment.Top;
            });
        if (e.PropertyName is nameof(CadDocumentViewModel.IsPanning))
            Dispatcher.UIThread.Post(() =>
            {
                if (_disposed)
                    return;
                // Like WPF, the fields step aside while the view pans under them.
                var panning = Model.CadDocumentViewModel.IsPanning;
                DynamicPanel.Opacity = panning ? 0 : 1;
                DynamicPanel.IsHitTestVisible = !panning;
            });
        if (e.PropertyName is nameof(CadDocumentViewModel.DynamicInputScreenGeometry)
            or nameof(CadDocumentViewModel.DynamicInputScreenMeasurements)
            or nameof(CadDocumentViewModel.HasDynamicInput))
            Dispatcher.UIThread.Post(() =>
            {
                if (!_disposed)
                    PositionFields(_dynamicPointer);
            }, DispatcherPriority.Background);
    }
    private void PositionFields(Point point)
    {
        _dynamicPointer = point;
        if (_disposed || _positioningFields || !Model.CadDocumentViewModel.HasDynamicInput || CanvasSurface.Bounds.Width <= 0)
            return;
        _positioningFields = true;
        try
        {
            var document = Model.CadDocumentViewModel;
            var boxes = DynamicFields.GetVisualDescendants().OfType<TextBox>().Where(box => box.DataContext is CadDynamicInputField).ToArray();
            if (boxes.Length == 0)
                return;
            var surfaceWidth = CanvasSurface.Bounds.Width;
            var surfaceHeight = CanvasSurface.Bounds.Height;
            DynamicPanel.Width = DynamicFields.Width = surfaceWidth;
            DynamicPanel.Height = DynamicFields.Height = surfaceHeight;
            var widths = boxes.ToDictionary(box => ((CadDynamicInputField)box.DataContext!).Key, box => Math.Clamp((box.Text?.Length ?? 1) * 7 + 48, 90, 170d));
            var geometry = document.DynamicInputScreenGeometry;
            var badgeLeft = global::Avalonia.Controls.Canvas.GetLeft(_cursorBadge);
            var badgeTop = global::Avalonia.Controls.Canvas.GetTop(_cursorBadge);
            var layout = CadDynamicInputLayout.Compute(new CadDynamicInputLayoutRequest(
                surfaceWidth, surfaceHeight, BoxHeight: 26, new global::Direct2dCad.Db.Geometry.CadPointD(point.X, point.Y),
                boxes.Select(box => (CadDynamicInputField)box.DataContext!).Select(field => new CadDynamicInputBoxSpec(field.Key, widths[field.Key])).ToArray(),
                geometry.Anchor, geometry.Point, geometry.XCorner, geometry.YCorner, document.DynamicInputScreenMeasurements,
                DrawAnchorLine: document.CadCanvasToolMode is global::Direct2dCad.ViewModels.Enums.CadCanvasToolMode.Spline
                    or global::Direct2dCad.ViewModels.Enums.CadCanvasToolMode.SplineCv,
                CursorBadgeVisible: _badgeShown,
                CursorBadgePosition: new global::Direct2dCad.Db.Geometry.CadPointD(
                    double.IsNaN(badgeLeft) ? 0 : badgeLeft, double.IsNaN(badgeTop) ? 0 : badgeTop)));
            if (layout.InlineBadgePosition is { } inlineBadge)
            {
                global::Avalonia.Controls.Canvas.SetLeft(_cursorBadge, inlineBadge.X);
                global::Avalonia.Controls.Canvas.SetTop(_cursorBadge, inlineBadge.Y);
            }
            var guides = new global::Avalonia.Media.StreamGeometry();
            using (var context = guides.Open())
            {
                foreach (var stroke in layout.Guides)
                {
                    context.BeginFigure(new Point(stroke.Start.X, stroke.Start.Y), false);
                    context.LineTo(new Point(stroke.End.X, stroke.End.Y));
                    context.EndFigure(false);
                }
            }
            DynamicGuides.Data = guides;
            foreach (var box in boxes)
            {
                var field = (CadDynamicInputField)box.DataContext!;
                var index = document.DynamicInputFields.IndexOf(field);
                if (DynamicFields.ContainerFromIndex(index) is not Control container || !layout.Positions.TryGetValue(field.Key, out var position))
                    continue;
                box.Width = widths[field.Key] - 46;
                global::Avalonia.Controls.Canvas.SetLeft(container, position.X);
                global::Avalonia.Controls.Canvas.SetTop(container, position.Y);
            }
            global::Avalonia.Controls.Canvas.SetLeft(DynamicError, Math.Clamp(point.X + 18, 4, Math.Max(4, surfaceWidth - 184)));
            global::Avalonia.Controls.Canvas.SetTop(DynamicError, Math.Clamp(point.Y + 54, 4, Math.Max(4, surfaceHeight - 44)));
        }
        finally { _positioningFields = false; }
    }
    private void FieldFocused(object? sender, RoutedEventArgs e)
    {
        Model.CadDocumentViewModel.SetDynamicInputInteraction(true);
        if (sender is not TextBox box)
            return;
        box.SelectAll();
        // While typing, the field's full name would only cover the geometry being edited.
        ToolTip.SetIsOpen(box, false);
        ToolTip.SetServiceEnabled(box, false);
    }
    private void FieldLostFocus(object? sender, RoutedEventArgs e)
    {
        if (sender is TextBox box)
            ToolTip.SetServiceEnabled(box, true);
        Dispatcher.UIThread.Post(() =>
        {
            if (!_disposed)
                Model.CadDocumentViewModel.SetDynamicInputInteraction(DynamicPanel.GetVisualDescendants().OfType<TextBox>().Any(t => t.IsFocused));
        });
    }
    private void DynamicKey(object? sender, KeyEventArgs e)
    {
        var focused = e.Source is TextBox text && DynamicPanel.IsVisualAncestorOf(text);
        if (e.Handled || e.Source != Canvas && !focused)
            return;
        // Gestures and their semantics are shared with the WPF document view; Escape from the canvas reaches the canvas.
        var shortcut = Services.AvaloniaShortcuts.Find(Direct2dCad.ViewModels.Services.Input.CadShortcutScope.DynamicInput, e.Key, e.KeyModifiers);
        if (shortcut is null && focused &&
            Services.AvaloniaShortcuts.Find(Direct2dCad.ViewModels.Services.Input.CadShortcutScope.Canvas, e.Key, e.KeyModifiers) is
            {
                Action: Direct2dCad.ViewModels.Services.Input.CadShortcutAction.ToggleObjectSnap
                or Direct2dCad.ViewModels.Services.Input.CadShortcutAction.ToggleGridDisplay
                or Direct2dCad.ViewModels.Services.Input.CadShortcutAction.ToggleOrtho
                or Direct2dCad.ViewModels.Services.Input.CadShortcutAction.ToggleGridSnap
                or Direct2dCad.ViewModels.Services.Input.CadShortcutAction.TogglePolar
            } draftingAid)
        {
            shortcut = draftingAid;
        }
        if (shortcut is null)
            return;
        var outcome = Model.CadDocumentViewModel.HandleDynamicInputShortcut(
            shortcut.Action, Services.CadConfirmationKeys.IsRepeat(e), DynamicPanel.IsVisible, focused);
        if (outcome == CadDynamicInputKeyOutcome.NotHandled)
            return;
        if (outcome is CadDynamicInputKeyOutcome.NextField or CadDynamicInputKeyOutcome.PreviousField)
        {
            var fields = DynamicPanel.GetVisualDescendants().OfType<TextBox>().ToArray();
            if (fields.Length == 0)
                return;
            var index = CadDocumentViewModel.NextDynamicInputField(
                Array.FindIndex(fields, t => t.IsFocused), fields.Length, outcome == CadDynamicInputKeyOutcome.PreviousField);
            fields[index].Focus();
            fields[index].SelectAll();
        }
        else if (outcome == CadDynamicInputKeyOutcome.FocusCanvas)
            Canvas.Focus();
        else if (outcome == CadDynamicInputKeyOutcome.CancelInteraction)
            Cancel();
        e.Handled = true;
    }
    private void TextEntry(object? sender, TextInputEventArgs e)
    {
        if (e.Source != Canvas
            || !Model.CadDocumentViewModel.HasDynamicInput
            || string.IsNullOrWhiteSpace(e.Text)
            || !e.Text.All(c => char.IsDigit(c) || c is '+' or '-' or '.' or ','))
            return;
        var field = DynamicPanel.GetVisualDescendants().OfType<TextBox>().FirstOrDefault();
        if (field is null)
            return;
        field.Focus();
        field.Text = e.Text;
        field.CaretIndex = e.Text.Length;
        e.Handled = true;
    }
    private async void LayoutSettingsClicked(object? sender, RoutedEventArgs e)
    {
        if (_disposed)
            return;
        try
        {
            var view = KnownViews.Create(Model.LayoutWorkspace);
            if (view is null)
                return;
            if (TopLevel.GetTopLevel(this) is Window owner)
            {
                var window = new Window
                {
                    Title = Direct2dCad.Lang.CadUiText.Get("Layout"),
                    Width = 480,
                    Height = 700,
                    ShowInTaskbar = false,
                    WindowStartupLocation = WindowStartupLocation.CenterOwner
                };
                window.Content = CadWindowChrome.Wrap(window, view);
                await window.ShowDialog(owner);
            }
            else if (CommunityToolkit.Mvvm.DependencyInjection.Ioc.Default.GetService<Direct2dCad.ViewModels.Services.Platform.IDialogService>() is Services.DialogService dialogs)
            {
                await dialogs.Show(Direct2dCad.Lang.CadUiText.Get("Layout"), view, (Direct2dCad.Lang.CadUiText.Get("Close"), true, null));
            }
        }
        catch (Exception ex)
        {
            Services.AppCrashLog.Write(ex, "Layout settings dialog");
            MainView.Of(this)?.ShowNotification(ex.Message);
        }
    }
    private void DocumentSettingsClicked(object? sender, RoutedEventArgs e)
    {
        var dialogs = CommunityToolkit.Mvvm.DependencyInjection.Ioc.Default.GetRequiredService<Direct2dCad.ViewModels.Services.Platform.IDialogService>();
        dialogs.ShowDocumentSettingsDialog(new Direct2dCad.ViewModels.Settings.DocumentSettingsViewModel(Model, dialogs));
    }
    public void Cancel()
    {
        Canvas.Cancel();
        Canvas.Focus();
    }
    public void Dispose()
    {
        if (_disposed)
            return;
        _disposed = true;
        Direct2dCad.ViewModels.Services.Input.CadShortcuts.Changed -= OnShortcutsChanged;
        Model.CadDocumentViewModel.PropertyChanged -= DocumentChanged;
        Model.CadDocumentViewModel.DynamicInputFields.CollectionChanged -= DynamicFieldsChanged;
        Canvas.Dispose();
    }
}


