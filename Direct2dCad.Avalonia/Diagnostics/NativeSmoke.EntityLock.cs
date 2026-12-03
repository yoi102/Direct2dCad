using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.LogicalTree;
using Avalonia.VisualTree;
using Direct2dCad.Db;
using Direct2dCad.Db.Cad;
using Direct2dCad.Db.Data.Entities;
using Direct2dCad.ViewModels.Toolboxes.EntityProperty;

namespace Direct2dCad.Avalonia;

internal static partial class NativeSmoke
{
    /// <summary>
    /// A locked entity's property form is read-only, yet its Locked checkbox must unlock it, alone or in a
    /// multi-selection. The generated forms disabled themselves as a whole, the checkbox included.
    /// </summary>
    private static async Task CheckLockedPropertyFormsAsync(SmokeRun run)
    {
        var (window, report, main, vm, document, circleId) = (run.Window, run.Report, run.Main, run.Vm, run.Document, run.CircleId);
        var other = document.Entities.Values.First(entity =>
            entity is { IsErased: false, IsLocked: false } && entity.Id != circleId &&
            entity.OwnerBlockId.Equals(BlockId.ModelSpace) && CadEntityAccessPolicy.IsEditable(document, entity)).Id;
        // One window for both forms: a second headless window did not receive the clicks.
        var form = new Window { Width = 400, Height = 1200 };
        try
        {
            form.Show(window);
            vm.CadEditor.SetEntityLocked(circleId, true);
            vm.SelectEntities([circleId, other]);
            await IdleAsync();
            var multiple = main.EntityProperties.Entity as MultiEntityPropertyViewModel;
            Assert(multiple is { IsEditable: false, CanChangeLock: true, IsLocked: null, HasMixedLock: true },
                "A selection with a locked entity is not read-only and unlockable.");
            await CheckMultipleValuesHintAsync(form, multiple!);
            // Mixed shows as indeterminate; a click unlocks them all.
            await ClickLockAsync(form, multiple!, "MultiEntityLockedCheckBox");
            Assert(!document.GetEntity(circleId).IsLocked && !document.GetEntity(other).IsLocked,
                "The Locked checkbox of a selection with a locked entity did not unlock it.");

            vm.CadEditor.SetEntityLocked(circleId, true);
            vm.SelectEntities([circleId]);
            await IdleAsync();
            var single = main.EntityProperties.Entity as CirclePropertyViewModel;
            Assert(single is { IsEditable: false, CanChangeEntityLock: true, IsLocked: true },
                "A locked circle's properties are not read-only and unlockable.");
            await ClickLockAsync(form, single!, "EntityLockedCheckBox");
            Assert(!document.GetEntity(circleId).IsLocked, "The Locked checkbox of a locked circle did not unlock it.");

            // The OLE object of the OLE check. Its form had no lock and disabled itself as a whole, so a locked OLE
            // object could not be unlocked there; WPF shows OLE objects through the image form, lock included.
            var oleId = document.Entities.Values.OfType<CadOleObject>().FirstOrDefault(entity => !entity.IsErased)?.Id;
            Assert(oleId is not null, "The OLE object of the OLE check is gone.");
            vm.CadEditor.SetEntityLocked(oleId!.Value, true);
            vm.SelectEntities([oleId.Value]);
            await IdleAsync();
            var ole = main.EntityProperties.Entity as OleObjectPropertyViewModel;
            Assert(ole is { IsEditable: false, CanChangeEntityLock: true, IsLocked: true },
                "A locked OLE object's properties are not read-only and unlockable.");
            await ClickLockAsync(form, ole!, "EntityLockedCheckBox");
            Assert(!document.GetEntity(oleId.Value).IsLocked, "The Locked checkbox of a locked OLE object did not unlock it.");
        }
        finally { form.Close(); }
        // The later checks start from the circle selected, as the colour source check left it.
        vm.SelectEntities([circleId]);
        await IdleAsync();
        report.Passed.Add(
            "Read-only property forms of locked entities and OLE objects keep their Locked checkbox usable, alone and in a multi-selection that shows its mixed lock");
    }

