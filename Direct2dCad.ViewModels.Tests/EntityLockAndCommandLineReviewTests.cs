using System.ComponentModel;
using Direct2dCad.CommandLine;
using Direct2dCad.Db;
using Direct2dCad.Db.Cad;
using Direct2dCad.Db.Data.Entities;
using Direct2dCad.Db.Geometry;
using Direct2dCad.Lang;
using Direct2dCad.ViewModels.Services.Platform.Notifications;
using Direct2dCad.ViewModels.Toolboxes.EntityProperty;

namespace Direct2dCad.ViewModels.Tests;

/// <summary>
/// The Locked checkbox did nothing in a read-only drawing and, on a locked layer, threw out of the binding setter so
/// the box stayed checked; the multi-selection inspector and the command line had no lock. EXPLODE, PURGE and INSERT
/// reported "nothing to do" or an English text whatever went wrong, and showed a snackbar as well as their output.
/// </summary>
public sealed class EntityLockAndCommandLineReviewTests
{
    [Fact]
    public void TheLockCheckboxIsDisabledInAReadOnlyDrawingAndSaysWhy()
    {
        using var context = new CadToolboxTestContext();
        var (circle, panel) = SelectedCircle(context);
        context.Document.CadEditor.Document.SetCompatibilityReadOnly("review");
        var changes = Track(panel);

        Assert.False(((IEntitySettingsPropertySectionViewModel)panel).CanChangeEntityLock);
        panel.IsLocked = true;

        Assert.False(circle.IsLocked);
        Assert.False(panel.IsLocked);
        Assert.Contains(nameof(panel.IsLocked), changes); // the checkbox reads the model again
        Assert.Contains(context.Platform.SnackbarMessages,
            message => Equals(message.Content, CadUiText.Get(LangKeys.CompatibilityReadOnly)));
    }

    [Fact]
    public void LockingAnEntityOnALockedLayerIsReportedAndTheCheckboxFollowsTheModel()
    {
        using var context = new CadToolboxTestContext();
        var vm = context.Document;
        var layer = vm.CadEditor.Document.CreateLayer("Locked", CadColor.Red, CadLineWeight.Default);
        var (circle, panel) = SelectedCircle(context, layer);
        vm.CadEditor.SetLayerState(layer, isVisible: true, isLocked: true, isFrozen: false);
        context.Publish();
        var changes = Track(panel);
        Assert.False(panel.CanChangeEntityLock);

        panel.IsLocked = true; // threw "Layer is locked" out of the binding setter

        Assert.False(circle.IsLocked);
        Assert.False(panel.IsLocked);
        Assert.Contains(nameof(panel.IsLocked), changes);
        Assert.Contains(context.Platform.SnackbarMessages,
            message => Equals(message.Content, CadUiText.Get(LangKeys.LockOnLockedLayer)) && message.Level == CadMessageLevel.Error);

        // Unlocking stays possible on a locked layer.
        vm.CadEditor.SetLayerState(layer, isVisible: true, isLocked: false, isFrozen: false);
        panel.IsLocked = true;
        vm.CadEditor.SetLayerState(layer, isVisible: true, isLocked: true, isFrozen: false);
        context.Publish();
        Assert.True(panel.CanChangeEntityLock);
        panel.IsLocked = false;
        Assert.False(circle.IsLocked);
    }

    [Fact]
    public void TheMultiSelectionInspectorLocksAndUnlocksTheSelectionInOneUndoStep()
    {
        using var context = new CadToolboxTestContext();
        var vm = context.Document;
        var first = vm.CadEditor.AddLine(new(0, 0), new(10, 0));
        var second = vm.CadEditor.AddLine(new(0, 5), new(10, 5));
        var document = vm.CadEditor.Document;
        vm.SelectEntities([first, second]);
        context.Properties.Attach(vm);
        var panel = Assert.IsType<MultiEntityPropertyViewModel>(context.Properties.Entity);
        Assert.False(panel.IsLocked);
        Assert.True(panel.CanChangeLock);

        panel.IsLocked = true;
        context.Publish();

        Assert.True(document.GetEntity(first).IsLocked);
        Assert.True(document.GetEntity(second).IsLocked);
        Assert.Equal("Set Entity Locked", vm.CadEditor.DocumentCommands.NextUndoName);
        vm.Undo();
        Assert.False(document.GetEntity(first).IsLocked);
        Assert.False(document.GetEntity(second).IsLocked);

        vm.CadEditor.SetEntityLocked(first, true);
        context.Publish();
        panel = Assert.IsType<MultiEntityPropertyViewModel>(context.Properties.Entity);
        Assert.Null(panel.IsLocked);
        Assert.True(panel.HasMixedLock);
        panel.IsLocked = false;
        context.Publish();
        Assert.False(document.GetEntity(first).IsLocked);
        Assert.False(document.GetEntity(second).IsLocked);
    }

