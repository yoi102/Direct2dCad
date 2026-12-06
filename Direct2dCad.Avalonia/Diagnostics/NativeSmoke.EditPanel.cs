using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.LogicalTree;
using Avalonia.VisualTree;
using Direct2dCad.ViewModels.Enums;

namespace Direct2dCad.Avalonia;

internal static partial class NativeSmoke
{
    /// <summary>
    /// WPF parity of the curve-edit panel and the status bar: the panel is shown once, over the canvas (WPF
    /// CadDocumentView); a click on it hands the keyboard back to the canvas; and the WPF automation ids exist once.
    /// </summary>
    private static async Task CheckEditPanelAndStatusIdsAsync(SmokeRun run)
    {
        var (window, report, main, vm, editor) = (run.Window, run.Report, run.Main, run.Vm, run.EditorView);
        static int CountId(IEnumerable<object> elements, string id) =>
            elements.OfType<Control>().Count(control => AutomationProperties.GetAutomationId(control) == id);

        vm.ClearSelection();
        // The inspector must be realized, or a second panel inside it could not be seen.
        window.NativeDock.Select(main.EntityProperties);
        vm.SetToolMode(CadCanvasToolMode.Offset);
        try
        {
            await IdleAsync();
            window.UpdateLayout();
            var inspector = window.ToolView(main.EntityProperties)!;
            Assert(inspector.IsEffectivelyVisible, "The property inspector was not shown for the edit-panel check.");
            var panels = window.GetVisualDescendants().OfType<Views.Generated.CadEditParametersView>().Where(panel => panel.IsEffectivelyVisible).ToArray();
            Assert(
                panels.Length == 1 && editor.IsVisualAncestorOf(panels[0])
                    && !inspector.GetVisualDescendants().OfType<Views.Generated.CadEditParametersView>().Any(),
                $"The Offset edit panel is shown {panels.Length} times; WPF shows it once, over the canvas.");
            foreach (var id in new[] { "EditParametersSurface", "EditStepPrompt", "EditFeedback", "EditAdvanceButton", "EditReselectButton" })
            {
                var count = CountId(window.GetVisualDescendants(), id);
                Assert(count == 1, $"Automation id {id} appears {count} times in the main window.");
            }
            report.Passed.Add("The curve-edit panel appears once, over the canvas, with unique WPF automation ids");

            if (report.HeadlessWindowing)
            {
                // A real routed click: the button takes focus on press, then its Click must return focus to the canvas
                // (so Enter does not click it again) and still run its command.
                vm.CadEditor.Selection.Replace([run.CircleId]);
                Assert(vm.CadEditor.Selection.Count == 1, "The reselect fixture has no selection to clear.");
                var reselect = panels[0].GetVisualDescendants().OfType<Button>().Single(b => AutomationProperties.GetAutomationId(b) == "EditReselectButton");
                var centre = reselect.TranslatePoint(new Point(reselect.Bounds.Width / 2, reselect.Bounds.Height / 2), window)!.Value;
                window.MouseDown(centre, MouseButton.Left);
                window.MouseUp(centre, MouseButton.Left);
                await IdleAsync();
                Assert(vm.CadEditor.Selection.Count == 0, "Clicking Reselect on the edit panel did not run its command.");
                Assert(
                    editor.Canvas.IsFocused,
                    $"After an edit-panel click the keyboard stayed on {window.FocusManager?.GetFocusedElement()?.GetType().Name ?? "nothing"}; WPF returns it to the canvas.");
                report.Passed.Add("An edit-panel click runs its command and returns the keyboard to the canvas like WPF");
            }
        }
        finally
        {
            vm.SetToolMode(CadCanvasToolMode.Select);
            editor.Canvas.Focus();
        }

        // The status details flyout is not shown, so its WPF ids are read from its content.
        var details = window.GetVisualDescendants().OfType<Button>().Single(b => AutomationProperties.GetAutomationId(b) == "ViewSettingsButton");
        var panel = (Control)((Flyout)details.Flyout!).Content!;
        var detailIds = new[]
        {
            "StatusViewSettingsPanel", "PolarAngleInput", "SnapToleranceInput", "EndpointSnapToggle", "MidpointSnapToggle", "CenterSnapToggle",
            "IntersectionSnapToggle", "PerpendicularSnapToggle", "TangentSnapToggle", "QuadrantSnapToggle", "NearestSnapToggle",
            "OriginMarkerSelector", "SnapMarkerSelector", "BackgroundColorPicker", "CloseViewSettingsButton"
        };
        foreach (var id in detailIds)
        {
            var count = CountId(panel.GetLogicalDescendants().Prepend(panel), id);
            Assert(count == 1, $"Status details automation id {id} appears {count} times.");
        }
        // Its close button closes it, as WPF's popup's does.
        var flyout = (Flyout)details.Flyout!;
        flyout.ShowAt(details);
        await IdleAsync();
        Assert(flyout.IsOpen, "The status details flyout did not open.");
        panel.GetLogicalDescendants().OfType<Button>().Single(b => AutomationProperties.GetAutomationId(b) == "CloseViewSettingsButton")
            .RaiseEvent(new global::Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
        await IdleAsync();
        Assert(!flyout.IsOpen, "The status details close button did not close its flyout.");
        foreach (var id in new[] { "MainStatusBarSurface", "CurrentToolStatusText", "ShowDrawingAssistantButton", "ActiveDrawingLayerSelector" })
        {
            var count = CountId(window.GetVisualDescendants(), id);
            Assert(count == 1, $"Status bar automation id {id} appears {count} times.");
        }
        report.Passed.Add($"The status bar and its details carry the WPF automation ids, including all {detailIds.Count(id => id.EndsWith("SnapToggle", StringComparison.Ordinal))} snap modes");
    }
}
