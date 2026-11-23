using Direct2dCad.ChangeTracking;
using Direct2dCad.Commands;
using Direct2dCad.Db;
using Direct2dCad.Db.Cad;
using Direct2dCad.Db.Data.Entities;
using Direct2dCad.Db.Data.Styles;
using Direct2dCad.Db.Geometry;

namespace Direct2dCad.Commands.Tests;

/// <summary>Graphic/fill style and colour-source assignment across every entity type that supports them.</summary>
public sealed class StyleAssignmentCommandTests
{
    public static TheoryData<string> GraphicStyleKinds => new()
    {
        "Line", "Circle", "Ellipse", "EllipseArc", "Rectangle", "Arc", "Polyline", "Spline", "CompositePath", "Region",
        "Text", "ShapeText", "BlockReference"
    };

    public static TheoryData<string> FillKinds => new()
    {
        "Circle", "Ellipse", "Rectangle", "Polyline", "Spline", "CompositePath", "Region"
    };

    [Theory]
    [MemberData(nameof(GraphicStyleKinds))]
    public void SetEntityGraphicStyle_AppliesAndUndoesForEveryStyledEntityType(string kind)
    {
        var document = CadDocument.Create("Graphic");
        var entity = Create(document, kind);
        var style = document.CreateGraphicStyle("Red", CadColor.Red, new CadLineWeight(0.5), LineTypeId.Continuous);
        var command = new SetEntityGraphicStyleCommand([entity.Id], style);

        var executed = command.Execute(document);

        Assert.Equal(style, GraphicStyleId(entity));
        Assert.Equal(CadEntityChangeKind.Appearance, Assert.Single(executed.EntityChanges).Kind);
        command.Undo(document);
        Assert.Null(GraphicStyleId(entity));
    }

    [Theory]
    [MemberData(nameof(FillKinds))]
    public void SetEntityFillStyle_AppliesAndUndoesForEveryFillableEntityType(string kind)
    {
        var document = CadDocument.Create("Fill");
        var entity = Create(document, kind);
        var fill = document.CreateSolidFillStyle("Blue", CadColor.Blue);
        var command = new SetEntityFillStyleCommand([entity.Id], fill);

        var executed = command.Execute(document);

        Assert.Equal(fill, FillStyleId(entity));
        Assert.Equal(CadEntityChangeKind.Appearance | CadEntityChangeKind.Fill, Assert.Single(executed.EntityChanges).Kind);
        var undone = command.Undo(document);
        Assert.Null(FillStyleId(entity));
        Assert.Equal(CadEntityChangeKind.Appearance | CadEntityChangeKind.Fill, Assert.Single(undone.EntityChanges).Kind);

        new SetEntityFillStyleCommand([entity.Id], fill).Execute(document);
        new SetEntityFillStyleCommand([entity.Id], null).Execute(document);
        Assert.Null(FillStyleId(entity));
    }

    [Fact]
    public void SetEntityFillStyle_ValidatesTheStyleAndEveryEntityBeforeChangingAny()
    {
        var document = CadDocument.Create("Fill errors");
        var circle = document.AddCircle(CadPointD.Origin, 2);
        var line = document.AddLine(CadPointD.Origin, new CadPointD(5, 0));
        var fill = document.CreateSolidFillStyle("Blue", CadColor.Blue);
        var graphic = document.CreateGraphicStyle("Red", CadColor.Red, new CadLineWeight(0.5), LineTypeId.Continuous);

        Assert.Throws<NotSupportedException>(() => new SetEntityFillStyleCommand([circle.Id, line.Id], fill).Execute(document));
        Assert.Throws<InvalidOperationException>(() => new SetEntityFillStyleCommand([circle.Id], graphic).Execute(document));
        Assert.Throws<InvalidOperationException>(() => new SetEntityFillStyleCommand([circle.Id], new StyleId(9999)).Execute(document));
        circle.SetLocked(true);
        Assert.Throws<InvalidOperationException>(() => new SetEntityFillStyleCommand([circle.Id], fill).Execute(document));

        Assert.Null(circle.FillStyleId);
    }

    [Fact]
    public void SetEntityGraphicStyle_RejectsMissingAndNonGraphicStyles()
    {
        var document = CadDocument.Create("Graphic errors");
        var line = document.AddLine(CadPointD.Origin, new CadPointD(5, 0));
        var fill = document.CreateSolidFillStyle("Blue", CadColor.Blue);

        Assert.Throws<InvalidOperationException>(() => new SetEntityGraphicStyleCommand([line.Id], fill).Execute(document));
        Assert.Throws<InvalidOperationException>(() => new SetEntityGraphicStyleCommand([line.Id], new StyleId(9999)).Execute(document));

        Assert.Null(line.GraphicStyleId);
    }

