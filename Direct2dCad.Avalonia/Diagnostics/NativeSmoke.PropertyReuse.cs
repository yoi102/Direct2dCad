using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.LogicalTree;
using Direct2dCad.Db;
using Direct2dCad.Db.Geometry;
using Direct2dCad.ViewModels.Toolboxes.EntityProperty;

namespace Direct2dCad.Avalonia;

internal static partial class NativeSmoke
{
    /// <summary>
    /// The inspector keeps one mounted form per panel kind and hands it the panel of the entity selected now,
    /// instead of building a form on every click. The form must show the new entity, the selection must not
    /// edit the drawing, and a drawing the inspector leaves must not stay bound to a hidden form.
    /// </summary>
    private static async Task CheckPropertyFormReuseAsync(SmokeRun run)
    {
        var (window, report, main, vm, document, circleId) = (run.Window, run.Report, run.Main, run.Vm, run.Document, run.CircleId);
        var editor = vm.CadEditor;
        window.NativeDock.Select(main.EntityProperties);
        var inspector = window.ToolView(main.EntityProperties)!;
        var secondId = editor.AddCircle(new CadPointD(700, 650), 31);
        var lineId = editor.AddLine(new CadPointD(600, 600), new CadPointD(640, 615));
        var changes = editor.DocumentChangeVersion;
        string State() => string.Join("|", new[] { circleId, secondId, lineId }.Select(id => document.GetEntity(id)).Select(entity =>
            $"{entity.LayerId.Value}:{entity.Name}:{entity.ColorSource}:{entity.StrokeStyle}:{entity.Bounds}:{entity.IsVisible}:{entity.IsLocked}:" +
            $"{(entity as Direct2dCad.Db.Data.Entities.ICadFillStyledEntity)?.FillStyleId?.Value}"));
        var state = State();

        async Task<Control> ShowAsync(EntityId id, string what)
        {
            vm.SelectEntities([id]);
            await IdleAsync();
            window.UpdateLayout();
            var shown = PropertyForms(inspector).Where(form => form.IsVisible).ToArray();
            Assert(shown.Length == 1, $"{what}: {shown.Length} property forms are shown.");
            var panel = main.EntityProperties.Entity as EntityPropertyViewModel;
            Assert(panel is not null && ReferenceEquals(shown[0].DataContext, panel), $"{what}: the shown form is not bound to the selected entity's panel.");
            // Every selector of the form shows what its panel has selected, not nothing and not the last entity's.
            foreach (var combo in shown[0].GetLogicalDescendants().OfType<ComboBox>())
            {
                object? expected = combo.ItemsSource switch
                {
                    IEnumerable<EntityLayerOption> => panel!.SelectedLayerOption,
                    IEnumerable<EntityColorSourceOption> => panel!.SelectedColorSourceOption,
                    IEnumerable<StrokeDashStyleOption> => panel!.SelectedDashStyleOption,
                    IEnumerable<StrokeLineJoinOption> => panel!.SelectedLineJoinOption,
                    _ => combo
                };
                Assert(ReferenceEquals(expected, combo) || Equals(expected, combo.SelectedItem),
                    $"{what}: a selector shows {combo.SelectedItem ?? "nothing"} where its panel has {expected ?? "nothing"}.");
            }
            Assert(editor.DocumentChangeVersion == changes && State() == state, $"{what}: selecting an entity edited the drawing.");
            return shown[0];
        }

        bool Shows(Control form, double value) => form.GetLogicalDescendants().OfType<Controls.CadPropertyNumberBox>()
            .Any(box => box.Value is IConvertible and not string && Convert.ToDouble(box.Value) == value);

        var circleForm = await ShowAsync(circleId, "First circle");
        Assert(circleForm is Views.Generated.CirclePropertyView && Shows(circleForm, 12) && !Shows(circleForm, 31),
            "The first circle's form does not show its radius.");
        var again = await ShowAsync(secondId, "Second circle");
        Assert(ReferenceEquals(again, circleForm), "Selecting another circle built a new property form.");
        Assert(Shows(circleForm, 31) && !Shows(circleForm, 12), "The reused form still shows the first circle's radius.");
        var lineForm = await ShowAsync(lineId, "Line");
        Assert(lineForm is Views.Generated.LinePropertyView && !circleForm.IsVisible, "A line is not shown in its own form.");
        Assert(ReferenceEquals(await ShowAsync(circleId, "First circle again"), circleForm) && Shows(circleForm, 12) && !Shows(circleForm, 31),
            "Returning to the first circle did not reuse its form with its values.");
        var forms = PropertyForms(inspector).Count();

        // Leaving the drawing (its tab closed, or another one activated) unbinds every form, hidden ones included.
        main.EntityProperties.Attach(null);
        await IdleAsync();
        Assert(PropertyForms(inspector).All(form => !form.IsVisible && form.DataContext is not EntityPropertyViewModel),
            "A property form stayed bound to a drawing the inspector left.");
        main.EntityProperties.Attach(vm);
        await IdleAsync();
        window.UpdateLayout();
        Assert(ReferenceEquals(await ShowAsync(circleId, "Back in the drawing"), circleForm) && PropertyForms(inspector).Count() == forms,
            "Returning to the drawing did not reuse its property forms.");

        editor.DeleteEntities([secondId, lineId]);
        vm.SelectEntities([circleId]);
        await IdleAsync();
        // The forms were hidden and shown again. Headless pointer input is hit-tested against the last rendered
        // frame, so the checks that click in the inspector next need one drawn now.
        window.UpdateLayout();
        if (report.HeadlessWindowing)
            window.CaptureRenderedFrame()?.Dispose();
        report.Passed.Add("Property inspector reuses one form per panel kind across selections without editing the drawing, and unbinds them when it leaves the drawing");
    }

    private static IEnumerable<Control> PropertyForms(Control inspector) => inspector.GetLogicalDescendants().OfType<UserControl>()
        .Where(form => form.GetType().Namespace == typeof(Views.Generated.CirclePropertyView).Namespace &&
                       form.GetType().Name.EndsWith("PropertyView", StringComparison.Ordinal));
}