    [Fact]
    public void TheMultiSelectionLockIsDisabledWhereTheLockCommandWouldRefuse()
    {
        using var context = new CadToolboxTestContext();
        var vm = context.Document;
        var layer = vm.CadEditor.Document.CreateLayer("Locked", CadColor.Red, CadLineWeight.Default);
        var first = vm.CadEditor.AddLine(new(0, 0), new(10, 0));
        var second = vm.CadEditor.AddLine(new(0, 5), new(10, 5), layer);
        vm.CadEditor.SetLayerState(layer, isVisible: true, isLocked: true, isFrozen: false);
        vm.SelectEntities([first, second]);
        context.Properties.Attach(vm);
        var panel = Assert.IsType<MultiEntityPropertyViewModel>(context.Properties.Entity);
        Assert.False(panel.CanChangeLock);

        panel.IsLocked = true;

        Assert.False(vm.CadEditor.Document.GetEntity(first).IsLocked);
        Assert.False(panel.IsLocked);
        Assert.Contains(context.Platform.SnackbarMessages,
            message => Equals(message.Content, CadUiText.Get(LangKeys.LockOnLockedLayer)));
    }

    [Fact]
    public void LockAndUnlockCommandsChangeTheSelectionInOneUndoStep()
    {
        using var context = new CadToolboxTestContext();
        var vm = context.Document;
        var cli = new CadCommandLineService();
        var document = vm.CadEditor.Document;
        var layer = document.CreateLayer("Locked", CadColor.Red, CadLineWeight.Default);
        var first = vm.CadEditor.AddLine(new(0, 0), new(10, 0));
        var second = vm.CadEditor.AddLine(new(0, 5), new(10, 5));
        var onLockedLayer = vm.CadEditor.AddLine(new(0, 9), new(10, 9), layer);
        vm.CadEditor.SetLayerState(layer, isVisible: true, isLocked: true, isFrozen: false);

        Assert.False(cli.Execute("LOCK", vm).Success); // nothing selected
        vm.SelectEntities([first, second, onLockedLayer]);
        var locked = cli.Execute("LOCK", vm);
        Assert.True(locked.Success, locked.Message);
        Assert.Equal(CadUiText.Format(LangKeys.L10nTerminalLockedSkippedFormat, 2, 1), locked.Message);
        Assert.True(document.GetEntity(first).IsLocked);
        Assert.True(document.GetEntity(second).IsLocked);
        Assert.False(document.GetEntity(onLockedLayer).IsLocked);
        Assert.True(vm.HasLockedSelectedEntities);
        vm.SelectEntities([first]);
        Assert.Equal(CadUiText.Get(LangKeys.L10nTerminalAlreadyLocked), cli.Execute("LOCK", vm).Message);
        vm.SelectEntities([first, second, onLockedLayer]);

        vm.Undo();
        Assert.False(document.GetEntity(first).IsLocked);
        Assert.False(document.GetEntity(second).IsLocked);
        vm.Redo();

        var unlocked = cli.Execute("UNLOCK", vm);
        Assert.True(unlocked.Success, unlocked.Message);
        Assert.Equal(CadUiText.Format(LangKeys.L10nTerminalUnlockedFormat, 2), unlocked.Message);
        Assert.False(document.GetEntity(first).IsLocked);
        Assert.False(cli.Execute("UNLOCK", vm).Success);
        Assert.Empty(context.Platform.SnackbarMessages);

        document.SetCompatibilityReadOnly("review");
        Assert.Equal(CadUiText.Get(LangKeys.CompatibilityReadOnly), cli.Execute("LOCK", vm).Message);
    }