    [Fact]
    public void SetEntityGraphicStyle_RejectsAnUnstyledEntityBeforeChangingAny()
    {
        var document = CadDocument.Create("Graphic partial");
        var line = document.AddLine(CadPointD.Origin, new CadPointD(5, 0));
        var image = document.AddImage(CadRectD.FromLTRB(0, 0, 4, 4), 1, 1, 4, [1, 2, 3, 4]);
        var style = document.CreateGraphicStyle("Red", CadColor.Red, new CadLineWeight(0.5), LineTypeId.Continuous);

        Assert.Throws<NotSupportedException>(() => new SetEntityGraphicStyleCommand([line.Id, image.Id], style).Execute(document));

        Assert.Null(line.GraphicStyleId);
    }

    [Theory]
    [MemberData(nameof(GraphicStyleKinds))]
    public void SetEntityColorSource_ExplicitCreatesAStyleFromTheLayerColourAndUndoRemovesIt(string kind)
    {
        var document = CadDocument.Create("Colour source");
        var layer = document.CreateLayer("Green", CadColor.Green, CadLineWeight.Default);
        var entity = Create(document, kind);
        document.ChangeEntityLayer(entity.Id, layer);
        var stylesBefore = document.Styles.Keys.ToArray();
        var command = new SetEntityColorSourceCommand([entity.Id], CadColorSource.Explicit);

        var executed = command.Execute(document);

        Assert.Equal(CadColorSource.Explicit, entity.ColorSource);
        var created = Assert.IsType<CadGraphicStyle>(document.Styles[Assert.IsType<StyleId>(GraphicStyleId(entity))]);
        Assert.Equal(CadColor.Green, created.StrokeColor);
        Assert.Equal(CadLineWeight.ByLayer, created.LineWeight);
        Assert.Equal(CadDocumentTableChangeKind.Styles, executed.TableChanges);

        var undone = command.Undo(document);
        Assert.Equal(CadColorSource.ByLayer, entity.ColorSource);
        Assert.Null(GraphicStyleId(entity));
        Assert.Equal(stylesBefore, document.Styles.Keys);
        Assert.Equal(CadDocumentTableChangeKind.Styles, undone.TableChanges);
    }

    [Fact]
    public void SetEntityColorSource_UsesTheLayerDefaultStyleColourAndKeepsAnExistingEntityStyle()
    {
        var document = CadDocument.Create("Layer style");
        var layerStyle = document.CreateGraphicStyle("Layer blue", CadColor.Blue, new CadLineWeight(0.5), LineTypeId.Continuous);
        var layer = document.CreateLayer("Styled", CadColor.Green, CadLineWeight.Default, layerStyle);
        var plain = document.AddLine(CadPointD.Origin, new CadPointD(5, 0), layer);
        var own = document.CreateGraphicStyle("Own", CadColor.Red, new CadLineWeight(0.5), LineTypeId.Continuous);
        var styled = document.AddLine(CadPointD.Origin, new CadPointD(0, 5), layer, own);

        var executed = new SetEntityColorSourceCommand([plain.Id], CadColorSource.Explicit).Execute(document);
        Assert.Equal(CadColor.Blue, ((CadGraphicStyle)document.Styles[plain.GraphicStyleId!.Value]).StrokeColor);
        Assert.Equal(CadDocumentTableChangeKind.Styles, executed.TableChanges);

        var stylesBefore = document.Styles.Count;
        var keep = new SetEntityColorSourceCommand([styled.Id], CadColorSource.Explicit).Execute(document);
        Assert.Equal(own, styled.GraphicStyleId);
        Assert.Equal(stylesBefore, document.Styles.Count);
        Assert.Equal(CadDocumentTableChangeKind.None, keep.TableChanges);
        Assert.Equal(CadEntityChangeKind.Appearance, Assert.Single(keep.EntityChanges).Kind);
    }

    [Fact]
    public void SetEntityColorSource_UndoKeepsACreatedStyleThatIsStillInUse()
    {
        var document = CadDocument.Create("Shared");
        var line = document.AddLine(CadPointD.Origin, new CadPointD(5, 0));
        var other = document.AddLine(CadPointD.Origin, new CadPointD(0, 5));
        var command = new SetEntityColorSourceCommand([line.Id], CadColorSource.Explicit);
        command.Execute(document);
        var created = line.GraphicStyleId!.Value;
        new SetEntityGraphicStyleCommand([other.Id], created).Execute(document);

        command.Undo(document);

        Assert.True(document.Styles.ContainsKey(created));
        Assert.Equal(created, other.GraphicStyleId);
        Assert.Null(line.GraphicStyleId);
    }

