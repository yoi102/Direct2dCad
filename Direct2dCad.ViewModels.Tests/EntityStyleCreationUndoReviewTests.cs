using Direct2dCad.Application.Tools;
using Direct2dCad.Commands;
using Direct2dCad.Db;
using Direct2dCad.Db.Data.Entities;
using Direct2dCad.Db.Geometry;
using Direct2dCad.Editor;
using Direct2dCad.ViewModels.Toolboxes.EntityProperty;

namespace Direct2dCad.ViewModels.Tests;

/// <summary>
/// The property editors used to create a missing shared fill style (and its hatch pattern) or font text style
/// straight in the document before assigning it with a command, so undo left the style behind and the document
/// was not restored. The style and pattern are now created by commands in the assignment's undo batch.
/// </summary>
public sealed class EntityStyleCreationUndoReviewTests
{
    public static TheoryData<string> FillEditors => new()
    {
        "Circle", "Ellipse", "Rectangle", "Polygon", "Spline", "Region", "MultiSelection"
    };

    [Theory]
    [MemberData(nameof(FillEditors))]
    public void NewFillStyleAndPatternAreUndoneAndRedoneWithTheAssignment(string editorKind)
    {
        using var context = new CadToolboxTestContext();
        var editor = context.Document.CadEditor;
        var document = editor.Document;
        var entities = Add(editor, editorKind);
        var (options, select) = Select(context, entities);
        var styles = StyleIds(editor);
        var patterns = PatternIds(editor);

        // A built-in hatch whose pattern and style do not exist yet: both must be created.
        var hatch = options.First(option => option.Kind == FillStyleOptionKind.Hatch && option.Id is null);
        select(hatch);

        var filled = Assert.Single(entities.Select(entity => entity.GetFillStyleId()).Distinct());
        Assert.NotNull(filled);
        Assert.Contains(filled.Value.Value, StyleIds(editor));
        Assert.DoesNotContain(filled.Value.Value, styles);
        Assert.True(PatternIds(editor).Count > patterns.Count);
        // The created style and pattern are part of the assignment, so Undo names the assignment.
        Assert.Equal("Set Entity Fill Style", editor.DocumentCommands.NextUndoName);

        editor.Undo();
        context.Publish();
        Assert.All(entities, entity => Assert.Null(entity.GetFillStyleId()));
        Assert.Equal(styles, StyleIds(editor));
        Assert.Equal(patterns, PatternIds(editor));

        editor.Redo();
        context.Publish();
        Assert.All(entities, entity => Assert.Equal(filled, entity.GetFillStyleId()));
        Assert.Contains(filled.Value.Value, StyleIds(editor));
        Assert.True(PatternIds(editor).Count > patterns.Count);
        Assert.Same(document, editor.Document);
    }

    [Fact]
    public void NewFontStyleIsUndoneAndRedoneWithTheTextAssignment()
    {
        using var context = new CadToolboxTestContext();
        var editor = context.Document.CadEditor;
        var text = editor.Document.AddText("CAD", new CadPointD(0, 0), 10);
        context.Document.SelectEntities([text.Id]);
        context.Properties.Attach(context.Document);
        var panel = Assert.IsType<TextPropertyViewModel>(context.Properties.Entity);
        var styles = StyleIds(editor);

        panel.SelectedFontFamily = "Arial";

        var fontStyle = Assert.IsType<StyleId>(text.TextStyleId);
        Assert.DoesNotContain(fontStyle.Value, styles);
        Assert.Equal("Set Text Style", editor.DocumentCommands.NextUndoName);
        editor.Undo();
        context.Publish();
        Assert.Null(text.TextStyleId);
        Assert.Equal(styles, StyleIds(editor));
        editor.Redo();
        context.Publish();
        Assert.Equal(fontStyle, text.TextStyleId);
        Assert.Contains(fontStyle.Value, StyleIds(editor));
    }

    [Fact]
    public void ReselectingTheCurrentFillRecordsNoCommand()
    {
        using var context = new CadToolboxTestContext();
        var editor = context.Document.CadEditor;
        var circle = editor.Document.AddCircle(new CadPointD(0, 0), 5);
        var (options, select) = Select(context, [circle]);
        select(options.First(option => option.Kind == FillStyleOptionKind.Solid));
        context.Publish();
        var history = editor.CreateDocumentHistorySnapshot();
        var panel = Assert.IsAssignableFrom<IFillPropertySectionViewModel>(context.Properties.Entity);

        panel.SelectedFillStyleOption = panel.FillStyleOptions.First(option => option.Kind == FillStyleOptionKind.Solid);

        Assert.True(editor.DocumentHistoryEquals(history));
    }

    private static CadEntity[] Add(CadEditor editor, string kind)
    {
        var document = editor.Document;
        CadPointD[] points = [new(0, 0), new(40, 0), new(40, 30), new(0, 30)];
        switch (kind)
        {
            case "Circle": return [document.AddCircle(new(20, 15), 10)];
            case "Ellipse": return [document.AddEllipse(new(20, 15), 20, 10)];
            case "Rectangle": return [document.AddRectangle(CadRectD.FromLTRB(0, 0, 40, 30))];
            case "Polygon": return [document.AddPolyline(points, true)];
            case "Spline": return [document.AddSpline(points, closed: true)];
            case "Region":
                var outer = editor.AddCircle(default, 10);
                var hole = editor.AddCircle(default, 3);
                var difference = new BooleanRegionsCommand([outer, hole], CadBooleanOperation.Difference, outer);
                editor.Execute(difference);
                return [Assert.IsType<CadRegion>(document.GetEntity(difference.ResultEntityId!.Value))];
            case "MultiSelection":
                return [document.AddCircle(new(0, 0), 5), document.AddRectangle(CadRectD.FromLTRB(10, 0, 20, 10))];
            default: throw new ArgumentOutOfRangeException(nameof(kind));
        }
    }

    private static (IReadOnlyList<FillStyleOption> Options, Action<FillStyleOption> Select) Select(
        CadToolboxTestContext context, CadEntity[] entities)
    {
        context.Document.SelectEntities(entities.Select(entity => entity.Id).ToArray());
        context.Properties.Attach(context.Document);
        if (context.Properties.Entity is MultiEntityPropertyViewModel multi)
        {
            Assert.True(multi.SupportsFill);
            return (multi.FillStyleOptions, option => multi.SelectedFillStyleOption = option);
        }

        var panel = Assert.IsAssignableFrom<IFillPropertySectionViewModel>(context.Properties.Entity);
        Assert.True(panel.FillControlsEnabled);
        return (panel.FillStyleOptions, option => panel.SelectedFillStyleOption = option);
    }

    private static List<long> StyleIds(CadEditor editor) =>
        editor.Document.Styles.Keys.Select(id => id.Value).Order().ToList();

    private static List<long> PatternIds(CadEditor editor) =>
        editor.Document.HatchPatterns.Keys.Select(id => id.Value).Order().ToList();
}
