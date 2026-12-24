using System.Globalization;
using System.Text.Json.Serialization;
using Direct2dCad.ViewModels.Services.Platform;
using Direct2dCad.ViewModels.Services.Platform.Notifications;
using global::Avalonia.Media;
using global::Avalonia.Styling;

namespace Direct2dCad.Avalonia.Services;

// Settings shared with the WPF host (user, workspace, toolbox, AI) use the stores in ViewModels.Services;
// this context only covers the Avalonia-specific dock files.
[JsonSerializable(typeof(NativeDockState))]
[JsonSourceGenerationOptions(WriteIndented = true)]
internal partial class SettingsJsonContext : JsonSerializerContext;

internal static class SettingsPath
{
    /// <summary>%APPDATA%\Direct2dCad\Avalonia unless DIRECT2DCAD_SETTINGS_DIRECTORY overrides it.</summary>
    public static CadSettingsLocation Location => CadSettingsLocation.Resolve(Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "Direct2dCad", "Avalonia"));
    /// <summary>The WPF host's preferences, adopted on the first Avalonia run.</summary>
    public static string WpfUserSettingsPath => WpfSettingsPath("user-settings.json");
    /// <summary>A file in the WPF host's settings directory, %APPDATA%\Direct2dCad (read only, until Avalonia saves its own).</summary>
    public static string WpfSettingsPath(string name) => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "Direct2dCad", name);
    /// <summary>The WPF host keeps AI settings under LocalApplicationData.</summary>
    public static string WpfAiSettingsPath => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Direct2dCad", "ai-assistant-settings.json");
    public static string Get(string name) => Location.GetPath(name);
    public static T? Read<T>(string name, System.Text.Json.Serialization.Metadata.JsonTypeInfo<T> type) => CadSettingsFile.Read(Get(name), type);
    public static void Write<T>(string name, T value, System.Text.Json.Serialization.Metadata.JsonTypeInfo<T> type) =>
        CadSettingsFile.WriteAtomically(Get(name), value, type);
}
internal sealed class ThemeService : IApplicationThemeService, IDisposable
{
    private global::Avalonia.Platform.IPlatformSettings? _platform;
    private bool _disposed;
    public bool IsDarkTheme { get; private set; }
    public Direct2dCad.Db.Cad.CadColor PrimaryColor { get; private set; }
    public Direct2dCad.Db.Cad.CadColor SecondaryColor { get; private set; }
    public ThemeService()
    {
        // Windows high contrast replaces the app's brushes with the system colours and follows their light or dark base.
        if (global::Avalonia.Application.Current?.PlatformSettings is { } platform)
        {
            _platform = platform;
            platform.ColorValuesChanged += OnColorValuesChanged;
        }
    }
    private void OnColorValuesChanged(object? sender, global::Avalonia.Platform.PlatformColorValues e)
    {
        if (!_disposed)
            global::Avalonia.Threading.Dispatcher.UIThread.Post(() =>
            {
                if (!_disposed && global::Avalonia.Application.Current is not null)
                    ApplyThemeLightDark(IsDarkTheme);
            });
    }
    public void Dispose()
    {
        if (_disposed)
            return;
        _disposed = true;
        if (_platform is { } platform)
        {
            platform.ColorValuesChanged -= OnColorValuesChanged;
            _platform = null;
        }
    }
    public void ToggleThemeLightDark() => ApplyThemeLightDark(!IsDarkTheme);
    public void ApplyThemeLightDark(bool dark)
    {
        IsDarkTheme = dark;
        var application = global::Avalonia.Application.Current!;
        var systemDark = HighContrastPalette.Apply(application, HighContrastPalette.IsActive(application));
        application.RequestedThemeVariant = (systemDark ?? dark) ? ThemeVariant.Dark : ThemeVariant.Light;
    }
    public void ApplyThemeColors(Direct2dCad.Db.Cad.CadColor primary, Direct2dCad.Db.Cad.CadColor secondary)
    {
        PrimaryColor = primary; SecondaryColor = secondary;
        if (global::Avalonia.Application.Current!.Styles.OfType<Material.Styles.Themes.CustomMaterialTheme>().FirstOrDefault() is { } material)
        {
            material.PrimaryColor = Color.FromArgb(primary.A, primary.R, primary.G, primary.B);
            material.SecondaryColor = Color.FromArgb(secondary.A, secondary.R, secondary.G, secondary.B);
        }
        if (global::Avalonia.Application.Current!.Styles.OfType<global::Avalonia.Themes.Fluent.FluentTheme>().FirstOrDefault() is { } theme)
            foreach (var variant in new[] { ThemeVariant.Dark, ThemeVariant.Light })
            {
                // The default palettes are resources, not entries in Palettes.
                // Copy their colors before overriding Accent; a blank palette makes every surface black.
                if (!theme.Palettes.TryGetValue(variant, out var palette))
                {
                    Color C(string name) =>
                        theme.TryGetResource(name, variant, out var value) && value is Color color
                            ? color
                            : throw new InvalidOperationException("Missing Fluent color: " + name);
                    palette = new global::Avalonia.Themes.Fluent.ColorPaletteResources
                    {
                        AltHigh = C("SystemAltHighColor"),
                        AltLow = C("SystemAltLowColor"),
                        AltMedium = C("SystemAltMediumColor"),
                        AltMediumHigh = C("SystemAltMediumHighColor"),
                        AltMediumLow = C("SystemAltMediumLowColor"),
                        BaseHigh = C("SystemBaseHighColor"),
                        BaseLow = C("SystemBaseLowColor"),
                        BaseMedium = C("SystemBaseMediumColor"),
                        BaseMediumHigh = C("SystemBaseMediumHighColor"),
                        BaseMediumLow = C("SystemBaseMediumLowColor"),
                        ChromeAltLow = C("SystemChromeAltLowColor"),
                        ChromeBlackHigh = C("SystemChromeBlackHighColor"),
                        ChromeBlackLow = C("SystemChromeBlackLowColor"),
                        ChromeBlackMedium = C("SystemChromeBlackMediumColor"),
                        ChromeBlackMediumLow = C("SystemChromeBlackMediumLowColor"),
                        ChromeDisabledHigh = C("SystemChromeDisabledHighColor"),
                        ChromeDisabledLow = C("SystemChromeDisabledLowColor"),
                        ChromeGray = C("SystemChromeGrayColor"),
                        ChromeHigh = C("SystemChromeHighColor"),
                        ChromeLow = C("SystemChromeLowColor"),
                        ChromeMedium = C("SystemChromeMediumColor"),
                        ChromeMediumLow = C("SystemChromeMediumLowColor"),
                        ChromeWhite = C("SystemChromeWhiteColor"),
                        ErrorText = C("SystemErrorTextColor"),
                        ListLow = C("SystemListLowColor"),
                        ListMedium = C("SystemListMediumColor"),
                        RegionColor = C("SystemRegionColor")
                    };
                    theme.Palettes[variant] = palette;
                }
                palette.AltHigh = variant == ThemeVariant.Dark ? Color.Parse("#212121") : Color.Parse("#FAFAFA");
                palette.RegionColor = variant == ThemeVariant.Dark ? Color.Parse("#252525") : Colors.White;
                palette.Accent = Color.FromArgb(primary.A, primary.R, primary.G, primary.B);
                var themed = global::Avalonia.Application.Current.Resources.ThemeDictionaries;
                if (!themed.TryGetValue(variant, out var dictionary) || dictionary is not global::Avalonia.Controls.ResourceDictionary resources)
                    themed[variant] = resources = new global::Avalonia.Controls.ResourceDictionary();
                var darkVariant = variant == ThemeVariant.Dark;
                resources["CadRibbonAccentBrush"] = new SolidColorBrush(ReadableAccent(primary, darkVariant));
                resources["CadTitleBarBrush"] = new SolidColorBrush(Color.FromRgb((byte)(primary.R * .55), (byte)(primary.G * .55), (byte)(primary.B * .55)));
                resources["CadTitleBarForegroundBrush"] = new SolidColorBrush(Colors.White);
                resources["CadSelectionBrush"] = new SolidColorBrush(
                    Color.FromArgb(darkVariant ? (byte)38 : (byte)24, primary.R, primary.G, primary.B));
                resources["CadSelectionForegroundBrush"] = new SolidColorBrush(darkVariant ? Colors.White : Color.Parse("#DD000000"));
                resources["CadErrorTextBrush"] = new SolidColorBrush(darkVariant ? Color.FromRgb(0xFF, 0xA8, 0xA0) : Color.FromRgb(0xB0, 0x00, 0x20));
                resources["CadWarningTextBrush"] = new SolidColorBrush(darkVariant ? Color.FromRgb(0xFF, 0xC8, 0x57) : Color.FromRgb(0x8A, 0x5A, 0x00));
                resources["CadActivityTextBrush"] = new SolidColorBrush(darkVariant ? Color.FromRgb(0x8C, 0xC8, 0xFF) : Color.FromRgb(0x0D, 0x5B, 0xB5));
                resources["CadChatUserBrush"] = new SolidColorBrush(Color.Parse("#243F51B5"));
                resources["CadChatToolBrush"] = new SolidColorBrush(Color.Parse("#1828A745"));
                resources["CadChatErrorBrush"] = new SolidColorBrush(Color.Parse("#20D32F2F"));
                resources["CadChatAssistantBrush"] = new SolidColorBrush(Color.Parse("#12000000"));
                resources["CadSetupBannerBrush"] = new SolidColorBrush(Color.Parse("#183F51B5"));
                resources["CadSetupBannerBorderBrush"] = new SolidColorBrush(Color.Parse("#603F51B5"));
                resources["CadApprovalBannerBrush"] = new SolidColorBrush(Color.Parse("#20FFA000"));
                resources["CadApprovalBannerBorderBrush"] = new SolidColorBrush(Color.Parse("#80FFA000"));
                resources["CadDockHeaderBrush"] = new SolidColorBrush(darkVariant ? Color.Parse("#303237") : Color.Parse("#E9E9ED"));
                resources["CadPanelBrush"] = new SolidColorBrush(darkVariant ? Color.Parse("#1F2023") : Color.Parse("#FAFAFA"));
                // Match the WPF Material/MahApps surface rather than Material.Avalonia's black backdrop.
                resources["MaterialBackgroundBrush"] = new SolidColorBrush(darkVariant ? Color.Parse("#212121") : Color.Parse("#FAFAFA"));
            }
        global::Avalonia.Application.Current.Resources["SecondaryAccentBrush"] = new SolidColorBrush(
            Color.FromArgb(secondary.A, secondary.R, secondary.G, secondary.B));
    }
    public void ApplyTheme(bool dark, Direct2dCad.Db.Cad.CadColor primary, Direct2dCad.Db.Cad.CadColor secondary)
    {
        ApplyThemeColors(primary, secondary);
        ApplyThemeLightDark(dark);
    }
    private static Color ReadableAccent(Direct2dCad.Db.Cad.CadColor primary, bool dark)
    {
        static double Channel(byte value) { var srgb = value / 255d; return srgb <= .04045 ? srgb / 12.92 : Math.Pow((srgb + .055) / 1.055, 2.4); }
        static double Luminance(Color color) => .2126 * Channel(color.R) + .7152 * Channel(color.G) + .0722 * Channel(color.B);
        var background = Luminance(dark ? Color.Parse("#212121") : Color.Parse("#FAFAFA"));
        var target = dark ? 255 : 0;
        for (var blend = dark ? .25 : 0; blend <= 1.001; blend += .05)
        {
            byte Mix(byte channel) => (byte)Math.Round(channel * (1 - blend) + target * blend);
            var color = Color.FromRgb(Mix(primary.R), Mix(primary.G), Mix(primary.B));
            var foreground = Luminance(color);
            if ((Math.Max(foreground, background) + .05) / (Math.Min(foreground, background) + .05) >= 4.5) return color;
        }
        return dark ? Colors.White : Colors.Black;
    }
}
internal sealed class CultureService(ICadHostAccessor host) : IApplicationCultureService
{
    public void ChangeCulture(int lcid)
    {
        var culture = ResolveCulture(lcid);
        CultureInfo.CurrentCulture = CultureInfo.CurrentUICulture = culture;
        CultureInfo.DefaultThreadCurrentCulture = CultureInfo.DefaultThreadCurrentUICulture = culture;
        Loc.Refresh();
        host.RefreshLocalizedPanels();
    }

