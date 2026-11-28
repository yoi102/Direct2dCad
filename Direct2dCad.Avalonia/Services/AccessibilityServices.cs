using System.Runtime.InteropServices;
using DialogHostAvalonia;
using Direct2dCad.ViewModels.Services.Platform.Notifications;
using global::Avalonia;
using global::Avalonia.Automation;
using global::Avalonia.Automation.Peers;
using global::Avalonia.Controls;
using global::Avalonia.Data;
using global::Avalonia.Layout;
using global::Avalonia.Media;
using global::Avalonia.Platform;
using global::Avalonia.Threading;

namespace Direct2dCad.Avalonia.Services;

/// <summary>
/// Names icon-only buttons after their tooltip. A button whose content is text keeps that text as
/// its name; an explicit AutomationProperties.Name always wins because this sets a style value.
/// </summary>
internal static class AccessibleButtonNames
{
    private static bool _installed;

    public static void Install()
    {
        if (_installed) return;
        _installed = true;
        ToolTip.TipProperty.Changed.AddClassHandler<Button>((button, _) => Update(button));
        ContentControl.ContentProperty.Changed.AddClassHandler<Button>((button, _) => Update(button));
    }

    internal static void Update(Button button)
    {
        var name = HasText(button.Content) ? null : ToolTip.GetTip(button) as string;
        button.SetValue(AutomationProperties.NameProperty, string.IsNullOrWhiteSpace(name) ? null : name, BindingPriority.Style);
    }

    private static bool HasText(object? content) => content switch
    {
        string text => HasReadableText(text),
        TextBlock text => HasReadableText(text.Text),
        Panel panel => panel.Children.Any(child => HasText(child)),
        _ => false
    };

    // Pure symbol glyphs like "×" or "↓" are icon-only and should inherit their tooltip as accessible name.
    private static bool HasReadableText(string? text) =>
        !string.IsNullOrWhiteSpace(text) && text.Any(char.IsLetterOrDigit);
}

/// <summary>
/// Speaks announcements through a hidden live region in the main window: Avalonia raises the UI
/// Automation LiveRegionChanged event when the name of an element whose LiveSetting is not Off changes.
/// Avalonia has no notification event, so without a main window the announcement is dropped.
/// </summary>
internal sealed class AccessibilityAnnouncer(IMainWindowAccessor windows) : IAccessibilityAnnouncer
{
    internal const string RegionAutomationId = "AccessibilityAnnouncement";
    private TextBlock? _region;

    public void Announce(string message, AccessibilityAnnouncementPriority priority = AccessibilityAnnouncementPriority.Polite)
    {
        if (string.IsNullOrWhiteSpace(message)) return;
        var text = message.Trim();
        if (Dispatcher.UIThread.CheckAccess()) Show(text, priority);
        else Dispatcher.UIThread.Post(() => Show(text, priority), DispatcherPriority.Background);
    }

    private void Show(string message, AccessibilityAnnouncementPriority priority)
    {
        if (Region() is not { } region) return;
        AutomationProperties.SetLiveSetting(
            region, priority == AccessibilityAnnouncementPriority.Assertive ? AutomationLiveSetting.Assertive : AutomationLiveSetting.Polite);
        // Clearing first makes a repeated message a change, so it is spoken again.
        AutomationProperties.SetName(region, null);
        region.Text = message;
        AutomationProperties.SetName(region, message);
    }

    private TextBlock? Region()
    {
        if (_region is not null && TopLevel.GetTopLevel(_region) is not null) return _region;
        if (windows.Window?.Content is not DialogHost { Content: Panel root }) return null;
        _region = new TextBlock
        {
            Width = 1,
            Height = 1,
            Opacity = 0,
            IsHitTestVisible = false,
            Focusable = false,
            ClipToBounds = true,
            HorizontalAlignment = HorizontalAlignment.Left,
            VerticalAlignment = VerticalAlignment.Top
        };
        AutomationProperties.SetAutomationId(_region, RegionAutomationId);
        root.Children.Add(_region);
        // The live region event needs a peer even when no client has walked to this element yet.
        ControlAutomationPeer.CreatePeerForElement(_region);
        return _region;
    }
}

/// <summary>
/// Neither Fluent nor Material.Avalonia ships a high-contrast theme, so while Windows high contrast is
/// on, the brushes the app's own views use are replaced by the Windows system colours.
/// </summary>
internal static partial class HighContrastPalette
{
    private enum Role { Window = 5, WindowText = 8, Highlight = 13, HighlightText = 14, GrayText = 17 }

    private static readonly object Missing = new();
    private static readonly Dictionary<string, object?> Replaced = new(StringComparer.Ordinal);

    private static readonly (string Key, Role Role)[] Brushes =
    [
        ("MaterialBackgroundBrush", Role.Window), ("MaterialPaperBrush", Role.Window), ("MaterialCardBackgroundBrush", Role.Window),
        ("CadPanelBrush", Role.Window), ("CadDockHeaderBrush", Role.Window), ("CadTitleBarBrush", Role.Window),
        ("CadChatUserBrush", Role.Window), ("CadChatToolBrush", Role.Window), ("CadChatErrorBrush", Role.Window), ("CadChatAssistantBrush", Role.Window),
        ("CadSetupBannerBrush", Role.Window), ("CadApprovalBannerBrush", Role.Window),
        ("MaterialBodyBrush", Role.WindowText), ("MaterialBodyLightBrush", Role.WindowText), ("MaterialDividerBrush", Role.WindowText),
        ("SystemControlErrorTextForegroundBrush", Role.WindowText), ("CadTitleBarForegroundBrush", Role.WindowText),
        ("CadErrorTextBrush", Role.WindowText), ("CadWarningTextBrush", Role.WindowText), ("CadActivityTextBrush", Role.WindowText),
        ("CadSetupBannerBorderBrush", Role.WindowText), ("CadApprovalBannerBorderBrush", Role.WindowText),
        ("CadRibbonAccentBrush", Role.Highlight), ("MaterialSelectionBrush", Role.Highlight), ("CadSelectionBrush", Role.Highlight), ("DockTargetIndicatorBrush", Role.Highlight),
        ("CadSelectionForegroundBrush", Role.HighlightText),
    ];

    public static bool IsActive(global::Avalonia.Application application) =>
        application.PlatformSettings?.GetColorValues().ContrastPreference == ColorContrastPreference.High;

    /// <summary>Applies or removes the system palette; returns whether the system background is dark.</summary>
    public static bool? Apply(global::Avalonia.Application application, bool highContrast)
    {
        foreach (var (key, original) in Replaced)
        {
            if (ReferenceEquals(original, Missing)) application.Resources.Remove(key);
            else application.Resources[key] = original;
        }
        Replaced.Clear();
        if (!highContrast || !OperatingSystem.IsWindows()) return null;
        foreach (var (key, role) in Brushes)
        {
            Replaced[key] = application.Resources.TryGetValue(key, out var existing) ? existing : Missing;
            application.Resources[key] = new SolidColorBrush(SystemColor(role));
        }
        var window = SystemColor(Role.Window);
        return 0.2126 * window.R + 0.7152 * window.G + 0.0722 * window.B < 128;
    }

    private static Color SystemColor(Role role)
    {
        var value = GetSysColor((int)role);
        return Color.FromRgb((byte)(value & 0xFF), (byte)((value >> 8) & 0xFF), (byte)((value >> 16) & 0xFF));
    }

    [LibraryImport("user32.dll")]
    private static partial uint GetSysColor(int index);
}
