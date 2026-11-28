using System.Windows;
using System.Windows.Media;

namespace Direct2dCad.wpf.Services.Application;

/// <summary>
/// Theme-aware status text colours that keep at least 4.5:1 contrast on the panels of both base
/// themes, and the Windows high-contrast palette that replaces the Material and MahApps theme
/// brushes while high contrast is on. Material Design's PaletteHelper writes its brushes into the
/// top level of the application resources, so the overrides live there too and are re-applied
/// after every theme change.
/// </summary>
internal sealed class CadAccessibleTheme
{
    public const string ErrorTextBrushKey = "Cad.Brush.ErrorText";
    public const string WarningTextBrushKey = "Cad.Brush.WarningText";
    public const string ActivityTextBrushKey = "Cad.Brush.ActivityText";
    public const string ChatAssistantBackgroundBrushKey = "Cad.Brush.ChatAssistantBackground";
    public const string ChatUserBackgroundBrushKey = "Cad.Brush.ChatUserBackground";
    public const string ChatToolBackgroundBrushKey = "Cad.Brush.ChatToolBackground";
    public const string ChatErrorBackgroundBrushKey = "Cad.Brush.ChatErrorBackground";
    public const string SetupBannerBackgroundBrushKey = "Cad.Brush.SetupBannerBackground";
    public const string SetupBannerBorderBrushKey = "Cad.Brush.SetupBannerBorder";
    public const string ApprovalBannerBackgroundBrushKey = "Cad.Brush.ApprovalBannerBackground";
    public const string ApprovalBannerBorderBrushKey = "Cad.Brush.ApprovalBannerBorder";

    private enum SystemRole { Window, WindowText, Highlight, HighlightText, GrayText }

    private static readonly (string Key, SystemRole Role)[] HighContrastBrushes =
    [
        .. Keys(SystemRole.Window,
            "MaterialDesign.Brush.Background", "MaterialDesign.Brush.Card.Background", "MaterialDesign.Brush.ToolBar.Background",
            "MaterialDesign.Brush.StatusBar.Background", "MaterialDesign.Brush.ToolTip.Background", "MaterialDesign.Brush.ComboBox.DropDown.Background",
            "MaterialDesign.Brush.Chip.Background", "MaterialDesign.Brush.SnackBar.Background", "MaterialDesignPaper", "MaterialDesignBackground",
            "MaterialDesignCardBackground", "MaterialDesignToolBarBackground", "MaterialDesignToolTipBackground",
            "MahApps.Brushes.ThemeBackground", "MahApps.Brushes.Window.Background", "MahApps.Brushes.Control.Background",
            "MahApps.Brushes.Menu.Background", "MahApps.Brushes.ContextMenu.Background", "MahApps.Brushes.SubMenu.Background",
            "MahApps.Brushes.MenuItem.Background", "MahApps.Brushes.Flyout.Background", "MahApps.Brushes.WindowTitle.NonActive",
            "AppEditorBg", ChatAssistantBackgroundBrushKey, ChatUserBackgroundBrushKey, ChatToolBackgroundBrushKey,
            ChatErrorBackgroundBrushKey, SetupBannerBackgroundBrushKey, ApprovalBannerBackgroundBrushKey),
        .. Keys(SystemRole.WindowText,
            "MaterialDesign.Brush.Foreground", "MaterialDesign.Brush.ForegroundLight", "MaterialDesign.Brush.Header.Foreground",
            "MaterialDesign.Brush.StatusBar.Foreground", "MaterialDesign.Brush.SnackBar.Foreground", "MaterialDesign.Brush.SnackBar.MouseOver",
            "MaterialDesign.Brush.Separator.Background",
            "MaterialDesign.Brush.TextBox.Border", "MaterialDesign.Brush.TextBox.OutlineBorder", "MaterialDesign.Brush.TextBox.OutlineInactiveBorder",
            "MaterialDesign.Brush.ComboBox.Border", "MaterialDesign.Brush.ComboBox.OutlineBorder", "MaterialDesign.Brush.ComboBox.OutlineInactiveBorder",
            "MaterialDesign.Brush.Card.Border", "MaterialDesign.Brush.CheckBox.Off", "MaterialDesign.Brush.CheckBox.UncheckedBorder",
            "MaterialDesign.Brush.RadioButton.Border", "MaterialDesign.Brush.RadioButton.Outline", "MaterialDesign.Brush.ScrollBar.Foreground",
            "MaterialDesign.Brush.TabControl.Divider", "MaterialDesign.Brush.ValidationError", "MaterialDesignValidationErrorBrush",
            "MaterialDesignBody", "MaterialDesignBodyLight", "MaterialDesignDivider", "MaterialDesignTextBoxBorder",
            "MahApps.Brushes.Text", "MahApps.Brushes.ThemeForeground", "MahApps.Brushes.Control.Border", "MahApps.Brushes.Separator",
            "MahApps.Brushes.Flyout.Foreground", "MahApps.Brushes.Button.Border",
            ErrorTextBrushKey, WarningTextBrushKey, ActivityTextBrushKey, SetupBannerBorderBrushKey, ApprovalBannerBorderBrushKey),
        .. Keys(SystemRole.Highlight,
            "MaterialDesign.Brush.Primary", "MaterialDesign.Brush.Primary.Light", "MaterialDesign.Brush.Primary.Dark",
            "MaterialDesign.Brush.Secondary", "MaterialDesign.Brush.Secondary.Light", "MaterialDesign.Brush.Secondary.Dark",
            "MaterialDesign.Brush.ListBoxItem.Selected", "MaterialDesign.Brush.ListView.Selected", "MaterialDesign.Brush.DataGrid.Selected",
            "MaterialDesign.Brush.RadioButton.Checked", "MaterialDesign.Brush.ToolBar.Item.Foreground",
            "MahApps.Brushes.Accent", "MahApps.Brushes.Accent2", "MahApps.Brushes.Accent3",
            "MahApps.Brushes.Accent4", "MahApps.Brushes.AccentBase", "MahApps.Brushes.Highlight", "MahApps.Brushes.WindowTitle"),
        .. Keys(SystemRole.HighlightText,
            "MaterialDesign.Brush.Primary.Foreground", "MaterialDesign.Brush.Primary.Light.Foreground", "MaterialDesign.Brush.Primary.Dark.Foreground",
            "MaterialDesign.Brush.Secondary.Foreground", "MaterialDesign.Brush.Secondary.Light.Foreground", "MaterialDesign.Brush.Secondary.Dark.Foreground",
            "MaterialDesign.Brush.ToolBar.Item.Background",
            "MahApps.Brushes.IdealForeground", "MahApps.Brushes.Selected.Foreground"),
        .. Keys(SystemRole.GrayText,
            "MaterialDesign.Brush.CheckBox.Disabled", "MaterialDesign.Brush.RadioButton.Disabled", "MaterialDesign.Brush.ComboBox.Disabled"),
    ];

