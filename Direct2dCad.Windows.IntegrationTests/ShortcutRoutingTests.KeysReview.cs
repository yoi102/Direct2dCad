using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using Direct2dCad.ViewModels.Enums;
using Direct2dCad.ViewModels.Toolboxes;
using Direct2dCad.wpf.Controls;
using Direct2dCad.wpf.Services.Input;
using Direct2dCad.wpf.Views.Toolboxes;

namespace Direct2dCad.Windows.IntegrationTests;

public sealed partial class ShortcutRoutingTests
{
    [Theory]
    [InlineData(ModifierKeys.None)]
    [InlineData(ModifierKeys.Shift)]
    public void CanvasTabWithNothingToCycleIsLeftToFocusNavigation(ModifierKeys modifiers) => RunSta(() =>
    {
        using var context = new Context(); using var canvas = new CadCanvas { DocumentViewModel = context.Document };
        var e = KeyEvent(Key.Tab); canvas.HandleCanvasKey(Key.Tab, modifiers, e);
        Assert.False(e.Handled);
    });

    [Fact]
    public void CanvasReselectIsOnlyAGestureForCurveEditTools() => RunSta(() =>
    {
        using var context = new Context(); using var canvas = new CadCanvas { DocumentViewModel = context.Document };
        var line = context.Document.CadEditor.AddLine(default, new(20, 0)); context.Document.SelectEntities([line]);
        context.Document.SetToolMode(CadCanvasToolMode.Line);
        var drawing = KeyEvent(Key.R); canvas.HandleCanvasKey(Key.R, ModifierKeys.None, drawing);
        Assert.False(drawing.Handled);
        context.Document.SetToolMode(CadCanvasToolMode.Select); context.Document.SelectEntities([line]);
        context.Document.SetToolMode(CadCanvasToolMode.Offset);
        var edit = KeyEvent(Key.R); canvas.HandleCanvasKey(Key.R, ModifierKeys.None, edit);
        Assert.True(edit.Handled); Assert.Empty(context.Document.CadEditor.Selection.EntityIds);
    });

    [Fact]
    public void F6AndShiftF6MoveFocusBetweenTheMainPanes() => RunSta(() =>
    {
        using var context = new Context(); using var terminal = context.CreateTerminal();
        using var theme = ApplicationTheme();
        var canvas = new CadCanvas { DocumentViewModel = context.Document, Width = 120, Height = 80 };
        var commandLine = new CommandLineToolboxView { DataContext = terminal, Height = 120 };
        var messages = new MessageToolboxView { Height = 120 };
        var assistant = new AiAssistantToolboxView { Height = 160 };
        var panel = new StackPanel(); foreach (var child in new UIElement[] { canvas, commandLine, messages, assistant }) panel.Children.Add(child);
        var window = ShowEnterWindow(new ScrollViewer { Content = panel });
        try
        {
            var modal = false;
            using var router = new CadWindowShortcutRouter(window, _ => null, () => modal, _ => true);
            CadPane? Pane() => CadPaneNavigator.PaneOf(Keyboard.FocusedElement as DependencyObject);
            CadPane? Press(ModifierKeys modifiers)
            {
                Assert.True(router.Process(Key.F6, modifiers, Keyboard.FocusedElement as DependencyObject)); Flush();
                return Pane();
            }
            FocusEnterControl(window, canvas);
            Assert.Equal(CadPane.Canvas, Pane());
            Assert.Equal(CadPane.CommandLine, Press(ModifierKeys.None));
            Assert.Same(commandLine.CommandInput, Keyboard.FocusedElement);
            Assert.Equal(CadPane.ToolPanel, Press(ModifierKeys.None));
            Assert.True(messages.IsKeyboardFocusWithin);
            Assert.Equal(CadPane.AiAssistant, Press(ModifierKeys.None));
            Assert.Same(assistant.PromptTextBox, Keyboard.FocusedElement);
            Assert.Equal(CadPane.Canvas, Press(ModifierKeys.None));
            Assert.Equal(CadPane.AiAssistant, Press(ModifierKeys.Shift));
            Assert.Equal(CadPane.ToolPanel, Press(ModifierKeys.Shift));
            // A tool panel with nothing that can take focus is skipped instead of stalling F6 on the command line.
            messages.IsEnabled = false; Flush();
            FocusEnterControl(window, commandLine.CommandInput);
            Assert.Equal(CadPane.AiAssistant, Press(ModifierKeys.None));
            Assert.Equal(CadPane.CommandLine, Press(ModifierKeys.Shift));
            messages.IsEnabled = true; Flush();
            FocusEnterControl(window, commandLine.CommandInput);
            Assert.Equal(CadPane.ToolPanel, Press(ModifierKeys.None));
            // A pane that is not shown is skipped.
            assistant.Visibility = Visibility.Collapsed; Flush();
            Assert.Equal(CadPane.Canvas, Press(ModifierKeys.None));
            Assert.Equal(CadPane.ToolPanel, Press(ModifierKeys.Shift));
            // While a dialog is open the gesture is swallowed and focus stays put.
            modal = true;
            Assert.Equal(CadPane.ToolPanel, Press(ModifierKeys.None));
            // Other modifiers are not pane navigation.
            Assert.False(router.Process(Key.F6, ModifierKeys.Control, Keyboard.FocusedElement as DependencyObject));
        }
        finally { window.Close(); }
    });

