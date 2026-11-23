using Direct2dCad.Db.Cad;
using Direct2dCad.Db.Data.Entities;
using Direct2dCad.Db.Data.Text;
using Direct2dCad.Db.Geometry;

namespace Direct2dCad.Commands.Tests;

public sealed class TextCommandTests
{
    [Fact]
    public void SetTextContent_UndoRestoresTheOldText()
    {
        var document = CadDocument.Create("Text");
        var text = document.AddText("Before", CadPointD.Origin, 2.5);
        var command = new SetTextContentCommand(text.Id, "After");

        command.Execute(document);
        Assert.Equal("After", text.Text);
        command.Undo(document);
        Assert.Equal("Before", text.Text);
        command.Execute(document);
        Assert.Equal("After", text.Text);
    }

    [Fact]
    public void SetTextStyle_UndoRestoresTheOldStyleAndRejectsOtherStyleKinds()
    {
        var document = CadDocument.Create("Text");
        var notes = document.CreateTextStyle("Notes", "Arial", 2.5);
        var titles = document.CreateTextStyle("Titles", "Arial", 5, isBold: true);
        var text = document.AddText("A", CadPointD.Origin, 2.5, textStyleId: notes);
        var command = new SetTextStyleCommand(text.Id, titles);

        command.Execute(document);
        Assert.Equal(titles, text.TextStyleId);
        command.Undo(document);
        Assert.Equal(notes, text.TextStyleId);

        var graphic = document.CreateGraphicStyle("Red", CadColor.Red, CadLineWeight.Default, Direct2dCad.Db.LineTypeId.Continuous);
        Assert.Throws<InvalidOperationException>(() => new SetTextStyleCommand(text.Id, graphic).Execute(document));
        Assert.Equal(notes, text.TextStyleId);
    }

    [Fact]
    public void SetTextInvertedAndMarginFactor_UndoRestoresTextAndShapeText()
    {
        var document = CadDocument.Create("Inverted");
        var text = document.AddText("A", CadPointD.Origin, 2.5);
        var shape = document.AddShapeText("B", new CadPointD(10, 0), 2.5, invertedMarginFactor: 0.2);
        var invert = new SetTextInvertedCommand([text.Id, shape.Id], true);
        var margin = new SetTextInvertedMarginFactorCommand([text.Id, shape.Id], 0.5);

        invert.Execute(document);
        margin.Execute(document);
        Assert.True(text.IsInverted && shape.IsInverted);
        Assert.Equal((0.5, 0.5), (text.InvertedMarginFactor, shape.InvertedMarginFactor));

        margin.Undo(document);
        invert.Undo(document);
        Assert.False(text.IsInverted || shape.IsInverted);
        Assert.Equal((CadText.DefaultInvertedMarginFactor, 0.2), (text.InvertedMarginFactor, shape.InvertedMarginFactor));
    }

    [Fact]
    public void SetShapeTextContentFontAndGeometry_UndoRestoresEachValue()
    {
        var document = CadDocument.Create("Shape text");
        var shape = document.AddShapeText("Before", new CadPointD(1, 2), 2.5, 0.1, shapeFontId: CadShapeFontId.Unicode);
        var (position, height, rotation, width, spacing, oblique) = (shape.Position, shape.Height, shape.RotationRadians,
            shape.WidthFactor, shape.CharacterSpacingFactor, shape.ObliqueAngleRadians);
        var content = new SetShapeTextContentCommand(shape.Id, "After");
        var font = new SetShapeTextFontCommand(shape.Id, CadShapeFontId.Simplex);
        var geometry = new SetShapeTextGeometryCommand(shape.Id, new CadPointD(5, 6), 4, 0.5, 0.8, 1.2, 0.2);

        content.Execute(document);
        font.Execute(document);
        geometry.Execute(document);
        Assert.Equal("After", shape.Text);
        Assert.Equal(CadShapeFontId.Simplex, shape.ShapeFontId);
        Assert.Equal((new CadPointD(5, 6), 4.0, 0.5, 0.8, 1.2, 0.2), (shape.Position, shape.Height, shape.RotationRadians,
            shape.WidthFactor, shape.CharacterSpacingFactor, shape.ObliqueAngleRadians));

        geometry.Undo(document);
        font.Undo(document);
        content.Undo(document);
        Assert.Equal("Before", shape.Text);
        Assert.Equal(CadShapeFontId.Unicode, shape.ShapeFontId);
        Assert.Equal((position, height, rotation, width, spacing, oblique), (shape.Position, shape.Height, shape.RotationRadians,
            shape.WidthFactor, shape.CharacterSpacingFactor, shape.ObliqueAngleRadians));

        font.Execute(document);
        Assert.Equal(CadShapeFontId.Simplex, shape.ShapeFontId);
    }

    [Fact]
    public void SetShapeTextFont_RejectsOrdinaryTextWithoutChangingTheBatch()
    {
        var document = CadDocument.Create("Shape font");
        var shape = document.AddShapeText("A", CadPointD.Origin, 2.5, shapeFontId: CadShapeFontId.Unicode);
        var text = document.AddText("B", CadPointD.Origin, 2.5);

        Assert.Throws<InvalidOperationException>(() =>
            new SetShapeTextFontCommand([shape.Id, text.Id], CadShapeFontId.Simplex).Execute(document));
        Assert.Equal(CadShapeFontId.Unicode, shape.ShapeFontId);
    }
}
