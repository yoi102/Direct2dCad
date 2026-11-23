using Direct2dCad.ChangeTracking;
using Direct2dCad.Db;
using Direct2dCad.Db.Cad;
using Direct2dCad.Db.Data.Entities;
using Direct2dCad.Db.Data.Styles;
using Direct2dCad.Db.Geometry;

namespace Direct2dCad.Commands.Tests;

public sealed class StyleColorAndTextUndoTests
{
    [Fact]
    public void UndoOfCreateGraphicStyleRemovesItWhenOnlyAnUndoneLineUsesIt()
    {
        var document = CadDocument.Create("Graphic");
        var create = new CreateGraphicStyleCommand("Pipe", CadColor.Red, CadLineWeight.Default, LineTypeId.Continuous);
        create.Execute(document);
        var styleId = create.CreatedStyleId!.Value;
        var add = new AddLineCommand(CadPointD.Origin, new CadPointD(10, 0), graphicStyleId: styleId);
        add.Execute(document);
        var line = (CadLine)document.GetEntity(add.CreatedEntityId!.Value);

        AssertUndoRemovesAndRedoRestores(document, create, add, styleId, line);
        Assert.Equal(styleId, line.GraphicStyleId);
    }

    [Fact]
    public void UndoOfCreateTextStyleRemovesItWhenOnlyAnUndoneTextUsesIt()
    {
        var document = CadDocument.Create("Text");
        var create = new CreateTextStyleCommand("Notes", "Arial", 2.5);
        create.Execute(document);
        var styleId = create.CreatedStyleId!.Value;
        var add = new AddTextCommand("Note", CadPointD.Origin, 2.5, textStyleId: styleId);
        add.Execute(document);
        var text = (CadText)document.GetEntity(add.CreatedEntityId!.Value);

        AssertUndoRemovesAndRedoRestores(document, create, add, styleId, text);
        Assert.Equal(styleId, text.TextStyleId);
    }

    [Fact]
    public void UndoOfCreateFillStyleRemovesItWhenOnlyAnUndoneCircleUsesIt()
    {
        var document = CadDocument.Create("Fill");
        var create = CreateFillStyleCommand.Solid("Blue fill", CadColor.Blue);
        create.Execute(document);
        var styleId = create.CreatedStyleId!.Value;
        var add = new AddCircleCommand(CadPointD.Origin, 5, fillStyleId: styleId);
        add.Execute(document);
        var circle = (CadCircle)document.GetEntity(add.CreatedEntityId!.Value);

        AssertUndoRemovesAndRedoRestores(document, create, add, styleId, circle);
        Assert.Equal(styleId, circle.FillStyleId);
    }

    [Fact]
    public void UndoOfCreateStyleKeepsItWhileALiveEntityUsesIt()
    {
        var document = CadDocument.Create("Live");
        var create = new CreateGraphicStyleCommand("Pipe", CadColor.Red, CadLineWeight.Default, LineTypeId.Continuous);
        create.Execute(document);
        document.AddLine(CadPointD.Origin, new CadPointD(1, 0), graphicStyleId: create.CreatedStyleId);

        create.Undo(document);

        Assert.True(document.Styles.ContainsKey(create.CreatedStyleId!.Value));
    }

    [Fact]
    public void SetEntityColorKeepsLineTypeAndWeight()
    {
        var document = CadDocument.Create("Color");
        var dashed = document.CreateLineType("Dashed", [5, -2]);
        var hidden = document.CreateLineType("Hidden", [2, -1]);
        var dashedStyle = document.CreateGraphicStyle("Dash", CadColor.Green, new CadLineWeight(0.5), dashed);
        var hiddenLayerStyle = document.CreateGraphicStyle("Hidden", CadColor.Blue, new CadLineWeight(0.35), hidden);
        var hiddenLayer = document.CreateLayer("Hidden", CadColor.Blue, CadLineWeight.Default, hiddenLayerStyle);
        var dashedLine = document.AddLine(CadPointD.Origin, new CadPointD(10, 0), graphicStyleId: dashedStyle);
        var layerLine = document.AddLine(CadPointD.Origin, new CadPointD(0, 10), hiddenLayer);
        var command = new SetEntityColorCommand([dashedLine.Id, layerLine.Id], CadColor.Red);

        command.Execute(document);

        var dashedResult = document.GetStyle<CadGraphicStyle>(dashedLine.GraphicStyleId!.Value);
        Assert.Equal(CadColor.Red, dashedResult.StrokeColor);
        Assert.Equal(dashed, dashedResult.LineTypeId);
        Assert.Equal(new CadLineWeight(0.5), dashedResult.LineWeight);
        // No own style: the layer's default style supplied the line type and weight.
        var layerResult = document.GetStyle<CadGraphicStyle>(layerLine.GraphicStyleId!.Value);
        Assert.Equal(CadColor.Red, layerResult.StrokeColor);
        Assert.Equal(hidden, layerResult.LineTypeId);
        Assert.Equal(new CadLineWeight(0.35), layerResult.LineWeight);

        var created = new[] { dashedResult.Id, layerResult.Id };
        command.Undo(document);
        Assert.Equal(dashedStyle, dashedLine.GraphicStyleId);
        Assert.Null(layerLine.GraphicStyleId);
        Assert.All(created, id => Assert.False(document.Styles.ContainsKey(id)));

        command.Execute(document);
        Assert.Equal(dashedResult.Id, dashedLine.GraphicStyleId);
        Assert.Equal(layerResult.Id, layerLine.GraphicStyleId);
    }