    [Fact]
    public void ExplodePurgeAndInsertSayTheDrawingIsReadOnly()
    {
        using var context = new CadToolboxTestContext();
        var vm = context.Document;
        var cli = new CadCommandLineService();
        var polyline = vm.CadEditor.AddPolyline([new(0, 0), new(10, 0), new(10, 5)], closed: false);
        var blockId = vm.CadEditor.Document.CreateBlockDefinition("Pin", CadPointD.Origin);
        vm.SelectEntities([polyline]);
        vm.CadEditor.Document.SetCompatibilityReadOnly("review");
        var readOnly = CadUiText.Get(LangKeys.CompatibilityReadOnly);

        foreach (var command in new[] { "EXPLODE", "PURGE", "INSERT Pin" })
        {
            var result = cli.Execute(command, vm);
            Assert.False(result.Success);
            Assert.Equal(readOnly, result.Message);
        }
        Assert.False(vm.CadEditor.Document.GetEntity(polyline).IsErased);
        Assert.True(vm.CadEditor.Document.Blocks.ContainsKey(blockId));
        Assert.Empty(context.Platform.SnackbarMessages); // the command line output is the message
    }

    [Fact]
    public void InsertReportsAMissingBlockInTheUiLanguage()
    {
        using var context = new CadToolboxTestContext();
        var result = new CadCommandLineService().Execute("INSERT Missing", context.Document);

        Assert.False(result.Success);
        Assert.Equal(CadUiText.Format(LangKeys.L10nTerminalBlockNotFoundFormat, "Missing"), result.Message);
    }

    [Fact]
    public void ExplodeFailuresGiveALocalizedHeadlineInTheSnackbarAndTheCommandLine()
    {
        using var context = new CadToolboxTestContext();
        var vm = context.Document;
        var document = vm.CadEditor.Document;
        var blockId = document.CreateBlockDefinition("Bracket", CadPointD.Origin);
        var inner = document.AddLine(new(0, 0), new(5, 0));
        document.MoveEntityToBlock(inner.Id, blockId);
        var reference = vm.CadEditor.InsertBlockReference(blockId, new(10, 10), LayerId.Default, 0, 2.0, 1.0);
        vm.SelectEntities([reference]);
        var headline = CadUiText.Get("ExplodeNonUniformBlock");

        Assert.Equal((0, 0), vm.ExplodeSelection());

        var shown = Assert.Single(context.Platform.SnackbarMessages);
        Assert.Equal(headline, shown.Content);
        Assert.Equal(CadMessageLevel.Error, shown.Level);
        Assert.Equal(headline, vm.StepInputError);
        Assert.Contains("non-uniformly scaled", vm.EditErrorDetail, StringComparison.Ordinal);

        context.Platform.SnackbarMessages.Clear();
        var result = new CadCommandLineService().Execute("EXPLODE", vm);
        Assert.False(result.Success);
        Assert.Equal(headline, result.Message);
        Assert.Empty(context.Platform.SnackbarMessages);
        Assert.False(document.GetEntity(reference).IsErased);
    }

    [Fact]
    public void ExplodeAndPurgeFromTheCommandLineReportOnlyInItsOutput()
    {
        using var context = new CadToolboxTestContext();
        var vm = context.Document;
        var cli = new CadCommandLineService();
        var polyline = vm.CadEditor.AddPolyline([new(0, 0), new(10, 0), new(10, 5)], closed: false);
        vm.SelectEntities([polyline]);

        var exploded = cli.Execute("EXPLODE", vm);
        vm.CadEditor.Document.CreateBlockDefinition("Unused", CadPointD.Origin);
        var purged = cli.Execute("PURGE", vm);
        var nothing = cli.Execute("PURGE", vm);

        Assert.True(exploded.Success);
        Assert.True(purged.Success);
        Assert.False(nothing.Success);
        Assert.Equal(CadUiText.Get("NothingToPurge"), nothing.Message);
        Assert.Empty(context.Platform.SnackbarMessages);
    }

    private static (CadCircle Circle, CirclePropertyViewModel Panel) SelectedCircle(
        CadToolboxTestContext context, LayerId? layer = null)
    {
        var vm = context.Document;
        var circle = vm.CadEditor.Document.AddCircle(new(0, 0), 10, layer ?? LayerId.Default);
        vm.SelectEntities([circle.Id]);
        context.Properties.Attach(vm);
        return (circle, Assert.IsType<CirclePropertyViewModel>(context.Properties.Entity));
    }

    private static List<string?> Track(INotifyPropertyChanged model)
    {
        var names = new List<string?>();
        model.PropertyChanged += (_, e) => names.Add(e.PropertyName);
        return names;
    }
}
