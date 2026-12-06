using Direct2dCad.Db.Cad;
using Direct2dCad.Db.Data.Entities;
using Direct2dCad.Db.Data.Styles.FillStyles;
using Direct2dCad.Db.Geometry;
using Direct2dCad.ViewModels.Enums;
using Direct2dCad.ViewModels.Toolboxes.EntityProperty;

namespace Direct2dCad.ViewModels.Tests;

/// <summary>
/// Choosing the fill the next shape is drawn with created the fill style and hatch pattern straight in the document,
/// outside the history: every colour tried stayed in the saved file and the document changed without an undo step.
/// The drawing default now only describes the fill; drawing finds or creates it in the new entity's undo step.
/// </summary>
public sealed class DrawingFillDefaultTests
{
    private static readonly CadColor Translucent = CadColor.FromArgb(128, 10, 200, 30);

    public static TheoryData<CadCanvasToolMode> FillModes =>
    [
        CadCanvasToolMode.CircleCenterRadius, CadCanvasToolMode.EllipseCenter, CadCanvasToolMode.Rectangle,
        CadCanvasToolMode.Polygon, CadCanvasToolMode.Polyline, CadCanvasToolMode.Spline
    ];

    [Theory]
    [MemberData(nameof(FillModes))]
    public void TryingFillsAndColoursInThePanelLeavesTheDocumentAlone(CadCanvasToolMode mode)
    {
        using var context = new CadToolboxTestContext();
        var editor = context.Document.CadEditor;
        var document = editor.Document;
        var styles = document.Styles.Keys.ToHashSet();
        var patterns = document.HatchPatterns.Keys.ToHashSet();
        var history = editor.CreateDocumentHistorySnapshot();
        var changes = 0;
        editor.DocumentChanged += (_, _) => changes++;
        var panel = OpenPanel(context, mode);

        foreach (var name in new[] { "Solid Fill", "ANSI31", "Grid", "Brick" })
        {
            panel.SelectedFillStyleOption = panel.FillStyleOptions.Single(option => option.StyleName == name);
            foreach (var color in new[] { CadColor.Red, CadColor.Blue, Translucent })
                panel.FillColor = color;
            context.Publish();
            panel = Panel(context);
        }

        Assert.True(styles.SetEquals(document.Styles.Keys));
        Assert.True(patterns.SetEquals(document.HatchPatterns.Keys));
        Assert.True(editor.DocumentHistoryEquals(history));
        Assert.Equal(0, changes);
        // The panel still shows the chosen default after refreshing.
        Assert.Equal("Brick", panel.SelectedFillStyleOption!.StyleName);
        Assert.Equal(Translucent, panel.FillColor);
    }

    [Theory]
    [MemberData(nameof(FillModes))]
    public void UndoRemovesTheFillStyleAndPatternWithTheDrawnEntityAndRedoRestoresThem(CadCanvasToolMode mode)
    {
        using var context = new CadToolboxTestContext();
        var editor = context.Document.CadEditor;
        var document = editor.Document;
        var panel = OpenPanel(context, mode);
        panel.SelectedFillStyleOption = panel.FillStyleOptions.Single(option => option.StyleName == "Grid");
        panel.FillColor = CadColor.Red;
        context.Publish();
        var styles = document.Styles.Keys.ToHashSet();
        var patterns = document.HatchPatterns.Keys.ToHashSet();
        var history = editor.CreateDocumentHistorySnapshot();

        var entity = Draw(context, mode);

        var styleId = Assert.NotNull(entity.GetFillStyleId());
        var style = Assert.IsType<CadHatchFillStyle>(document.Styles[styleId]);
        Assert.Equal(CadColor.Red, style.ForegroundColor);
        Assert.Equal("Grid", document.HatchPatterns[style.PatternId].Name);
        Assert.DoesNotContain(styleId, styles);
        Assert.DoesNotContain(style.PatternId, patterns);

        editor.Undo();
        context.Publish();
        Assert.True(entity.IsErased);
        Assert.True(styles.SetEquals(document.Styles.Keys));
        Assert.True(patterns.SetEquals(document.HatchPatterns.Keys));
        Assert.True(editor.DocumentHistoryEquals(history));

        editor.Redo();
        context.Publish();
        Assert.False(entity.IsErased);
        Assert.Equal(styleId, entity.GetFillStyleId());
        Assert.Same(style, document.Styles[styleId]);
        Assert.True(document.HatchPatterns.ContainsKey(style.PatternId));
        panel = Panel(context);
        Assert.Equal("Grid", panel.SelectedFillStyleOption!.StyleName);
        Assert.Equal(CadColor.Red, panel.FillColor);
    }

    [Theory]
    [InlineData(CadCanvasToolMode.CircleCenterRadius)]
    [InlineData(CadCanvasToolMode.Rectangle)]
    public void DrawingTwiceWithTheSameFillDefaultSharesOneStyle(CadCanvasToolMode mode)
    {
        using var context = new CadToolboxTestContext();
        var editor = context.Document.CadEditor;
        var document = editor.Document;
        var panel = OpenPanel(context, mode);
        panel.SelectedFillStyleOption = panel.FillStyleOptions.Single(option => option.Kind == FillStyleOptionKind.Solid);
        panel.FillColor = Translucent;
        context.Publish();
        var styleCount = document.Styles.Count;

        var first = Draw(context, mode);
        var second = Draw(context, mode, offsetX: 100);

        var styleId = Assert.NotNull(first.GetFillStyleId());
        Assert.Equal(styleId, second.GetFillStyleId());
        Assert.Equal(Translucent, Assert.IsType<CadGradientFillStyle>(document.Styles[styleId]).Stops[0].Color);
        Assert.Equal(styleCount + 1, document.Styles.Count);
    }

    private static IFillPropertySectionViewModel OpenPanel(CadToolboxTestContext context, CadCanvasToolMode mode)
    {
        var vm = context.Document;
        vm.SetViewportSize(800, 600);
        // Open polylines and splines are drawn without a fill.
        vm.DrawingDefaults.PolylineClosed = true;
        vm.DrawingDefaults.SplineClosed = true;
        vm.SetToolMode(mode);
        context.Properties.Attach(vm);
        return Panel(context);
    }

    private static IFillPropertySectionViewModel Panel(CadToolboxTestContext context) =>
        Assert.IsAssignableFrom<IFillPropertySectionViewModel>(context.Properties.Entity);

    private static CadEntity Draw(CadToolboxTestContext context, CadCanvasToolMode mode, double offsetX = 0)
    {
        var vm = context.Document;
        var editor = vm.CadEditor;
        var existing = editor.Document.Entities.Keys.ToHashSet();
        CadPointD[] points = mode switch
        {
            CadCanvasToolMode.CircleCenterRadius => [new(0, 0), new(20, 0)],
            CadCanvasToolMode.Rectangle => [new(0, 0), new(40, 30)],
            _ => [new(0, 0), new(20, 0), new(0, 20)]
        };
        foreach (var point in points)
        {
            var screen = editor.Viewport.WorldToScreen(new CadPointD(point.X + offsetX, point.Y));
            vm.PointerMove(screen);
            vm.PointerDown(screen, CadCanvasPointerButton.Left, false);
            vm.PointerUp(screen, CadCanvasPointerButton.Left);
        }
        if (mode is CadCanvasToolMode.Polyline or CadCanvasToolMode.Polygon or CadCanvasToolMode.Spline)
            Assert.True(vm.CompleteCurrentDrawing().Handled);
        return Assert.Single(editor.Document.Entities.Values, entity => !existing.Contains(entity.Id) && !entity.IsErased);
    }
}