    [Fact]
    public void F6FallsBackToAnotherVisibleToolPanelWhenLastToolPanelCannotTakeFocus() => RunSta(() =>
    {
        using var context = new Context(); using var terminal = context.CreateTerminal();
        using var theme = ApplicationTheme();
        var canvas = new CadCanvas { DocumentViewModel = context.Document, Width = 120, Height = 80 };
        var commandLine = new CommandLineToolboxView { DataContext = terminal, Height = 120 };
        var firstPanel = new MessageToolboxView { Height = 120 };
        var secondPanel = new MessageToolboxView { Height = 120 };
        var assistant = new AiAssistantToolboxView { Height = 160 };
        var panel = new StackPanel();
        foreach (var child in new UIElement[] { canvas, commandLine, firstPanel, secondPanel, assistant })
            panel.Children.Add(child);
        var window = ShowEnterWindow(new ScrollViewer { Content = panel });
        try
        {
            using var router = new CadWindowShortcutRouter(window, _ => null, () => false, _ => true);
            FocusEnterControl(window, commandLine.CommandInput);
            Assert.True(router.Process(Key.F6, ModifierKeys.None, Keyboard.FocusedElement as DependencyObject)); Flush();
            Assert.True(firstPanel.IsKeyboardFocusWithin);

            // Disable the remembered tool panel while keeping another visible tool panel focusable.
            firstPanel.IsEnabled = false; Flush();
            FocusEnterControl(window, commandLine.CommandInput);
            Assert.True(router.Process(Key.F6, ModifierKeys.None, Keyboard.FocusedElement as DependencyObject)); Flush();
            Assert.Equal(CadPane.ToolPanel, CadPaneNavigator.PaneOf(Keyboard.FocusedElement as DependencyObject));
            Assert.True(secondPanel.IsKeyboardFocusWithin);
        }
        finally { window.Close(); }
    });

    [Fact]
    public void AiEscapeIsLeftToTheWindowWhileNoRequestRuns() => RunSta(() =>
    {
        var platform = new PlatformStub();
        using var model = new AiAssistantToolboxViewModel(platform, platform, null!, null!, null!, new EnterAiSettings(),
            null!, null!, platform, null!, null!) { UserInput = "draft" };
        var e = KeyEvent(Key.Escape); AiAssistantToolboxView.HandlePromptKey(model, Key.Escape, ModifierKeys.None, e);
        Assert.False(e.Handled); Assert.Equal("draft", model.UserInput);
    });

    /// <summary>The real toolbox views resolve App.xaml's theme at construction; lend it for one test.</summary>
    private static ThemeScope ApplicationTheme()
    {
        var theme = new ResourceDictionary();
        // The plain bundled theme: the MahApps variant registers with ControlzEx's process-wide ThemeManager,
        // whose collection another test may already have bound on a different thread.
        theme.MergedDictionaries.Add(new MaterialDesignThemes.Wpf.BundledTheme
        {
            BaseTheme = MaterialDesignThemes.Wpf.BaseTheme.Dark,
            PrimaryColor = MaterialDesignColors.PrimaryColor.DeepPurple,
            SecondaryColor = MaterialDesignColors.SecondaryColor.Purple
        });
        foreach (var source in new[]
        {
            "pack://application:,,,/MahApps.Metro;component/Styles/Controls.xaml",
            "pack://application:,,,/MahApps.Metro;component/Styles/Fonts.xaml",
            "pack://application:,,,/MaterialDesignThemes.Wpf;component/Themes/MaterialDesign3.Defaults.xaml",
            "pack://application:,,,/Direct2dCad.wpf.Controls;component/Generic.xaml",
            "pack://application:,,,/Direct2dCad;component/Views/Toolboxes/ToolboxListStyles.xaml",
        })
            theme.MergedDictionaries.Add(new ResourceDictionary { Source = new Uri(source, UriKind.Absolute) });
        var resources = System.Windows.Application.Current!.Resources;
        resources.MergedDictionaries.Add(theme);
        return new ThemeScope(() => resources.MergedDictionaries.Remove(theme));
    }

    private sealed class ThemeScope(Action restore) : IDisposable
    {
        public void Dispose() => restore();
    }
}