    [Fact]
    public void SetEntityColorMakesTheColourVisibleOnAByLayerEntity()
    {
        var document = CadDocument.Create("ByLayer");
        var line = document.AddLine(CadPointD.Origin, new CadPointD(10, 0));
        Assert.Equal(CadColorSource.ByLayer, line.ColorSource);
        var command = new SetEntityColorCommand([line.Id], CadColor.Red);

        command.Execute(document);
        Assert.Equal(CadColorSource.Explicit, line.ColorSource);
        Assert.Equal(CadColor.Red, document.GetStyle<CadGraphicStyle>(line.GraphicStyleId!.Value).StrokeColor);

        command.Undo(document);
        Assert.Equal(CadColorSource.ByLayer, line.ColorSource);
        Assert.Null(line.GraphicStyleId);
    }

    [Theory]
    [InlineData(0, 0)]
    [InlineData(double.NaN, 0)]
    [InlineData(-1, 0)]
    [InlineData(2, double.NaN)]
    [InlineData(2, double.PositiveInfinity)]
    public void InvalidTextGeometryDoesNotMoveTheText(double height, double rotation)
    {
        var document = CadDocument.Create("Text geometry");
        var text = document.AddText("A", new CadPointD(1, 2), 2.5, rotationRadians: 0.25);
        var command = new SetTextGeometryCommand(text.Id, new CadPointD(50, 60), height, rotation);

        Assert.Throws<ArgumentOutOfRangeException>(() => command.Execute(document));

        Assert.Equal(new CadPointD(1, 2), text.Position);
        Assert.Equal(2.5, text.Height);
        Assert.Equal(0.25, text.RotationRadians);
        Assert.Equal(CadDocumentChangeSet.Empty, command.Undo(document));
    }

    [Fact]
    public void UndoOfSetTextGeometryRestoresMeasuredBounds()
    {
        var document = CadDocument.Create("Measured");
        var text = document.AddText("Measured", new CadPointD(1, 2), 2.5);
        var measured = CadRectD.FromXYWH(0, -0.5, 12.25, 3.1);
        Assert.True(text.SetLocalBounds(measured));
        var command = new SetTextGeometryCommand(text.Id, new CadPointD(5, 5), 5, 0.5);

        command.Execute(document);
        Assert.True(text.RequiresBoundsMeasurement);

        command.Undo(document);
        Assert.False(text.RequiresBoundsMeasurement);
        Assert.Equal(measured, text.LocalBounds);
        Assert.Equal(new CadPointD(1, 2), text.Position);
        Assert.Equal(2.5, text.Height);
        Assert.Equal(0, text.RotationRadians);
    }

    private static void AssertUndoRemovesAndRedoRestores(
        CadDocument document,
        ICadCommand create,
        ICadCommand add,
        StyleId styleId,
        CadEntity entity)
    {
        var style = document.Styles[styleId];

        add.Undo(document);
        create.Undo(document);

        Assert.True(entity.IsErased);
        Assert.False(document.Styles.ContainsKey(styleId));

        create.Execute(document);
        add.Execute(document);

        Assert.Same(style, document.Styles[styleId]);
        Assert.False(entity.IsErased);
        Assert.Same(entity, document.GetEntity(entity.Id));
    }
}
