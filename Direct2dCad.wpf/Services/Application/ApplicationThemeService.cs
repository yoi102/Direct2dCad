using System.ComponentModel;
using System.Windows;
using Direct2dCad.Db.Cad;
using Direct2dCad.ViewModels.Services.Events;
using Direct2dCad.ViewModels.Services.Platform;
using MaterialDesignThemes.Wpf;
using MessagePipe;
using Microsoft.Win32;
using MediaColor = System.Windows.Media.Color;

namespace Direct2dCad.wpf.Services.Application;

internal sealed class ApplicationThemeService : IApplicationThemeService, IDisposable
{
    private readonly PaletteHelper _paletteHelper = new();
    private readonly IPublisher<ThemeChangedEvent> _publisher;
    private readonly CadAccessibleTheme? _accessibleTheme;
    private bool _subscribed;
    private bool _disposed;
    // While high contrast replaces the theme brushes, PaletteHelper would read the system colours
    // back, so the chosen theme is kept here instead.
    private Theme? _themeUnderHighContrast;

    public ApplicationThemeService(IPublisher<ThemeChangedEvent> publisher)
    {
        _publisher = publisher;
        if (System.Windows.Application.Current is not { } application) return;
        _accessibleTheme = new CadAccessibleTheme(application.Resources);
        ApplyAccessibleTheme(_paletteHelper.GetTheme());
        SystemParameters.StaticPropertyChanged += OnSystemParametersChanged;
        SystemEvents.UserPreferenceChanged += OnUserPreferenceChanged;
        _subscribed = true;
    }

    public bool IsDarkTheme => CurrentTheme.GetBaseTheme() == BaseTheme.Dark;

    public CadColor PrimaryColor => ToCadColor(CurrentTheme.PrimaryMid.Color);

    public CadColor SecondaryColor => ToCadColor(CurrentTheme.SecondaryMid.Color);

    private Theme CurrentTheme => _themeUnderHighContrast ?? _paletteHelper.GetTheme();

    public void ApplyThemeLightDark(bool isDarkTheme)
    {
        var theme = CurrentTheme;
        SetBaseTheme(theme, isDarkTheme);
        Commit(theme, isDarkTheme);
    }

    public void ApplyThemeColors(CadColor primaryColor, CadColor secondaryColor)
    {
        var theme = CurrentTheme;
        theme.SetPrimaryColor(ToMediaColor(primaryColor));
        theme.SetSecondaryColor(ToMediaColor(secondaryColor));
        Commit(theme, theme.GetBaseTheme() == BaseTheme.Dark);
    }

    public void ApplyTheme(bool isDarkTheme, CadColor primaryColor, CadColor secondaryColor)
    {
        var theme = CurrentTheme;
        SetBaseTheme(theme, isDarkTheme);
        theme.SetPrimaryColor(ToMediaColor(primaryColor));
        theme.SetSecondaryColor(ToMediaColor(secondaryColor));
        Commit(theme, isDarkTheme);
    }

    public void ToggleThemeLightDark()
    {
        ApplyThemeLightDark(!IsDarkTheme);
    }

    private void Commit(Theme theme, bool isDarkTheme)
    {
        _accessibleTheme?.RestoreTheme();
        _paletteHelper.SetTheme(theme);
        ApplyAccessibleTheme(theme);
        _publisher.Publish(new ThemeChangedEvent(isDarkTheme));
    }

    private void ApplyAccessibleTheme(Theme theme)
    {
        if (_accessibleTheme is null) return;
        var highContrast = SystemParameters.HighContrast;
        _accessibleTheme.Apply(theme.GetBaseTheme() == BaseTheme.Dark, highContrast);
        _themeUnderHighContrast = highContrast ? theme : null;
    }

    private void OnSystemParametersChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (_disposed || e.PropertyName != nameof(SystemParameters.HighContrast))
            return;
        ScheduleHighContrastRefresh();
    }

    private void OnUserPreferenceChanged(object? sender, UserPreferenceChangedEventArgs e)
    {
        // Switching directly between two high-contrast themes keeps HighContrast == true while changing system colours.
        if (_disposed || !SystemParameters.HighContrast)
            return;
        if (e.Category is UserPreferenceCategory.Color or UserPreferenceCategory.Accessibility or UserPreferenceCategory.General)
            ScheduleHighContrastRefresh();
    }

    private void ScheduleHighContrastRefresh()
    {
        if (System.Windows.Application.Current is not { } application)
            return;
        application.Dispatcher.BeginInvoke(() =>
        {
            if (_disposed)
                return;
            var theme = CurrentTheme;
            ApplyAccessibleTheme(theme);
            _publisher.Publish(new ThemeChangedEvent(theme.GetBaseTheme() == BaseTheme.Dark));
        });
    }

    public void Dispose()
    {
        if (_disposed)
            return;
        _disposed = true;
        if (_subscribed)
        {
            SystemParameters.StaticPropertyChanged -= OnSystemParametersChanged;
            SystemEvents.UserPreferenceChanged -= OnUserPreferenceChanged;
            _subscribed = false;
        }
    }

    private static void SetBaseTheme(Theme theme, bool isDarkTheme)
    {
        if (isDarkTheme)
            theme.SetDarkTheme();
        else
            theme.SetLightTheme();
    }

    private static MediaColor ToMediaColor(CadColor color) =>
        MediaColor.FromArgb(color.A, color.R, color.G, color.B);

    private static CadColor ToCadColor(MediaColor color) =>
        CadColor.FromArgb(color.A, color.R, color.G, color.B);
}
