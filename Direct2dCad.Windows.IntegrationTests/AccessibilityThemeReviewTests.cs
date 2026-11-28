using System.Runtime.ExceptionServices;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Automation.Peers;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;
using System.Xml.Linq;
using Direct2dCad.CommandLine;
using Direct2dCad.Db;
using Direct2dCad.Lang;
using Direct2dCad.Rendering;
using Direct2dCad.Rendering.Direct2D.Hosting;
using Direct2dCad.ViewModels;
using Direct2dCad.ViewModels.Services.Interactions;
using Direct2dCad.ViewModels.Services.Platform;
using Direct2dCad.ViewModels.Services.Platform.Notifications;
using Direct2dCad.wpf.Controls;
using Direct2dCad.wpf.Services.Application;
using Direct2dCad.wpf.Services.Notifications;
using Direct2dCad.wpf.Views;
using MaterialDesignColors;
using MaterialDesignThemes.Wpf;
using MessagePipe;
using Microsoft.Extensions.DependencyInjection;

namespace Direct2dCad.Windows.IntegrationTests;

/// <summary>Contrast, high contrast, focus visibility, screen reader output and DPI awareness of the WPF host.</summary>
[Collection(WpfBindingDiagnosticsCollection.Name)]
public sealed class AccessibilityThemeReviewTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void StatusTextBrushesKeepAaContrastOnEveryPanelOfTheTheme(bool dark)
    {
        // Material Design bundled themes share dispatcher-bound state, so they are only created on the shared WPF thread.
        WpfTestDispatcher.Run(() =>
        {
            var panels = PanelBackgrounds(dark);
            var resources = new ResourceDictionary();
            new CadAccessibleTheme(resources).Apply(dark, highContrast: false);
            foreach (var key in new[] { CadAccessibleTheme.ErrorTextBrushKey, CadAccessibleTheme.WarningTextBrushKey, CadAccessibleTheme.ActivityTextBrushKey })
                foreach (var panel in panels)
                {
                    var ratio = Contrast(((SolidColorBrush)resources[key]).Color, panel);
                    Assert.True(ratio >= 4.5, $"{key} has {ratio:0.00}:1 on {panel} in the {(dark ? "dark" : "light")} theme.");
                }
        });
    }

    [Fact]
    public void EditFeedbackErrorTextKeepsAaContrastOnLightPanels()
    {
        WpfTestDispatcher.Run(() =>
        {
            var application = System.Windows.Application.Current!;
            var theme = new ResourceDictionary();
            application.Resources.MergedDictionaries.Add(theme);
            try
            {
                AccessibilityNameReviewTests.LoadApplicationTheme(theme);
                var status = new ResourceDictionary();
                theme.MergedDictionaries.Add(status);
                new CadAccessibleTheme(status).Apply(isDarkTheme: false, highContrast: false);
                var view = new CadEditParametersView();
                var feedback = Descendants(view).OfType<TextBlock>().Single(text => AutomationProperties.GetAutomationId(text) == "EditFeedback");
                var foreground = Assert.IsType<SolidColorBrush>(feedback.Foreground).Color;
                foreach (var panel in PanelBackgrounds(dark: false))
                    Assert.True(Contrast(foreground, panel) >= 4.5, $"Edit feedback {foreground} has {Contrast(foreground, panel):0.00}:1 on {panel}.");
            }
            finally { application.Resources.MergedDictionaries.Remove(theme); }
        });
    }

    [Fact]
    public void HighContrastReplacesThemeBrushesWithSystemColoursAndRestoresThem()
    {
        WpfTestDispatcher.Run(() =>
        {
            var resources = new ResourceDictionary();
            resources.MergedDictionaries.Add(Theme(dark: false));
            // MahApps brushes come from their own merged dictionary in the application.
            resources.MergedDictionaries.Add(new ResourceDictionary
            {
                ["MahApps.Brushes.Accent"] = new SolidColorBrush(Colors.Purple),
                ["MahApps.Brushes.Text"] = new SolidColorBrush(Colors.Black),
                ["MahApps.Brushes.WindowTitle"] = new SolidColorBrush(Colors.DarkBlue),
                ["MahApps.Brushes.WindowTitle.NonActive"] = new SolidColorBrush(Colors.Gray),
                ["MaterialDesign.Brush.ToolBar.Item.Foreground"] = new SolidColorBrush(Colors.Black),
                ["MaterialDesign.Brush.ToolBar.Item.Background"] = new SolidColorBrush(Colors.White),
                ["MaterialDesign.Brush.SnackBar.MouseOver"] = new SolidColorBrush(Colors.DarkGray),
                [CadAccessibleTheme.ChatUserBackgroundBrushKey] = new SolidColorBrush(Colors.LightBlue),
                [CadAccessibleTheme.SetupBannerBorderBrushKey] = new SolidColorBrush(Colors.Blue)
            });
            // PaletteHelper writes its brushes at the top level, which the overrides must replace and give back.
            var paletteBackground = new SolidColorBrush(Colors.Beige);
            var editorBackground = new SolidColorBrush(Colors.Ivory);
            resources["MaterialDesign.Brush.Background"] = paletteBackground;
            resources["AppEditorBg"] = editorBackground;
            var themeAccent = resources["MahApps.Brushes.Accent"];
            var topLevelKeys = resources.Keys.Count;
            var theme = new CadAccessibleTheme(resources);

            theme.Apply(isDarkTheme: false, highContrast: true);
            Assert.True(theme.IsHighContrastApplied);
            Assert.Equal(SystemColors.WindowColor, ((SolidColorBrush)resources["MaterialDesign.Brush.Background"]).Color);
            Assert.Equal(SystemColors.WindowColor, ((SolidColorBrush)resources["AppEditorBg"]).Color);
            Assert.Equal(SystemColors.WindowColor, ((SolidColorBrush)resources["MaterialDesign.Brush.Card.Background"]).Color);
            Assert.Equal(SystemColors.WindowColor, ((SolidColorBrush)resources["MahApps.Brushes.WindowTitle.NonActive"]).Color);
            Assert.Equal(SystemColors.WindowColor, ((SolidColorBrush)resources[CadAccessibleTheme.ChatUserBackgroundBrushKey]).Color);
            Assert.Equal(SystemColors.WindowTextColor, ((SolidColorBrush)resources["MaterialDesign.Brush.Foreground"]).Color);
            Assert.Equal(SystemColors.WindowTextColor, ((SolidColorBrush)resources["MaterialDesign.Brush.SnackBar.MouseOver"]).Color);
            Assert.Equal(SystemColors.WindowTextColor, ((SolidColorBrush)resources["MahApps.Brushes.Text"]).Color);
            Assert.Equal(SystemColors.WindowTextColor, ((SolidColorBrush)resources[CadAccessibleTheme.SetupBannerBorderBrushKey]).Color);
            Assert.Equal(SystemColors.HighlightColor, ((SolidColorBrush)resources["MaterialDesign.Brush.Primary"]).Color);
            Assert.Equal(SystemColors.HighlightColor, ((SolidColorBrush)resources["MaterialDesign.Brush.ToolBar.Item.Foreground"]).Color);
            Assert.Equal(SystemColors.HighlightTextColor, ((SolidColorBrush)resources["MaterialDesign.Brush.Primary.Foreground"]).Color);
            Assert.Equal(SystemColors.HighlightTextColor, ((SolidColorBrush)resources["MaterialDesign.Brush.ToolBar.Item.Background"]).Color);
            Assert.Equal(SystemColors.HighlightColor, ((SolidColorBrush)resources["MahApps.Brushes.Accent"]).Color);
            Assert.Equal(SystemColors.HighlightColor, ((SolidColorBrush)resources["MahApps.Brushes.WindowTitle"]).Color);
            Assert.Equal(SystemColors.WindowTextColor, ((SolidColorBrush)resources[CadAccessibleTheme.ErrorTextBrushKey]).Color);
            Assert.False(resources.Contains("MaterialDesign.Brush.Error"), "Only brushes the theme defines are replaced.");

            theme.Apply(isDarkTheme: false, highContrast: false);
            Assert.False(theme.IsHighContrastApplied);
            Assert.Same(paletteBackground, resources["MaterialDesign.Brush.Background"]);
            Assert.Same(editorBackground, resources["AppEditorBg"]);
            Assert.Same(themeAccent, resources["MahApps.Brushes.Accent"]);
            // The three status text brushes are the only top-level additions; merged theme brushes are not copied up.
            Assert.Equal(topLevelKeys + 3, resources.Keys.Count);
            Assert.Equal(Color.FromRgb(0xB0, 0x00, 0x20), ((SolidColorBrush)resources[CadAccessibleTheme.ErrorTextBrushKey]).Color);
        });
    }

    [Fact]
    public void MixedDpiMonitorWorkAreasStayAdjacentInUniformDipCoordinates()
    {
        // Primary 100% (1920x1040) on the left, secondary 200% (3840x2080) immediately to its right.
        var leftPrimary = DesktopWorkAreas.ToUniformDipAreas(
        [
            new DesktopWorkAreas.MonitorWorkArea(0, 0, 1920, 1040, 96, IsPrimary: true),
            new DesktopWorkAreas.MonitorWorkArea(1920, 0, 5760, 2080, 192, IsPrimary: false)
        ]);
        Assert.Equal(2, leftPrimary.Count);
        Assert.Equal(0, leftPrimary[0].Area.X);
        Assert.Equal(1920, leftPrimary[0].Area.Right);
        Assert.Equal(1920, leftPrimary[1].Area.X);
        Assert.Equal(5760, leftPrimary[1].Area.Right);

        // Primary 200% (3840x2080) on the left, secondary 100% (1920x1040) immediately to its right.
        DesktopWorkAreas.MonitorWorkArea[] highDpiPrimaryMonitors =
        [
            new DesktopWorkAreas.MonitorWorkArea(0, 0, 3840, 2080, 192, IsPrimary: true),
            new DesktopWorkAreas.MonitorWorkArea(3840, 0, 5760, 1040, 96, IsPrimary: false)
        ];
        var highDpiPrimary = DesktopWorkAreas.ToUniformDipAreas(highDpiPrimaryMonitors);
        Assert.Equal(2, highDpiPrimary.Count);
        Assert.Equal(1920, highDpiPrimary[0].Area.Right);
        Assert.Equal(1920, highDpiPrimary[1].Area.X);
        Assert.Equal(2880, highDpiPrimary[1].Area.Right);

        // A live PerMonitorV2 floating window on the 100% secondary monitor reports Left=4000 in its own 100% DPI space;
        // evaluating against ToDipAreasForScale(monitors, 1.0) keeps it reachable instead of yanking it to the 200% primary.
        var secondarySpace = DesktopWorkAreas.ToDipAreasForScale(highDpiPrimaryMonitors, 1.0);
        var liveOnSecondary = new CadWindowBounds(4000, 100, 400, 300);
        Assert.Equal(liveOnSecondary, CadFloatingWindowPlacement.EnsureReachable(liveOnSecondary, secondarySpace));
    }

    [Fact]
    public void ApplicationThemeServiceDisposeIsIdempotent()
    {
        WpfTestDispatcher.Run(() =>
        {
            var application = System.Windows.Application.Current!;
            var theme = new ResourceDictionary();
            var existingKeys = application.Resources.Keys.Cast<object>().ToHashSet();
            application.Resources.MergedDictionaries.Add(theme);
            try
            {
                AccessibilityNameReviewTests.LoadApplicationTheme(theme);
                using var services = CreateServices();
                var service = new ApplicationThemeService(services.GetRequiredService<IPublisher<Direct2dCad.ViewModels.Services.Events.ThemeChangedEvent>>());
                service.Dispose();
                service.Dispose();
            }
            finally
            {
                application.Resources.MergedDictionaries.Remove(theme);
                foreach (var added in application.Resources.Keys.Cast<object>().Where(key => !existingKeys.Contains(key)).ToArray())
                    application.Resources.Remove(added);
            }
        });
    }

    [Fact]
    public void CommandOutputAndAiMessagesShowKeyboardFocus()
    {
        // Their item styles live in templates, so the source is checked: a null focus visual hides focus entirely.
        foreach (var view in new[] { "CommandLineToolboxView", "AiAssistantToolboxView" })
        {
            var root = XDocument.Parse(ReadEmbedded($"Direct2dCad.wpf.{view}.xaml")).Root!;
            var focusSetters = root.Descendants().Where(element => element.Name.LocalName == "Setter" && (string?)element.Attribute("Property") == "FocusVisualStyle").ToArray();
            Assert.NotEmpty(focusSetters);
            Assert.All(focusSetters, setter => Assert.Equal("{DynamicResource CadListItemFocusVisual}", (string?)setter.Attribute("Value")));
        }
        RunSta(() =>
        {
            var styles = new ResourceDictionary { Source = new Uri("pack://application:,,,/Direct2dCad;component/Views/Toolboxes/ToolboxListStyles.xaml") };
            var focus = Assert.IsType<Style>(styles["CadListItemFocusVisual"]);
            Assert.Contains(focus.Setters.OfType<Setter>(), setter => setter.Property == Control.TemplateProperty && setter.Value is ControlTemplate);
        });
    }

    [Fact]
    public void CanvasIsANamedDrawingPaneDescribingTheCurrentToolAndStep()
    {
        RunSta(() =>
        {
            using var services = CreateServices();
            using var model = ActivatorUtilities.CreateInstance<CadDocumentViewModel>(services, new CadClipboardStore());
            using var canvas = new CadCanvas { DocumentViewModel = model };
            var peer = UIElementAutomationPeer.CreatePeerForElement(canvas)!;
            Assert.Equal(CadUiText.Get(LangKeys.A11yDrawingCanvas), peer.GetName());
            Assert.Equal(AutomationControlType.Pane, peer.GetAutomationControlType());
            Assert.True(canvas.Focusable);

            Assert.True(new CadCommandLineService().Execute("POLYLINE", model).Success);
            var help = peer.GetHelpText();
            Assert.Contains(model.CurrentToolNameDisplay, help);
            Assert.Contains(model.CurrentStepPrompt, help);
        });
    }

    [Fact]
    public void AnnouncementsFromAnyThreadAreRaisedOnTheUiThreadAsNotifications()
    {
        WpfTestDispatcher.Run(() =>
        {
            var dispatcher = Dispatcher.CurrentDispatcher;
            var source = new Button();
            var raised = new List<(AutomationPeer Peer, string Message, AccessibilityAnnouncementPriority Priority, bool OnUiThread)>();
            var announcer = new WpfAccessibilityAnnouncer(dispatcher, () => source,
                (peer, message, priority) => raised.Add((peer, message, priority, dispatcher.CheckAccess())));

            Task.Run(() => announcer.Announce(" Specify 1 more point. ", AccessibilityAnnouncementPriority.Assertive)).Wait();
            announcer.Announce("   ");
            announcer.Announce("Command completed.");
            dispatcher.Invoke(() => { }, DispatcherPriority.ApplicationIdle);

            Assert.Equal(2, raised.Count);
            Assert.All(raised, item => Assert.True(item.OnUiThread));
            Assert.All(raised, item => Assert.Same(source, ((UIElementAutomationPeer)item.Peer).Owner));
            Assert.Contains(raised, item => item is { Message: "Specify 1 more point.", Priority: AccessibilityAnnouncementPriority.Assertive });
            Assert.Contains(raised, item => item is { Message: "Command completed.", Priority: AccessibilityAnnouncementPriority.Polite });

            // The real event path must not fail without a window or a screen reader.
            new WpfAccessibilityAnnouncer(dispatcher).Announce("No window yet.");
            dispatcher.Invoke(() => { }, DispatcherPriority.ApplicationIdle);
        });
    }

    [Fact]
    public void ManifestDeclaresPerMonitorV2DpiAwarenessWindowsTenAndLongPaths()
    {
        // The compiler embeds the application manifest as a Win32 resource of the host assembly, and the
        // apphost copies it from there; without one the default manifest declares no DPI awareness.
        var assembly = File.ReadAllBytes(typeof(Direct2dCad.App).Assembly.Location);
        var start = IndexOf(assembly, "<assembly"u8);
        Assert.True(start >= 0, "The WPF host assembly embeds no application manifest.");
        var end = IndexOf(assembly, "</assembly>"u8, start);
        var manifest = XDocument.Parse(System.Text.Encoding.UTF8.GetString(assembly, start, end + "</assembly>".Length - start));
        XNamespace settings2016 = "http://schemas.microsoft.com/SMI/2016/WindowsSettings";
        XNamespace compatibility = "urn:schemas-microsoft-com:compatibility.v1";
        Assert.StartsWith("PerMonitorV2", manifest.Descendants(settings2016 + "dpiAwareness").SingleOrDefault()?.Value.Trim() ?? "");
        Assert.Equal("true", manifest.Descendants(settings2016 + "longPathAware").SingleOrDefault()?.Value.Trim());
        Assert.Contains(manifest.Descendants(compatibility + "supportedOS"), os => (string?)os.Attribute("Id") == "{8e0f7a12-bfb3-4fe8-b9a5-48fd50a15a9a}");
    }

    private static int IndexOf(byte[] data, ReadOnlySpan<byte> value, int from = 0)
    {
        var index = data.AsSpan(from).IndexOf(value);
        return index < 0 ? -1 : from + index;
    }

    private static Color[] PanelBackgrounds(bool dark)
    {
        var theme = Theme(dark);
        // MahApps.Brushes.ThemeBackground is #252525 dark and white light, inside the range of these two.
        return [.. new[] { "MaterialDesign.Brush.Background", "MaterialDesign.Brush.Card.Background" }
            .Select(key => ((SolidColorBrush)theme[key]).Color), dark ? Color.FromRgb(0x25, 0x25, 0x25) : Colors.White];
    }

    // The application uses MahAppsBundledTheme, the same Material palette plus MahApps keys. It registers themes
    // with ControlzEx, whose collection view belongs to whichever test thread touched it first, so the plain
    // Material theme with the application's colour adjustment is used here.
    private static BundledTheme Theme(bool dark) => new()
    {
        BaseTheme = dark ? BaseTheme.Dark : BaseTheme.Light, PrimaryColor = PrimaryColor.DeepPurple, SecondaryColor = SecondaryColor.Purple,
        ColorAdjustment = new ColorAdjustment { Colors = ColorSelection.All, Contrast = MaterialDesignThemes.Wpf.Contrast.Medium, DesiredContrastRatio = 4.0f }
    };

    private static double Contrast(Color foreground, Color background)
    {
        static double Channel(byte value) { var srgb = value / 255d; return srgb <= 0.04045 ? srgb / 12.92 : Math.Pow((srgb + 0.055) / 1.055, 2.4); }
        static double Luminance(Color color) => 0.2126 * Channel(color.R) + 0.7152 * Channel(color.G) + 0.0722 * Channel(color.B);
        // Translucent text is composited over its background first.
        var alpha = foreground.A / 255d;
        var blended = Color.FromRgb((byte)Math.Round(foreground.R * alpha + background.R * (1 - alpha)),
            (byte)Math.Round(foreground.G * alpha + background.G * (1 - alpha)), (byte)Math.Round(foreground.B * alpha + background.B * (1 - alpha)));
        var (light, dark) = (Math.Max(Luminance(blended), Luminance(background)), Math.Min(Luminance(blended), Luminance(background)));
        return (light + 0.05) / (dark + 0.05);
    }

    private static IEnumerable<DependencyObject> Descendants(DependencyObject parent)
    {
        foreach (var child in LogicalTreeHelper.GetChildren(parent).OfType<DependencyObject>())
        {
            yield return child;
            foreach (var descendant in Descendants(child)) yield return descendant;
        }
    }

    private static string ReadEmbedded(string name)
    {
        using var stream = typeof(AccessibilityThemeReviewTests).Assembly.GetManifestResourceStream(name)
            ?? throw new InvalidOperationException($"Missing embedded resource {name}.");
        using var reader = new StreamReader(stream);
        return reader.ReadToEnd();
    }

    private static ServiceProvider CreateServices()
    {
        var services = new ServiceCollection();
        services.AddMessagePipe();
        services.AddSingleton<ICadRenderSessionFactory>(new Direct2DRenderSessionFactory(new CadRenderResourceBudget()));
        var platform = new PlatformStub();
        services.AddSingleton<IImageImportService>(platform);
        services.AddSingleton<IClipboardTextService>(platform);
        services.AddSingleton<IOleHostService>(platform);
        services.AddSingleton<ISnackbarService>(platform);
        return services.BuildServiceProvider();
    }

    private static void RunSta(Action action)
    {
        Exception? failure = null;
        var thread = new Thread(() =>
        {
            try { action(); }
            catch (Exception exception) { failure = exception; }
            finally { Dispatcher.CurrentDispatcher.InvokeShutdown(); }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        Assert.True(thread.Join(TimeSpan.FromSeconds(30)), "WPF accessibility test timed out.");
        if (failure is not null) ExceptionDispatchInfo.Capture(failure).Throw();
    }

    private sealed class PlatformStub : IImageImportService, IClipboardTextService, IOleHostService, ISnackbarService
    {
        public CadImageImportData LoadFromFile(string filePath) => throw new NotSupportedException();
        CadImageImportData? IImageImportService.LoadFromClipboard() => null;
        public string CreatePngDataUrl(CadImageImportData image) => throw new NotSupportedException();
        string? IClipboardTextService.LoadFromClipboard() => null;
        CadOleImportData? IOleHostService.LoadFromClipboard() => null;
        public CadOleDrawData? DrawOleObject(Guid sessionId, CadOleDrawRequest request) => null;
        public void BeginEdit(Guid sessionId, EntityId entityId, byte[] oleBytes, string objectName) { }
        public void EndEditSession(Guid sessionId, EntityId entityId) { }
        public void EndEditSessions(Guid sessionId) { }
        public void ReleaseRenderSession(Guid sessionId, EntityId entityId) { }
        public void ReleaseTransientRenderSession(Guid sessionId, Guid renderId) { }
        public void ReleaseRenderSessions(Guid sessionId) { }
        public void Enqueue(object content, TimeSpan? durationOverride = null, bool promote = false,
            bool neverConsiderToBeDuplicate = false, CadMessageLevel level = CadMessageLevel.Information) { }
        public void EnqueueInAll(object content, TimeSpan? durationOverride = null, bool promote = false,
            bool neverConsiderToBeDuplicate = false, CadMessageLevel level = CadMessageLevel.Information) { }
        public void Enqueue(object identifier, object content, TimeSpan? durationOverride = null, bool promote = false,
            bool neverConsiderToBeDuplicate = false, CadMessageLevel level = CadMessageLevel.Information) { }
    }
}
