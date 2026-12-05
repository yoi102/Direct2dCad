using Direct2dCad.Db;
using Direct2dCad.Db.Cad;
using Direct2dCad.Db.Cad.Settings;
using Direct2dCad.Db.Geometry;
using Direct2dCad.ViewModels.Settings;
using Direct2dCad.ViewModels.Toolboxes;

namespace Direct2dCad.ViewModels.Tests;

public sealed class Pass2ViewModelsReviewTests
{
    [Fact]
    public void DocumentSettingsApply_PreservesCustomSnapSettingsAndGridSnapSpacing()
    {
        using var context = new CadToolboxTestContext();
        var dialogs = new RecordingDialogService();
        using var tab = context.CreateEditorTab(dialogs, new RecordingFileDialogs(), new RecordingDocumentWriter());
        var document = context.Document.CadEditor.Document;

        var customSnap = new CadSnapSettings
        {
            GridEnabled = true,
            ObjectsEnabled = false,
            PolarEnabled = true,
            PolarIncrementDegrees = 15,
            Modes = CadObjectSnapModes.Midpoint | CadObjectSnapModes.Center
        };
        document.ViewSettings.Snap = customSnap;
        document.ViewSettings.Grid.SnapSpacingX = 2.5;
        document.ViewSettings.Grid.SnapSpacingY = 5.0;

        var vm = new DocumentSettingsViewModel(tab, dialogs);
        vm.Display.BackgroundColor = CadColor.FromRgb(12, 34, 56);
        Assert.True(vm.TryApply());

        Assert.Equal(customSnap, document.ViewSettings.Snap);
        Assert.Equal(2.5, document.ViewSettings.Grid.SnapSpacingX);
        Assert.Equal(5.0, document.ViewSettings.Grid.SnapSpacingY);
        Assert.Equal(CadColor.FromRgb(12, 34, 56), document.ViewSettings.BackgroundColor);
    }

    [Fact]
    public void ReadOnlyDocument_BlocksEditBlockDefinitionAndDisablesBlocksToolboxActions()
    {
        using var context = new CadToolboxTestContext();
        var document = context.Document.CadEditor.Document;
        var line = document.AddLine(CadPointD.Origin, new CadPointD(10, 0));
        var blockId = context.Document.CadEditor.CreateBlock([line.Id], "Part", CadPointD.Origin, LayerId.Default).CreatedBlockId!.Value;
        document.SetCompatibilityReadOnly("Read-only file.");

        Assert.Throws<InvalidOperationException>(() => context.Document.EditBlockDefinition(blockId));

        var toolbox = context.CreateBlocks(new RecordingDialogService());
        toolbox.Attach(context.Document);
        toolbox.IsOpen = true;
        toolbox.SelectedBlock = Assert.Single(toolbox.Blocks, b => b.BlockId == blockId);

        Assert.False(toolbox.InsertCommand.CanExecute(null));
        Assert.False(toolbox.EditCommand.CanExecute(null));
        Assert.False(toolbox.DeleteCommand.CanExecute(null));
    }
}