    // As in WPF, a multi-selection form says "Multiple values" above an editor whose entities disagree (the lock here),
    // rather than showing the first entity's value as everyone's.
    private static async Task CheckMultipleValuesHintAsync(Window form, MultiEntityPropertyViewModel model)
    {
        var view = KnownViews.Create(model)!;
        form.Content = view;
        await IdleAsync();
        foreach (var expander in view.GetLogicalDescendants().OfType<Expander>())
            expander.IsExpanded = true;
        await IdleAsync();
        form.UpdateLayout();
        var text = Direct2dCad.Lang.CadUiText.Get(Direct2dCad.Lang.LangKeys.MultipleValues);
        var hints = view.GetLogicalDescendants().OfType<TextBlock>().Where(block => block.Text == text).ToArray();
        Assert(hints.Length == 8, $"The multi-selection form has {hints.Length} \"{text}\" hints instead of WPF's eight.");
        var lockHint = hints.Where(hint => hint.IsEffectivelyVisible && hint.GetVisualAncestors().Contains(form)).ToArray();
        var lockBox = view.GetLogicalDescendants().OfType<CheckBox>()
            .Single(box => AutomationProperties.GetAutomationId(box) == "MultiEntityLockedCheckBox");
        Assert(lockHint.Any(hint => hint.Parent is Panel panel && panel.Children.Contains(lockBox)),
            "A selection with locked and unlocked entities does not say its lock has multiple values.");
    }

    // Checks that only the lock is usable on the read-only form, then clicks it, which no click reaches while disabled.
    private static async Task ClickLockAsync(Window form, object model, string checkBoxId)
    {
        var view = KnownViews.Create(model)!;
        form.Content = view;
        await IdleAsync();
        // The lock sits in the Advanced group.
        foreach (var expander in view.GetLogicalDescendants().OfType<Expander>())
            expander.IsExpanded = true;
        await IdleAsync();
        form.UpdateLayout();
        var lockBox = view.GetLogicalDescendants().OfType<CheckBox>().Single(box => AutomationProperties.GetAutomationId(box) == checkBoxId);
        // Hidden groups (opacity for a selection without images) are never templated: their editors are not in the
        // visual tree and inherit neither visibility nor enabled state.
        var editors = view.GetLogicalDescendants().OfType<Control>()
            .Where(control => control is Controls.CadPropertyNumberBox { IsReadOnly: false } or ComboBox or CheckBox &&
                              control != lockBox && control.GetVisualAncestors().Contains(form) && control.IsEffectivelyVisible)
            .ToArray();
        Assert(lockBox.IsEffectivelyEnabled && lockBox.IsEffectivelyVisible && lockBox.IsChecked != false,
            $"{checkBoxId} is not usable on a read-only form.");
        var enabled = editors.Where(editor => editor.IsEffectivelyEnabled)
            .Select(editor => $"{editor.GetType().Name} {AutomationProperties.GetName(editor)}");
        Assert(editors.Length > 0 && !enabled.Any(), $"{checkBoxId}: the rest of a read-only form is editable: {string.Join(", ", enabled)}.");

        // A fresh form with only the lock's group open fits the window, so the click lands where the lock is drawn.
        view = KnownViews.Create(model)!;
        form.Content = view;
        await IdleAsync();
        lockBox = view.GetLogicalDescendants().OfType<CheckBox>().Single(box => AutomationProperties.GetAutomationId(box) == checkBoxId);
        foreach (var expander in lockBox.GetLogicalAncestors().OfType<Expander>())
            expander.IsExpanded = true;
        // The group opens with an animation, and pointer input is hit-tested against the rendered scene: render until
        // the lock is drawn under the point (two seconds at most).
        var point = default(Point);
        Visual? hit = null;
        for (var attempt = 0; attempt < 40 && hit != lockBox && hit?.GetVisualAncestors().Contains(lockBox) != true; attempt++)
        {
            await Task.Delay(50);
            form.UpdateLayout();
            form.CaptureRenderedFrame()?.Dispose();
            point = lockBox.TranslatePoint(new Point(10, lockBox.Bounds.Height / 2), form)!.Value;
            hit = form.InputHitTest(point) as Visual;
        }
        Assert(hit == lockBox || hit?.GetVisualAncestors().Contains(lockBox) == true, $"{checkBoxId} is covered at {point} by {hit}.");
        form.MouseDown(point, MouseButton.Left);
        form.MouseUp(point, MouseButton.Left);
        await IdleAsync();
        Assert(lockBox.IsChecked == false, $"{checkBoxId} was not unchecked by a click at {point}.");
    }
}
