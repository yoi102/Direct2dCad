using System.Diagnostics;
using System.Windows.Input;
using Avalonia;
using Direct2dCad.Client.Common.Settings;
using Direct2dCad.Db.Geometry;
using Direct2dCad.Rendering;
using Direct2dCad.ViewModels;
using Direct2dCad.ViewModels.Services.Input;
using global::Avalonia.Controls;
using global::Avalonia.Input;
using global::Avalonia.Media;
using global::Avalonia.Threading;

namespace Direct2dCad.Avalonia.Controls;

public sealed class CadCanvas : Control, IDisposable
{
    private readonly CadDocumentViewModel _document;
    private readonly ICadRenderSession _session;
    private readonly ICadCanvasPresenter _presenter;
    private readonly DispatcherTimer _viewportTimer;
    private readonly DispatcherTimer _cacheTimer;
    private static readonly Cursor ArrowCursor = new(StandardCursorType.Arrow);
    private static readonly Cursor HandCursor = new(StandardCursorType.Hand);
    private static readonly Cursor CrossCursor = new(StandardCursorType.Cross);
    internal string? GpuFailure => _presenter.GpuFailure;
    internal long CpuReadbackFrames => _presenter.CpuReadbackFrames;
    internal long GpuPresentedFrames => _presenter.GpuPresentedFrames;
    internal bool IsRenderHostAttached => _attached;
    private IPointer? _pointer;
    private bool _attached, _disposed, _release, _scheduled, _pointerScheduled, _cacheScheduled;
    private Action? _flush;
    private Point _pendingPointer, _rightStart;
    private bool _rightPending, _rightPan, _suppressPanMenu;
    private readonly CadRadialMenu _radial;
    private readonly ICommand _radialAction;
    private TopLevel? _inputRoot;
    private readonly HashSet<Key> _radialModifierKeys = [];
    private TopLevel? _traceRoot;
    public event Action<Point>? PointerPositionChanged;
    internal event Action<Point, bool>? CursorBadgeChanged;
    private bool _pointerInside;
    private void BadgeChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(CadDocumentViewModel.CadCanvasToolMode)
            or nameof(CadDocumentViewModel.CanvasCursor)
            or nameof(CadDocumentViewModel.IsPastePreviewActive))
            UpdateCursorBadge();
    }
    private void UpdateCursorBadge() =>
        CursorBadgeChanged?.Invoke(
            _pendingPointer,
            _pointerInside
                && !_rightPending
                && !_radial.IsVisible
                && _document.CanvasCursor == CadCanvasCursorKind.Arrow
                && (_document.HasActiveDrawingTool || _document.IsPastePreviewActive));
    public int SurfaceWidth => _presenter.SurfaceWidth;
    public int SurfaceHeight => _presenter.SurfaceHeight;
    public bool IsRadialMenuActive => _radial.IsVisible;
    internal bool RadialUsesOwnerWindow => _radial.UsesOwnerWindow;
    internal bool HasCapturedPointer => _pointer?.Captured == this;
    internal CadRadialMenuGesture RadialGesture => _radial.Gesture;
    public CadCanvas(CadDocumentViewModel document, ICommand radialAction)
    {
        _document = document;
        _session = document.RenderSession;
        _presenter = CadCanvasPresenterRegistry.Create(this, _session);
        Focusable = true;
        ClipToBounds = true;
        _radialAction = radialAction;
        _radial = new CadRadialMenu(this, document, radialAction);
        _viewportTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(120) };
        _viewportTimer.Tick += (_, _) =>
        {
            _viewportTimer.Stop();
            _document.CompleteViewportInteractionPreview();
        };
        _cacheTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(8) };
        _cacheTimer.Tick += (_, _) =>
        {
            _cacheTimer.Stop();
            ScheduleCache();
        };
        AttachedToVisualTree += (_, _) => Attach();
        DetachedFromVisualTree += (_, _) => Detach();
        SizeChanged += (_, _) => Resize();
        // Win32's context gesture recognizer can mark the release handled before
        // ordinary subscribers run. The canvas must still finish its own capture.
        AddHandler(PointerPressedEvent, Pressed, global::Avalonia.Interactivity.RoutingStrategies.Bubble, true);
        AddHandler(PointerMovedEvent, Moved, global::Avalonia.Interactivity.RoutingStrategies.Bubble, true);
        AddHandler(PointerReleasedEvent, Released, global::Avalonia.Interactivity.RoutingStrategies.Bubble, true);
        _document.PropertyChanged += BadgeChanged;
        PointerEntered += (_, _) =>
        {
            _pointerInside = true;
            UpdateCursorBadge();
        };
        PointerExited += (_, _) =>
        {
            _pointerInside = false;
            UpdateCursorBadge();
            if (_pointer?.Captured != this)
            {
                FlushPointer();
                _document.PointerLeave();
            }
        };
        PointerCaptureLost += (_, _) =>
        {
            Trace("capture-lost");
            if (!_release)
                CancelGesture();
        };
        PointerWheelChanged += Wheel;
        KeyDown += Keys;
        KeyUp += SpaceReleased;
        LostFocus += (_, _) => _spaceHeld = false;
        AddHandler(ContextRequestedEvent, (_, e) =>
        {
            // Avalonia may synthesize ContextRequested after capture is released.
            // A completed right drag belongs to pan; a fresh click or keyboard menu still opens.
            if ((_rightPending || _suppressPanMenu) && e.TryGetPosition(this, out var contextPoint))
                e.Handled = true;
        }, global::Avalonia.Interactivity.RoutingStrategies.Tunnel);
        LostFocus += (_, _) =>
        {
            Trace("focus-lost");
            if (_pointer?.Captured == this)
                CancelGesture();
        };
    }
    private void Trace(string stage) =>
        Services.CanvasInputTrace.Write(
            $"canvas {stage} pending={_rightPending} pan={_rightPan} releasing={_release} capture={_pointer?.Captured?.GetType().Name} menu={ContextMenu?.IsOpen}");
    internal void TraceMenu(ContextMenu menu)
    {
        if (!Services.CanvasInputTrace.Enabled)
            return;
        menu.Opened += async (_, _) =>
        {
            Trace("menu-opened");
            await Task.Delay(100);
            if (!menu.IsOpen || _disposed || TopLevel.GetTopLevel(this) is null)
                return;
            var root = TopLevel.GetTopLevel(menu);
            Services.CanvasInputTrace.Write(
                $"menu layout open={menu.IsOpen} bounds={menu.Bounds} maxHeight={menu.MaxHeight} clickScreen={this.PointToScreen(_rightStart)} menuScreen={(root is null ? default : menu.PointToScreen(default))} template={menu.Template is not null} items={menu.Items.Count} visible={menu.IsVisible} root={root?.GetType().Name} rootBounds={root?.Bounds} client={root?.ClientSize}");
        };
        menu.Closed += (_, _) => Trace("menu-closed");
    }
    private void TraceRootPressed(object? sender, PointerPressedEventArgs e)
    {
        if (!IsEffectivelyVisible || !new Rect(Bounds.Size).Contains(e.GetPosition(this)))
            return;
        Services.CanvasInputTrace.Write(
            $"root press route={e.Route} kind={e.GetCurrentPoint(this).Properties.PointerUpdateKind} handled={e.Handled} source={e.Source?.GetType().Name} point={e.GetPosition(this)}");
    }
    private void TraceRootReleased(object? sender, PointerReleasedEventArgs e)
    {
        if (!IsEffectivelyVisible || !new Rect(Bounds.Size).Contains(e.GetPosition(this)))
            return;
        Services.CanvasInputTrace.Write(
            $"root release route={e.Route} button={e.InitialPressMouseButton} kind={e.GetCurrentPoint(this).Properties.PointerUpdateKind} handled={e.Handled} source={e.Source?.GetType().Name} point={e.GetPosition(this)}");
    }
    private void Attach()
    {
        if (_disposed || _attached)
            return;
        _attached = true;
        _inputRoot = TopLevel.GetTopLevel(this);
        if (_inputRoot is { } inputRoot)
        {
            inputRoot.ScalingChanged += OnScalingChanged;
            inputRoot.AddHandler(KeyDownEvent, RadialKeyDown, global::Avalonia.Interactivity.RoutingStrategies.Tunnel, true);
            inputRoot.AddHandler(KeyUpEvent, RadialKeyUp, global::Avalonia.Interactivity.RoutingStrategies.Tunnel, true);
            if (inputRoot is Window inputWindow)
                inputWindow.Deactivated += RadialWindowDeactivated;
        }
        if (Services.CanvasInputTrace.Enabled && TopLevel.GetTopLevel(this) is { } root)
        {
            _traceRoot = root;
            root.AddHandler(
                PointerPressedEvent,
                TraceRootPressed,
                global::Avalonia.Interactivity.RoutingStrategies.Tunnel | global::Avalonia.Interactivity.RoutingStrategies.Bubble,
                true);
            root.AddHandler(
                PointerReleasedEvent,
                TraceRootReleased,
                global::Avalonia.Interactivity.RoutingStrategies.Tunnel | global::Avalonia.Interactivity.RoutingStrategies.Bubble,
                true);
            Services.CanvasInputTrace.Write($"attached executable={Environment.ProcessPath}");
        }
        _presenter.Attach(this);
        _document.SetRenderScheduler(ScheduleRender);
        _session.RenderCacheBuildRequested += CacheRequested;
        _document.AttachRenderResources();
        Resize();
    }
    private void Detach()
    {
        if (_inputRoot is { } inputRoot)
        {
            inputRoot.ScalingChanged -= OnScalingChanged;
            inputRoot.RemoveHandler(KeyDownEvent, RadialKeyDown);
            inputRoot.RemoveHandler(KeyUpEvent, RadialKeyUp);
            if (inputRoot is Window inputWindow)
                inputWindow.Deactivated -= RadialWindowDeactivated;
            _inputRoot = null;
        }
        _radialModifierKeys.Clear();
        if (_traceRoot is { } root)
        {
            root.RemoveHandler(PointerPressedEvent, TraceRootPressed);
            root.RemoveHandler(PointerReleasedEvent, TraceRootReleased);
            _traceRoot = null;
        }
        if (!_attached)
            return;
        _attached = false;
        CancelGesture();
        _viewportTimer.Stop();
        _cacheTimer.Stop();
        _document.SetRenderScheduler(null);
        _session.RenderCacheBuildRequested -= CacheRequested;
        _presenter.Detach();
        _document.DetachRenderResources();
    }
    private void Resize()
    {
        if (!_attached || Bounds.Width <= 0 || Bounds.Height <= 0)
            return;
        _document.CancelViewportInteractionPreview();
        // Render at the monitor's physical pixels; the view and all input stay in DIPs. Layout rounds Bounds to
        // whole pixels (1000.8 DIPs at 125% = 1251 pixels), so the surface matches what the compositor shows.
        var scale = TopLevel.GetTopLevel(this)?.RenderScaling ?? 1.0;
        _document.SetViewportSize(Bounds.Width, Bounds.Height);
        _document.SetRenderSize(Bounds.Width, Bounds.Height, scale);
        _document.RequestRender();
    }
    private void OnScalingChanged(object? sender, EventArgs e) => Resize();
    public override void Render(DrawingContext context)
    {
        base.Render(context);
        context.FillRectangle(Brushes.Black, new Rect(Bounds.Size));
        _presenter.Render(context, new Rect(Bounds.Size));
    }
    private void ScheduleRender(Action flush)
    {
        if (_disposed || !_attached)
            return;
        _flush = flush;
        if (_scheduled)
            return;
        _scheduled = true;
        RequestFrame();
    }
    // Renders and pointer flushes run once per display frame. Posting them at Render priority instead
    // rendered once per input event, faster than the display could show.
    private bool _frameRequested;
    private void RequestFrame()
    {
        if (_frameRequested)
            return;
        _frameRequested = true;
        if (TopLevel.GetTopLevel(this) is { } top)
            top.RequestAnimationFrame(_ => OnFrame());
        else
            Dispatcher.UIThread.Post(OnFrame, DispatcherPriority.Render);
    }
    private void OnFrame()
    {
        _frameRequested = false;
        if (!_attached || _disposed)
        {
            _scheduled = false;
            _flush = null;
            return;
        }
        // The pointer first, so the overlay it requests is drawn in this frame instead of the next.
        if (_pointerScheduled)
            FlushPointer();
        if (!_scheduled)
            return;
        _scheduled = false;
        var render = _flush;
        _flush = null;
        render?.Invoke();
    }
    private void CacheRequested(object? sender, EventArgs e) => ScheduleCache();
    // Preparation also runs during wheel gestures (at Background priority, after input), so the tiles for a
    // new zoom step can be built between notches. The view is refreshed when it first becomes ready, when
    // preparation finishes, and at most every RefreshInterval in between, never during a snapshot preview.
    // Refreshing after every 9 ms slice used to redraw the whole frame continuously while caches built.
    private static readonly TimeSpan CacheRefreshInterval = TimeSpan.FromMilliseconds(250);
    private long _lastCacheRefresh;
    private void ScheduleCache()
    {
        if (!_attached || _disposed || _cacheScheduled)
            return;
        _cacheScheduled = true;
        Dispatcher.UIThread.Post(() =>
        {
            _cacheScheduled = false;
            if (!_attached || _disposed)
                return;
            var wasVisibleReady = _session.IsInitialViewReady && _session.HasPresentedScene;
            var start = Stopwatch.GetTimestamp();
            bool pending;
            do
            {
                pending = _session.PrepareRenderCacheStep();
            } while (pending
                && !_session.IsRenderCachePreparationWaiting
                && Stopwatch.GetElapsedTime(start).TotalMilliseconds < 9);
            var becameReady = !wasVisibleReady && _session.IsInitialViewReady;
            var refreshDue = _lastCacheRefresh == 0 || Stopwatch.GetElapsedTime(_lastCacheRefresh) >= CacheRefreshInterval;
            if (!_session.IsViewportInteractionActive && (!pending || becameReady || refreshDue))
            {
                _lastCacheRefresh = Stopwatch.GetTimestamp();
                _document.RequestRenderCacheRefresh();
            }
            if (pending)
            {
                if (_session.IsRenderCachePreparationWaiting)
                    _cacheTimer.Start();
                else
                    ScheduleCache();
            }
        }, DispatcherPriority.Background);
    }
    private static CadPointD Cad(Point point) => new(point.X, point.Y);
    internal static CadCanvasInputModifiers Modifiers(KeyModifiers modifiers) =>
        (modifiers.HasFlag(KeyModifiers.Control) ? CadCanvasInputModifiers.Control : 0) |
        (modifiers.HasFlag(KeyModifiers.Shift) ? CadCanvasInputModifiers.Shift : 0) |
        (modifiers.HasFlag(KeyModifiers.Alt) ? CadCanvasInputModifiers.Alt : 0);
    private void Apply(CadCanvasInteractionResult result)
    {
        if (result.CaptureMouse)
            _pointer?.Capture(this);
        if (result.ReleaseMouseCapture)
            ReleaseCapture();
        Cursor = (result.Cursor ?? _document.CanvasCursor) switch
        {
            CadCanvasCursorKind.Hand => HandCursor,
            CadCanvasCursorKind.Cross => CrossCursor,
            _ => ArrowCursor
        };
        UpdateCursorBadge();
    }
    private void Pressed(object? sender, PointerPressedEventArgs e)
    {
        Services.CanvasInputTrace.Write($"canvas press kind={e.GetCurrentPoint(this).Properties.PointerUpdateKind} point={e.GetPosition(this)}");
        Focus();
        _pointer = e.Pointer;
        _document.CompleteViewportInteractionPreview();
        var point = e.GetPosition(this);
        FlushPointer(point);
        var kind = e.GetCurrentPoint(this).Properties.PointerUpdateKind;
        if (kind == PointerUpdateKind.RightButtonPressed)
        {
            _suppressPanMenu = false;
            _rightPending = true;
            _rightStart = point;
            _pointer.Capture(this);
            UpdateCursorBadge();
            e.Handled = true;
            return;
        }
        if (kind == PointerUpdateKind.MiddleButtonPressed && e.ClickCount == 2 &&
            !_document.UserSettings.Interaction.RadialMenu.IsEnabled)
        {
            // Without the radial menu, a middle double-click frames the drawing, as in the WPF host.
            _document.FitToWindow();
            UpdateCursorBadge();
            e.Handled = true;
            return;
        }
        if (kind == PointerUpdateKind.MiddleButtonPressed && _document.UserSettings.Interaction.RadialMenu.IsEnabled)
        {
            _radial.Show(point, e.KeyModifiers);
            UpdateCursorBadge();
            _pointer.Capture(this);
            e.Handled = true;
            return;
        }
        if (kind == PointerUpdateKind.LeftButtonPressed && e.ClickCount == 2 && _document.CanActivateDoubleClickObjectOrSpace)
        {
            var result = _document.HandleDoubleClick(Cad(point));
            if (!result.Handled)
                result = _document.OpenOleObjectAt(Cad(point));
            if (result.Handled)
            {
                Apply(result);
                e.Handled = true;
                return;
            }
        }
        var button = kind == PointerUpdateKind.MiddleButtonPressed ? CadCanvasPointerButton.Middle : CadCanvasPointerButton.Left;
        var interaction = _document.PointerDown(Cad(point), button,
            button == CadCanvasPointerButton.Left && _spaceHeld, Modifiers(e.KeyModifiers));
        Apply(interaction);
        e.Handled = interaction.Handled;
    }
    private void Moved(object? sender, PointerEventArgs e)
    {
        _pointer = e.Pointer;
        _pendingPointer = e.GetPosition(this);
        if (_radial.IsVisible)
        {
            _radial.SetModifiers(e.KeyModifiers);
            _radial.Move(_pendingPointer);
            e.Handled = true;
            return;
        }
        if (_rightPending && !_rightPan && Math.Sqrt(Math.Pow(_pendingPointer.X - _rightStart.X, 2) + Math.Pow(_pendingPointer.Y - _rightStart.Y, 2)) > 4)
        {
            _rightPan = true;
            _suppressPanMenu = true;
            Apply(_document.PointerDown(Cad(_rightStart), CadCanvasPointerButton.Right, true, Modifiers(e.KeyModifiers)));
        }
        if (_pointerScheduled)
            return;
        _pointerScheduled = true;
        RequestFrame();
    }
    private void FlushPointer(Point? point = null)
    {
        if (point is { } value)
            _pendingPointer = value;
        if (!_pointerScheduled && point is null)
            return;
        _pointerScheduled = false;
        Apply(_document.PointerMove(Cad(_pendingPointer)));
        PointerPositionChanged?.Invoke(_pendingPointer);
    }
    private void Released(object? sender, PointerReleasedEventArgs e)
    {
        Trace($"release button={e.InitialPressMouseButton} kind={e.GetCurrentPoint(this).Properties.PointerUpdateKind}");
        var point = e.GetPosition(this);
        if (_radial.IsVisible && e.InitialPressMouseButton == MouseButton.Middle)
        {
            _radial.Complete(point);
            ReleaseCapture();
            e.Handled = true;
            return;
        }
        FlushPointer(point);
        var button = e.InitialPressMouseButton switch
        {
            MouseButton.Right => CadCanvasPointerButton.Right,
            MouseButton.Middle => CadCanvasPointerButton.Middle,
            _ => CadCanvasPointerButton.Left
        };
        if (button == CadCanvasPointerButton.Right)
        {
            var wasClick = _rightPending && !_rightPan;
            var wasPan = _rightPan;
            _rightPending = _rightPan = false;
            _suppressPanMenu = true;
            if (!wasPan)
            {
                ReleaseCapture();
                UpdateCursorBadge();
                // Pointer capture can prevent Win32's synthesized ContextRequested
                // from reaching this canvas. Open the menu on a completed click.
                if (wasClick && new Rect(Bounds.Size).Contains(point) && ContextMenu is { } menu)
                {
                    // Pointer placement uses the standard menu anchor/gravity rather
                    // than centering a large popup on our one-pixel anchor rectangle.
                    menu.Placement = PlacementMode.Pointer;
                    menu.PlacementRect = null;
                    menu.MaxHeight = ContextMenuHeight(point);
                    menu.Open(this);
                    e.Handled = true;
                    Trace("menu-open-returned");
                }
                return;
            }
        }
        var result = _document.PointerUp(Cad(point), button);
        Apply(result);
        e.Handled = result.Handled;
    }
    private double ContextMenuHeight(Point point)
    {
        const double maximum = 560;
        if (TopLevel.GetTopLevel(this) is not { } root)
            return maximum;
        var screenPoint = this.PointToScreen(point);
        var clientPoint = this.TranslatePoint(point, root) ?? point;
        var below = root.ClientSize.Height - clientPoint.Y - 8;
        var above = clientPoint.Y - 8;
        if (root.Screens?.ScreenFromPoint(screenPoint) is { } screen)
        {
            below = Math.Min(below, (screen.WorkingArea.Bottom - screenPoint.Y) / screen.Scaling - 8);
            above = Math.Min(above, (screenPoint.Y - screen.WorkingArea.Y) / screen.Scaling - 8);
        }
        // Prefer opening downwards. Near the bottom, leave enough space for the
        // platform positioner to flip upwards without sliding far from the click.
        return Math.Clamp(below >= 240 ? below : Math.Max(above, below), 64, maximum);
    }
    private void Wheel(object? sender, PointerWheelEventArgs e)
    {
        if (Math.Abs(e.Delta.Y) < double.Epsilon)
            return;
        if (_radial.IsVisible)
        {
            _radial.Wheel(e.Delta.Y);
            e.Handled = true;
            return;
        }
        var point = e.GetPosition(this);
        FlushPointer(point);
        var result = _document.MouseWheel(Cad(point), (int)(e.Delta.Y * 120));
        Apply(result);
        e.Handled = result.Handled;
        _viewportTimer.Stop();
        _viewportTimer.Start();
    }
    public void Cancel()
    {
        if (_radial.IsVisible)
        {
            CancelGesture();
            return;
        }
        Apply(_document.CancelInteraction(CancelGesture));
    }
    private void CancelGesture()
    {
        _rightPending = _rightPan = false;
        _pointerScheduled = false;
        _radial.Close();
        Apply(_document.CancelCapturedPointerGesture());
        _document.CancelViewportInteractionPreview();
        ReleaseCapture();
    }
    private void ReleaseCapture()
    {
        _release = true;
        try
        {
            if (_pointer?.Captured == this)
                _pointer.Capture(null);
        }
        finally { _release = false; }
    }
    private bool _spaceHeld;
    private void SpaceReleased(object? sender, KeyEventArgs e)
    {
        if (e.Key == Key.Space)
            _spaceHeld = false;
    }
    private void Keys(object? sender, KeyEventArgs e)
    {
        if (_radial.IsVisible)
        {
            RadialKeyDown(sender, e);
            return;
        }
        // Holding Space turns a left drag into a pan (unless Space is bound to a canvas shortcut).
        if (e.Key == Key.Space && e.KeyModifiers == KeyModifiers.None &&
            Services.AvaloniaShortcuts.Find(CadShortcutScope.Canvas, e.Key, e.KeyModifiers) is null)
        {
            _spaceHeld = true;
            e.Handled = true;
            return;
        }
        // Gestures and their semantics are shared with the WPF canvas; an unhandled Tab leaves the canvas.
        if (e.Handled || Services.AvaloniaShortcuts.Find(CadShortcutScope.Canvas, e.Key, e.KeyModifiers) is not { } shortcut)
            return;
        if (TryExecuteEditorShortcutAction(shortcut.Action, Services.CadConfirmationKeys.IsRepeat(e)))
        {
            e.Handled = true;
            return;
        }
        var result = _document.HandleShortcut(shortcut, Services.CadConfirmationKeys.IsRepeat(e), CancelGesture);
        Apply(result);
        e.Handled = result.Handled;
    }
    private bool TryExecuteEditorShortcutAction(CadShortcutAction action, bool isRepeat)
    {
        CadRadialMenuAction? radial = action switch
        {
            CadShortcutAction.CreateBlock => CadRadialMenuAction.CreateBlock,
            CadShortcutAction.BooleanUnion => CadRadialMenuAction.BooleanUnion,
            CadShortcutAction.BooleanIntersection => CadRadialMenuAction.BooleanIntersection,
            CadShortcutAction.BooleanDifference => CadRadialMenuAction.BooleanDifference,
            _ => null
        };
        if (radial is null)
            return false;
        if (!isRepeat && _radialAction is { } command && command.CanExecute(radial.Value))
            command.Execute(radial.Value);
        return true;
    }
    private static KeyModifiers RadialModifier(Key key) => key switch
    {
        Key.LeftShift or Key.RightShift => KeyModifiers.Shift,
        Key.LeftCtrl or Key.RightCtrl => KeyModifiers.Control,
        Key.LeftAlt or Key.RightAlt => KeyModifiers.Alt,
        _ => KeyModifiers.None
    };
    private KeyModifiers UpdateRadialModifiers(KeyEventArgs e, bool pressed)
    {
        var modifier = RadialModifier(e.Key);
        if (modifier == KeyModifiers.None)
            return e.KeyModifiers;
        if (pressed)
            _radialModifierKeys.Add(e.Key);
        else
            _radialModifierKeys.Remove(e.Key);
        // KeyUp's snapshot can still include the released key. Clear that family
        // explicitly, retaining it only while its opposite key is still held.
        var held = _radialModifierKeys.Any(key => RadialModifier(key) == modifier);
        return (e.KeyModifiers & ~modifier) | (held ? modifier : KeyModifiers.None);
    }
    private void RadialKeyDown(object? sender, KeyEventArgs e)
    {
        var modifiers = UpdateRadialModifiers(e, true);
        if (!_radial.IsVisible)
            return;
        if (e.Key == Key.Escape)
            CancelGesture();
        else
            _radial.SetModifiers(modifiers);
        Services.CanvasInputTrace.Write($"radial key-down key={e.Key} reported={e.KeyModifiers} effective={modifiers} gesture={_radial.Gesture}");
        e.Handled = true;
    }
    private void RadialKeyUp(object? sender, KeyEventArgs e)
    {
        var modifiers = UpdateRadialModifiers(e, false);
        if (!_radial.IsVisible)
            return;
        _radial.SetModifiers(modifiers);
        Services.CanvasInputTrace.Write($"radial key-up key={e.Key} reported={e.KeyModifiers} effective={modifiers} gesture={_radial.Gesture}");
        e.Handled = true;
    }
    private void RadialWindowDeactivated(object? sender, EventArgs e)
    {
        _radialModifierKeys.Clear();
        if (_radial.IsVisible || _pointer?.Captured == this || _rightPending || _rightPan)
            CancelGesture();
    }
    public void Dispose()
    {
        if (_disposed)
            return;
        Detach();
        _disposed = true;
        _presenter.Dispose();
        _document.PropertyChanged -= BadgeChanged;
        _viewportTimer.Stop();
        _cacheTimer.Stop();
        _radial.Close();
    }
}