    private static readonly object Missing = new();
    private readonly ResourceDictionary _resources;
    // Top-level values that the high-contrast brushes replaced, restored when high contrast ends.
    private readonly Dictionary<string, object> _replaced = new(StringComparer.Ordinal);

    public CadAccessibleTheme(ResourceDictionary resources) => _resources = resources ?? throw new ArgumentNullException(nameof(resources));

    public bool IsHighContrastApplied => _replaced.Count > 0;

    public static bool IsSystemWindowDark()
    {
        var window = SystemColors.WindowColor;
        return 0.2126 * window.R + 0.7152 * window.G + 0.0722 * window.B < 128;
    }

    /// <summary>Sets the status text brushes for the base theme, then the system palette when requested.</summary>
    public void Apply(bool isDarkTheme, bool highContrast)
    {
        RestoreTheme();
        SetBrush(ErrorTextBrushKey, isDarkTheme ? Color.FromRgb(0xFF, 0xA8, 0xA0) : Color.FromRgb(0xB0, 0x00, 0x20));
        SetBrush(WarningTextBrushKey, isDarkTheme ? Color.FromRgb(0xFF, 0xC8, 0x57) : Color.FromRgb(0x8A, 0x5A, 0x00));
        SetBrush(ActivityTextBrushKey, isDarkTheme ? Color.FromRgb(0x8C, 0xC8, 0xFF) : Color.FromRgb(0x0D, 0x5B, 0xB5));
        if (!highContrast) return;
        // Values set on this dictionary itself are put back; a brush of a merged theme dictionary is
        // uncovered again by removing the override, so it keeps following that dictionary.
        var topLevel = _resources.Keys.OfType<string>().ToHashSet(StringComparer.Ordinal);
        foreach (var (key, role) in HighContrastBrushes)
        {
            // Only replace brushes the loaded themes define, so no unused keys are introduced.
            if (_resources[key] is not Brush) continue;
            _replaced[key] = topLevel.Contains(key) ? _resources[key] : Missing;
            _resources[key] = SystemBrush(role);
        }
    }

    /// <summary>Puts back the theme brushes the high-contrast palette replaced.</summary>
    public void RestoreTheme()
    {
        foreach (var (key, value) in _replaced)
        {
            if (ReferenceEquals(value, Missing)) _resources.Remove(key);
            else _resources[key] = value;
        }
        _replaced.Clear();
    }

    private void SetBrush(string key, Color color)
    {
        var brush = new SolidColorBrush(color);
        brush.Freeze();
        _resources[key] = brush;
    }

    private static Brush SystemBrush(SystemRole role) => role switch
    {
        SystemRole.Window => SystemColors.WindowBrush,
        SystemRole.WindowText => SystemColors.WindowTextBrush,
        SystemRole.Highlight => SystemColors.HighlightBrush,
        SystemRole.HighlightText => SystemColors.HighlightTextBrush,
        _ => SystemColors.GrayTextBrush,
    };

    private static IEnumerable<(string, SystemRole)> Keys(SystemRole role, params string[] keys) => keys.Select(key => (key, role));
}