    [Fact]
    public void SetEntityColorSource_ByLayerDoesNotCreateStylesAndRejectsUnstyledEntitiesAndUndefinedValues()
    {
        var document = CadDocument.Create("By layer");
        var line = document.AddLine(CadPointD.Origin, new CadPointD(5, 0));
        line.SetColorSource(CadColorSource.Explicit);
        var image = document.AddImage(CadRectD.FromLTRB(0, 0, 4, 4), 1, 1, 4, [1, 2, 3, 4]);
        var styles = document.Styles.Count;

        var command = new SetEntityColorSourceCommand([line.Id], CadColorSource.ByLayer);
        command.Execute(document);
        Assert.Equal(CadColorSource.ByLayer, line.ColorSource);
        Assert.Equal(styles, document.Styles.Count);
        command.Undo(document);
        Assert.Equal(CadColorSource.Explicit, line.ColorSource);

        Assert.Throws<NotSupportedException>(() =>
            new SetEntityColorSourceCommand([line.Id, image.Id], CadColorSource.ByLayer).Execute(document));
        Assert.Equal(CadColorSource.Explicit, line.ColorSource);
        Assert.Throws<ArgumentOutOfRangeException>(() => new SetEntityColorSourceCommand([line.Id], (CadColorSource)99));
        Assert.Throws<ArgumentException>(() => new SetEntityColorSourceCommand([], CadColorSource.ByLayer));
        line.SetLocked(true);
        Assert.Throws<InvalidOperationException>(() => new SetEntityColorSourceCommand([line.Id], CadColorSource.ByLayer).Execute(document));
    }

    [Theory]
    [MemberData(nameof(GraphicStyleKinds))]
    public void SetEntityColor_AssignsAnExplicitColourStyleAndUndoRemovesIt(string kind)
    {
        var document = CadDocument.Create("Colour");
        var entity = Create(document, kind);
        var stylesBefore = document.Styles.Keys.ToArray();
        var command = new SetEntityColorCommand([entity.Id], CadColor.Red);

        var executed = command.Execute(document);

        var style = Assert.IsType<CadGraphicStyle>(document.Styles[Assert.IsType<StyleId>(GraphicStyleId(entity))]);
        Assert.Equal(CadColor.Red, style.StrokeColor);
        Assert.Equal(CadColorSource.Explicit, entity.ColorSource);
        Assert.Equal(CadDocumentTableChangeKind.Styles, executed.TableChanges);

        command.Undo(document);
        Assert.Null(GraphicStyleId(entity));
        Assert.Equal(CadColorSource.ByLayer, entity.ColorSource);
        Assert.Equal(stylesBefore, document.Styles.Keys);
    }

    [Fact]
    public void SetEntityColor_KeepsEachEntitysLineTypeAndWeightInSeparateStyles()
    {
        var document = CadDocument.Create("Colour per line type");
        var dashed = document.CreateLineType("Dashed", [2, -1]);
        var thick = document.CreateGraphicStyle("Thick dashed", CadColor.Blue, new CadLineWeight(0.7), dashed);
        var a = document.AddLine(CadPointD.Origin, new CadPointD(5, 0));
        var b = document.AddLine(CadPointD.Origin, new CadPointD(0, 5), graphicStyleId: thick);
        var c = document.AddLine(CadPointD.Origin, new CadPointD(5, 5));

        new SetEntityColorCommand([a.Id, b.Id, c.Id], CadColor.Red).Execute(document);

        var plain = (CadGraphicStyle)document.Styles[a.GraphicStyleId!.Value];
        var keepDashed = (CadGraphicStyle)document.Styles[b.GraphicStyleId!.Value];
        Assert.Equal(a.GraphicStyleId, c.GraphicStyleId);
        Assert.NotEqual(a.GraphicStyleId, b.GraphicStyleId);
        Assert.Equal(LineTypeId.Continuous, plain.LineTypeId);
        Assert.Equal(CadLineWeight.ByLayer, plain.LineWeight);
        Assert.Equal("Color 255,0,0,255", plain.Name);
        Assert.Equal(dashed, keepDashed.LineTypeId);
        Assert.Equal(new CadLineWeight(0.7), keepDashed.LineWeight);
        Assert.Equal("Color 255,0,0,255 Dashed 0.7", keepDashed.Name);
        Assert.Equal(CadColor.Red, keepDashed.StrokeColor);
    }

