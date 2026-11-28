using System.ComponentModel;
using System.Globalization;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Data.Converters;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Direct2dCad.ViewModels.Toolboxes;

namespace Direct2dCad.Avalonia;

public static class CadChatBubble
{
    public static readonly AttachedProperty<AiChatItemKind> KindProperty =
        AvaloniaProperty.RegisterAttached<Border, AiChatItemKind>("Kind", typeof(CadChatBubble), AiChatItemKind.Assistant);

    static CadChatBubble()
    {
        KindProperty.Changed.AddClassHandler<Border>((border, e) => Apply(border, e.GetNewValue<AiChatItemKind>()));
    }

    public static AiChatItemKind GetKind(Border border) => border.GetValue(KindProperty);
    public static void SetKind(Border border, AiChatItemKind value) => border.SetValue(KindProperty, value);

    private static void Apply(Border border, AiChatItemKind kind)
    {
        border.Classes.Set("chatUser", kind == AiChatItemKind.User);
        border.Classes.Set("chatSystem", kind == AiChatItemKind.System);
        border.Classes.Set("chatTool", kind == AiChatItemKind.Tool);
        border.Classes.Set("chatError", kind == AiChatItemKind.Error);
    }
}

public static class CadTerminalEntry
{
    public static readonly AttachedProperty<CadCommandLineEntryKind> KindProperty =
        AvaloniaProperty.RegisterAttached<SelectableTextBlock, CadCommandLineEntryKind>("Kind", typeof(CadTerminalEntry));

    static CadTerminalEntry()
    {
        KindProperty.Changed.AddClassHandler<SelectableTextBlock>((text, e) => Apply(text, e.GetNewValue<CadCommandLineEntryKind>()));
    }

    public static CadCommandLineEntryKind GetKind(SelectableTextBlock text) => text.GetValue(KindProperty);
    public static void SetKind(SelectableTextBlock text, CadCommandLineEntryKind value) => text.SetValue(KindProperty, value);

    private static void Apply(SelectableTextBlock text, CadCommandLineEntryKind kind)
    {
        text.Classes.Set("termActivity", kind == CadCommandLineEntryKind.Activity);
        text.Classes.Set("termWarning", kind == CadCommandLineEntryKind.Warning);
        text.Classes.Set("termError", kind == CadCommandLineEntryKind.Error);
    }
}

public sealed class CadTerminalBrushConverter : IMultiValueConverter
{
    public static CadTerminalBrushConverter Instance { get; } = new();
    public object? Convert(IList<object?> values, Type type, object? parameter, CultureInfo culture) => values.FirstOrDefault() switch
    {
        CadCommandLineEntryKind.Activity => ResolveBrush("CadActivityTextBrush", "#0D5BB5", "#8CC8FF"),
        CadCommandLineEntryKind.Warning => ResolveBrush("CadWarningTextBrush", "#8A5A00", "#FFC857"),
        CadCommandLineEntryKind.Error => ResolveBrush("CadErrorTextBrush", "#B00020", "#FFA8A0"),
        _ => values.ElementAtOrDefault(1)
    };

    internal static IBrush ResolveBrush(string resourceKey, string lightFallback, string darkFallback)
    {
        var application = global::Avalonia.Application.Current;
        var variant = application?.ActualThemeVariant;
        if (application is not null && application.TryGetResource(resourceKey, variant, out var found) && found is IBrush brush)
            return brush;
        return new SolidColorBrush(Color.Parse(variant == global::Avalonia.Styling.ThemeVariant.Dark ? darkFallback : lightFallback));
    }
}
public sealed class CadMessageLevelConverter : IValueConverter
{
    public static CadMessageLevelConverter Instance { get; } = new();
    public static Direct2dCad.ViewModels.Services.Platform.Notifications.CadMessageLevel?[] Levels { get; } = [
        null,
        .. Enum.GetValues<Direct2dCad.ViewModels.Services.Platform.Notifications.CadMessageLevel>()
    ];
    public object Convert(object? value, Type type, object? parameter, CultureInfo culture) => Direct2dCad.Lang.CadUiText.Get(value?.ToString() ?? "All");
    public object ConvertBack(object? value, Type type, object? parameter, CultureInfo culture) => global::Avalonia.Data.BindingOperations.DoNothing;
}
public sealed class CadMessageLevelOption : INotifyPropertyChanged
{
    public CadMessageLevelOption(Direct2dCad.ViewModels.Services.Platform.Notifications.CadMessageLevel? level)
    {
        Level = level;
        Direct2dCad.Lang.CadUiText.Track(this, static option => option.PropertyChanged?.Invoke(option, new PropertyChangedEventArgs(nameof(Label))));
    }

    public Direct2dCad.ViewModels.Services.Platform.Notifications.CadMessageLevel? Level { get; }
    public string Label => Direct2dCad.Lang.CadUiText.Get(Level?.ToString() ?? "All");
    public event PropertyChangedEventHandler? PropertyChanged;
}
public sealed class CadMessageFilterConverter : IValueConverter
{
    public static CadMessageFilterConverter Instance { get; } = new();
    public static CadMessageLevelOption[] Options { get; } = CadMessageLevelConverter.Levels.Select(level => new CadMessageLevelOption(level)).ToArray();
    public object Convert(object? value, Type type, object? parameter, CultureInfo culture) => Options.Single(option => Equals(option.Level, value));
    public object? ConvertBack(object? value, Type type, object? parameter, CultureInfo culture) =>
        value is CadMessageLevelOption option ? option.Level : global::Avalonia.Data.BindingOperations.DoNothing;
}
public sealed class CadChatBrushConverter : IValueConverter
{
    public static CadChatBrushConverter Instance { get; } = new();
    public object Convert(object? value, Type type, object? parameter, CultureInfo culture) => value switch
    {
        AiChatItemKind.User => CadTerminalBrushConverter.ResolveBrush("CadChatUserBrush", "#243F51B5", "#243F51B5"),
        AiChatItemKind.System => Brushes.Transparent,
        AiChatItemKind.Tool => CadTerminalBrushConverter.ResolveBrush("CadChatToolBrush", "#1828A745", "#1828A745"),
        AiChatItemKind.Error => CadTerminalBrushConverter.ResolveBrush("CadChatErrorBrush", "#20D32F2F", "#20D32F2F"),
        _ => CadTerminalBrushConverter.ResolveBrush("CadChatAssistantBrush", "#12000000", "#12000000")
    };
    public object ConvertBack(object? value, Type type, object? parameter, CultureInfo culture) => global::Avalonia.Data.BindingOperations.DoNothing;
}
public sealed class CadAttachmentPreviewConverter : IValueConverter
{
    public static CadAttachmentPreviewConverter Instance { get; } = new();
    public object? Convert(object? value, Type type, object? parameter, CultureInfo culture)
    {
        if (value is not string url || !url.StartsWith("data:image/", StringComparison.OrdinalIgnoreCase) || url.Length > 24 * 1024 * 1024) return null;
        var separator = url.IndexOf(','); if (separator < 0) return null;
        try { using var stream = new MemoryStream(System.Convert.FromBase64String(url[(separator + 1)..])); return new Bitmap(stream); }
        catch (Exception error) when (error is FormatException or ArgumentException or IOException) { return null; }
    }
    public object ConvertBack(object? value, Type type, object? parameter, CultureInfo culture) => global::Avalonia.Data.BindingOperations.DoNothing;
}
