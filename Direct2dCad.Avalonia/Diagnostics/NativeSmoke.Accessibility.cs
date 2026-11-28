using Avalonia.Automation;
using Avalonia.Automation.Peers;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.LogicalTree;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Direct2dCad.Avalonia.Services;
using Direct2dCad.Lang;
using Direct2dCad.ViewModels.Services.Platform.Notifications;
using Microsoft.Extensions.DependencyInjection;

namespace Direct2dCad.Avalonia;

internal static partial class NativeSmoke
{
    /// <summary>
    /// Screen reader checks: icon-only buttons of the app's own views are named, the canvas is a named
    /// drawing pane that describes the current tool, and announcements reach the live region.
    /// </summary>
    private static async Task CheckAccessibilityAsync(
        MainWindow window, Views.EditorView editor, IServiceProvider services, NativeSmokeReport report, Action<bool, string> assert)
    {
        await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.Background);
        window.UpdateLayout();
        // Parts inside library templates (scroll bars, Dock chrome) are named by their libraries.
        var buttons = window.GetVisualDescendants().OfType<Button>()
            .Where(button => button.GetType() == typeof(Button) || button.GetType() == typeof(ToggleButton))
            .Where(button => button.TemplatedParent is null && button.IsEffectivelyVisible).ToArray();
        var unnamed = buttons.Where(button => string.IsNullOrWhiteSpace(ControlAutomationPeer.CreatePeerForElement(button).GetName()))
            .Select(button => $"{button.GetType().Name} {AutomationProperties.GetAutomationId(button)} {button.Content?.GetType().Name}").ToArray();
        assert(
            buttons.Length > 10 && unnamed.Length == 0, $"{unnamed.Length} of {buttons.Length} buttons have no accessible name: {string.Join("; ", unnamed)}");
        report.Passed.Add($"All {buttons.Length} visible buttons of the app's views expose an accessible name");

        var canvas = ControlAutomationPeer.CreatePeerForElement(editor.Canvas);
        var document = editor.Model.CadDocumentViewModel;
        assert(
            canvas.GetName() == CadUiText.Get(LangKeys.A11yDrawingCanvas)
                && canvas.GetAutomationControlType() == AutomationControlType.Pane
                && canvas.IsControlElement(),
            $"The canvas is not a named drawing pane: name={canvas.GetName()}, type={canvas.GetAutomationControlType()}.");
        assert(
            canvas.GetHelpText().Contains(document.CurrentToolNameDisplay, StringComparison.Ordinal),
            $"Canvas help text '{canvas.GetHelpText()}' does not name the current tool.");
        report.Passed.Add("The canvas is a named drawing pane whose help text is the current tool and step");

        var announcer = services.GetRequiredService<IAccessibilityAnnouncer>();
        assert(announcer is AccessibilityAnnouncer, "The Avalonia host did not register its announcer.");
        announcer.Announce("Accessibility smoke announcement", AccessibilityAnnouncementPriority.Assertive);
        await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.Background);
        var region = window.GetVisualDescendants()
            .OfType<TextBlock>()
            .SingleOrDefault(text => AutomationProperties.GetAutomationId(text) == AccessibilityAnnouncer.RegionAutomationId);
        assert(region is not null && ControlAutomationPeer.CreatePeerForElement(region).GetName() == "Accessibility smoke announcement"
            && AutomationProperties.GetLiveSetting(region) == AutomationLiveSetting.Assertive, "The announcement did not reach an assertive live region.");
        report.Passed.Add("Announcements update an assertive live region in the main window");

        // Loc.Track must preserve multiple tracked properties on the same control.
        var multiTracked = new Button();
        Loc.Track(multiTracked, ToolTip.TipProperty, LangKeys.Settings);
        Loc.Track(multiTracked, AutomationProperties.NameProperty, LangKeys.Close);
        Loc.Refresh();
        assert(
            Equals(ToolTip.GetTip(multiTracked), CadUiText.Get(LangKeys.Settings))
                && AutomationProperties.GetName(multiTracked) == CadUiText.Get(LangKeys.Close),
            "Loc.Track overwrote a different property tracked on the same control.");

        // Mixed-DPI floating window placement keeps secondary-monitor windows reachable and sizes them in target DIPs.
        NativeDockShell.ScreenArea[] mixedScreens =
        [
            new(0, 0, 3840, 2080, 2.0, true),
            new(3840, 0, 1920, 1040, 1.0, false)
        ];
        var onSecondary = NativeDockShell.PlaceOnScreen(4000, 100, 400, 300, mixedScreens);
        assert(onSecondary == (4000, 100, 400, 300), $"Mixed-DPI placement moved a visible secondary-monitor window: {onSecondary}.");
        var clampedOffscreen = NativeDockShell.PlaceOnScreen(8000, 100, 2400, 1400, mixedScreens);
        assert(
            clampedOffscreen.X >= 3840 && clampedOffscreen.Width <= 1920 && clampedOffscreen.Height <= 1040,
            $"Off-screen mixed-DPI window was not clamped to target monitor DIPs: {clampedOffscreen}.");

        // CadPropertyNumberBox must allow typing and stepping when Value starts null (mixed multi-entity selection).
        var mixedDouble = new Controls.CadPropertyNumberBox { Value = null, Minimum = 0, Maximum = 1, Interval = 0.05, ShowStepper = true };
        mixedDouble.Text = 0.5.ToString(System.Globalization.CultureInfo.CurrentCulture);
        assert(mixedDouble.Value is double d && Math.Abs(d - 0.5) < 1e-9, "Null double CadPropertyNumberBox rejected typed input.");
        var mixedInt = new Controls.CadPropertyNumberBox { Value = null, IsInteger = true, Interval = 1, ShowStepper = true };
        mixedInt.Step(1);
        assert(mixedInt.Value is int i && i == 1, "Null integer CadPropertyNumberBox failed to step.");
        mixedInt.Value = null;
        mixedInt.Text = "7";
        assert(mixedInt.Value is int typedInt && typedInt == 7, "Null integer CadPropertyNumberBox rejected typed integer input.");

        // MultiEntityPropertyView must expose real field labels (never 'Multiple values' as a field label).
        var multiView = new Views.Generated.MultiEntityPropertyView();
        var multipleValuesText = CadUiText.Get(LangKeys.MultipleValues);
        var mislabeled = multiView.GetLogicalDescendants().OfType<Control>()
            .Where(c => AutomationProperties.GetName(c) == multipleValuesText)
            .ToArray();
        assert(mislabeled.Length == 0, $"MultiEntityPropertyView still has {mislabeled.Length} control(s) named '{multipleValuesText}'.");

        // CadMessageLevelOption notifies Label changes on live language switch.
        var levelOption = CadMessageFilterConverter.Options[0];
        var levelNotified = false;
        void OnLevelChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs args)
        {
            if (args.PropertyName == nameof(CadMessageLevelOption.Label)) levelNotified = true;
        }
        levelOption.PropertyChanged += OnLevelChanged;
        try { CadUiText.NotifyLanguageChanged(); }
        finally { levelOption.PropertyChanged -= OnLevelChanged; }
        assert(levelNotified, "CadMessageLevelOption did not notify Label on language change.");

        report.Passed.Add("Multi-property Loc.Track, mixed-DPI placement, nullable numeric editing, MultiEntityPropertyView labels and message filter localization");
    }
}
