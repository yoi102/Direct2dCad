using Avalonia.Controls;
using Avalonia.Threading;
using Direct2dCad.Lang;
using Direct2dCad.ViewModels.Services.Input;

namespace Direct2dCad.Avalonia.Views;

public partial class StatusControls : UserControl
{
    public StatusControls()
    {
        InitializeComponent();
        AttachedToVisualTree += OnAttached;
        DetachedFromVisualTree += OnDetached;
        CadUiText.Track(this, static view => view.PostRefreshToolTips());
    }

    private void OnAttached(object? sender, global::Avalonia.VisualTreeAttachmentEventArgs e)
    {
        CadShortcuts.Changed += OnShortcutsChanged;
        RefreshToolTips();
    }

    private void OnDetached(object? sender, global::Avalonia.VisualTreeAttachmentEventArgs e)
    {
        CadShortcuts.Changed -= OnShortcutsChanged;
    }

    private void OnShortcutsChanged(object? sender, EventArgs e) => PostRefreshToolTips();

    private void PostRefreshToolTips()
    {
        if (Dispatcher.UIThread.CheckAccess())
            RefreshToolTips();
        else
            Dispatcher.UIThread.Post(RefreshToolTips);
    }

    private void RefreshToolTips()
    {
        SetTip(GridTypeSelector, "Grid", "canvas.ToggleGridDisplay");
        SetTip(GridSnapToggle, "GridSnap", "canvas.ToggleGridSnap");
        SetTip(ObjectSnapToggle, "ObjectSnap", "canvas.ToggleObjectSnap");
        SetTip(OrthoToggle, "Ortho", "canvas.ToggleOrtho");
        SetTip(PolarToggle, "Polar", "canvas.TogglePolar");
    }

    private static void SetTip(Control control, string resourceKey, string shortcutId)
    {
        var label = CadUiText.Get(resourceKey);
        var gesture = CadShortcuts.GetDisplayGesture(shortcutId);
        ToolTip.SetTip(control, string.IsNullOrEmpty(gesture) ? label : $"{label} ({gesture})");
    }
}