    public void ChangeCulture(string language)
    {
        var culture = CultureInfo.GetCultureInfo(language);
        CultureInfo.CurrentCulture = CultureInfo.CurrentUICulture = culture;
        CultureInfo.DefaultThreadCurrentCulture = CultureInfo.DefaultThreadCurrentUICulture = culture;
        Loc.Refresh();
        host.RefreshLocalizedPanels();
    }

    public int GetCurrentCultureLCID()
    {
        var ui = CultureInfo.CurrentUICulture;
        if (ui.Name.StartsWith("zh", StringComparison.OrdinalIgnoreCase))
            return 2052;
        if (ui.Name.StartsWith("ja", StringComparison.OrdinalIgnoreCase))
            return 1041;
        if (ui.Name.StartsWith("en", StringComparison.OrdinalIgnoreCase))
            return 1033;
        return ui.LCID is > 0 and not 4096 ? ui.LCID : 1033;
    }

    private static CultureInfo ResolveCulture(int lcid) => lcid switch
    {
        1033 => CultureInfo.GetCultureInfo("en-US"),
        1041 => CultureInfo.GetCultureInfo("ja-JP"),
        2052 => CultureInfo.GetCultureInfo("zh-CN"),
        _ => CultureInfo.GetCultureInfo(lcid)
    };
}
internal sealed class FontCatalog : ISystemFontCatalog
{
    public IReadOnlyList<string> FontFamilies { get; } =
        FontManager.Current.SystemFonts.Select(f => f.Name)
            .Concat(Direct2dCad.Rendering.Skia.SkiaFontResolver.GetRegisteredFontFamilies())
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Order(StringComparer.OrdinalIgnoreCase)
            .ToArray();
}
internal sealed class IconProvider : IToolboxIconProvider
{
    public object Explorer => "▤"; public object Layers => "▱"; public object Blocks => "▦"; public object Terminal => ">_";
    public object Search => "⌕"; public object Filter => "▽"; public object Git => "◈"; public object Problems => "!";
    public object Assistant => "✦"; public object Messages => "≡";
}
internal sealed class SnackbarService(ICadMessageLog log) : ISnackbarService
{
    public event Action<string>? Message;
    public void Enqueue(
        object content,
        TimeSpan? durationOverride = null,
        bool promote = false,
        bool neverConsiderToBeDuplicate = false,
        CadMessageLevel level = CadMessageLevel.Information)
    {
        var text = content.ToString() ?? "";
        log.Add(text, level, "Avalonia");
        Message?.Invoke(text);
    }
    public void EnqueueInAll(
        object content,
        TimeSpan? durationOverride = null,
        bool promote = false,
        bool neverConsiderToBeDuplicate = false,
        CadMessageLevel level = CadMessageLevel.Information) => Enqueue(content, durationOverride, promote, neverConsiderToBeDuplicate, level);
    public void Enqueue(
        object identifier,
        object content,
        TimeSpan? durationOverride = null,
        bool promote = false,
        bool neverConsiderToBeDuplicate = false,
        CadMessageLevel level = CadMessageLevel.Information) => Enqueue(content, durationOverride, promote, neverConsiderToBeDuplicate, level);
}