    [Fact]
    public void SetEntityColor_UsesTheLayerDefaultStyleLineTypeAndRedoReusesTheStyles()
    {
        var document = CadDocument.Create("Colour redo");
        var dashed = document.CreateLineType("Dashed", [2, -1]);
        var layerStyle = document.CreateGraphicStyle("Layer dashed", CadColor.Blue, CadLineWeight.ByLayer, dashed);
        var layer = document.CreateLayer("Dashed layer", CadColor.Green, CadLineWeight.Default, layerStyle);
        var line = document.AddLine(CadPointD.Origin, new CadPointD(5, 0), layer);
        var command = new SetEntityColorCommand([line.Id], CadColor.Red);

        command.Execute(document);
        var styleId = line.GraphicStyleId!.Value;
        var style = (CadGraphicStyle)document.Styles[styleId];
        Assert.Equal(dashed, style.LineTypeId);
        Assert.Equal("Color 255,0,0,255 Dashed ByLayer", style.Name);

        command.Undo(document);
        Assert.False(document.Styles.ContainsKey(styleId));
        command.Execute(document);
        Assert.Equal(styleId, line.GraphicStyleId);
        Assert.Same(style, document.Styles[styleId]);
    }

    [Fact]
    public void SetEntityColor_RejectsUnstyledAndLockedEntitiesWithoutCreatingStyles()
    {
        var document = CadDocument.Create("Colour errors");
        var line = document.AddLine(CadPointD.Origin, new CadPointD(5, 0));
        var image = document.AddImage(CadRectD.FromLTRB(0, 0, 4, 4), 1, 1, 4, [1, 2, 3, 4]);
        var styles = document.Styles.Count;

        Assert.Throws<NotSupportedException>(() => new SetEntityColorCommand([line.Id, image.Id], CadColor.Red).Execute(document));
        line.SetLocked(true);
        Assert.Throws<InvalidOperationException>(() => new SetEntityColorCommand([line.Id], CadColor.Red).Execute(document));

        Assert.Equal(styles, document.Styles.Count);
        Assert.Null(line.GraphicStyleId);
        Assert.Throws<ArgumentException>(() => new SetEntityColorCommand([], CadColor.Red));
    }

    private static CadEntity Create(CadDocument document, string kind) => kind switch
    {
        "Line" => document.AddLine(new CadPointD(1, 2), new CadPointD(9, 5)),
        "Circle" => document.AddCircle(new CadPointD(5, 4), 2),
        "Ellipse" => document.AddEllipse(new CadPointD(5, 4), 4, 1.5),
        "EllipseArc" => document.AddEllipseArc(new CadPointD(5, 4), 4, 1.5, 0.2, 2.1),
        "Arc" => document.AddArc(new CadPointD(5, 4), 3, 0.3, 1.9),
        "Rectangle" => document.AddRectangle(CadRectD.FromLTRB(1, 2, 9, 5)),
        "Polyline" => document.AddPolyline([new(1, 2), new(6, 3), new(4, 8)], true),
        "Spline" => document.AddSpline([new(1, 2), new(6, 3), new(4, 8)], true),
        "CompositePath" => document.AddCompositePath(
            new CadPointD(1, 2),
            [new CadCompositeLineSegment(new CadPointD(8, 2)), new CadCompositeLineSegment(new CadPointD(8, 6))],
            closed: true),
        "Region" => AddRegion(document),
        "Text" => document.AddText("Text", new CadPointD(2, 3), 2),
        "ShapeText" => document.AddShapeText("Shape", new CadPointD(2, 3), 2),
        "BlockReference" => AddBlockReference(document),
        _ => throw new ArgumentOutOfRangeException(nameof(kind))
    };

    private static CadEntity AddRegion(CadDocument document)
    {
        var outer = document.AddCircle(new CadPointD(5, 4), 3);
        var inner = document.AddCircle(new CadPointD(5, 4), 1);
        var region = document.AddRegion(CadRegionBoolean.Compute([outer, inner], CadBooleanOperation.Difference));
        document.RemoveEntity(outer.Id);
        document.RemoveEntity(inner.Id);
        return region;
    }

    private static CadEntity AddBlockReference(CadDocument document)
    {
        var blockId = document.CreateBlockDefinition("Symbol", CadPointD.Origin);
        var child = document.AddLine(CadPointD.Origin, new CadPointD(4, 1));
        document.MoveEntityToBlock(child.Id, blockId);
        return document.AddBlockReference(blockId, new CadPointD(2, 3));
    }

    private static StyleId? GraphicStyleId(CadEntity entity) =>
        (StyleId?)entity.GetType().GetProperty("GraphicStyleId")!.GetValue(entity);

    private static StyleId? FillStyleId(CadEntity entity) =>
        (StyleId?)entity.GetType().GetProperty("FillStyleId")!.GetValue(entity);
}
