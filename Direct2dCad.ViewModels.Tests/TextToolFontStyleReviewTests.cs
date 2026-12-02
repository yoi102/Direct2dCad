using Direct2dCad.Db;
using Direct2dCad.Db.Cad;
using Direct2dCad.Db.Data.Styles;
using Direct2dCad.Db.Geometry;
using Direct2dCad.ViewModels.Enums;
using Direct2dCad.ViewModels.Toolboxes.EntityProperty;

namespace Direct2dCad.ViewModels.Tests;

/// <summary>
/// Choosing the text tool's font created its style straight in the document, outside the history: undo left it
/// behind and every font tried added another unused style.
/// </summary>
public sealed class TextToolFontStyleReviewTests
{
    [Fact]
    public void TryingFontsLeavesOnlyTheChosenStyleAndUndoRemovesEveryOne()
    {
        using var context = new CadToolboxTestContext();
        var vm = context.Document;
        var document = vm.CadEditor.Document;
        var panel = TextToolPanel(context);
        var before = TextStyleIds(document);

        panel.SelectedFontFamily = "Arial";
        Assert.NotNull(vm.DrawingDefaults.TextStyleId);
        Assert.Equal("Create Text Style", vm.CadEditor.DocumentCommands.NextUndoName);
        panel.SelectedFontFamily = "Courier New";
        panel.SelectedFontFamily = "Times New Roman";

        var added = Assert.Single(document.Styles.Values.OfType<CadTextStyle>(), style => !before.Contains(style.Id));
        Assert.Equal("Times New Roman", added.FontFamily);
        Assert.Equal(vm.DrawingDefaults.TextStyleId, added.Id);

        vm.Undo();
        vm.Undo();
        vm.Undo();
        Assert.Equal(before, TextStyleIds(document));
        Assert.False(vm.CadEditor.DocumentCommands.CanUndo);
    }

    [Fact]
    public void AFontStyleTextIsDrawnWithStays()
    {
        using var context = new CadToolboxTestContext();
        var vm = context.Document;
        var document = vm.CadEditor.Document;
        var panel = TextToolPanel(context);
        panel.SelectedFontFamily = "Arial";
        var arial = vm.DrawingDefaults.TextStyleId!.Value;
        var text = vm.CadEditor.AddText("CAD", new CadPointD(0, 0), 5, textStyleId: arial);

        panel.SelectedFontFamily = "Courier New";
        Assert.True(document.Styles.ContainsKey(arial));

        // Choosing Arial again reuses its style rather than making a second one.
        panel.SelectedFontFamily = "Arial";
        Assert.Equal(arial, vm.DrawingDefaults.TextStyleId);
        Assert.Single(document.Styles.Values.OfType<CadTextStyle>(), style => style.FontFamily == "Arial");
        Assert.Equal(arial, ((Direct2dCad.Db.Data.Entities.CadText)document.GetEntity(text)).TextStyleId);
    }

    private static TransientTextPropertyViewModel TextToolPanel(CadToolboxTestContext context)
    {
        context.Document.SetToolMode(CadCanvasToolMode.Text);
        context.Properties.Attach(context.Document);
        return Assert.IsType<TransientTextPropertyViewModel>(context.Properties.Entity);
    }

    private static HashSet<StyleId> TextStyleIds(CadDocument document) =>
        document.Styles.Values.OfType<CadTextStyle>().Select(style => style.Id).ToHashSet();
}
