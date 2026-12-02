using Direct2dCad.Db;
using Direct2dCad.Db.Cad;
using Direct2dCad.Db.Data.Entities;
using Direct2dCad.Db.Data.Text;
using Direct2dCad.Db.Geometry;

namespace Direct2dCad.Commands.Tests;

/// <summary>Command defects found by the undo/redo invariant tests in Direct2dCad.Editor.Tests.</summary>
public sealed class UndoInvariantRegressionTests
{
    // A geometry setter assigned the centre before it rejected the radius, so a failed
    // command (which records no history) still moved the entity.
    [Theory]
    [InlineData("circle")]
    [InlineData("ellipse")]
    [InlineData("arc")]
    [InlineData("ellipse arc")]
    [InlineData("shape text")]
    public void RejectedGeometryLeavesTheEntityUnchanged(string kind)
    {
        var document = CadDocument.Create("Geometry");
        var moved = new CadPointD(50, 50);
        (CadEntity Entity, ICadCommand Command, Func<object> State) setup = kind switch
        {
            "circle" => Setup(document.AddCircle(CadPointD.Origin, 5),
                e => new SetCircleGeometryCommand(e.Id, moved, -1), e => (e.Center, e.Radius, e.Bounds)),
            "ellipse" => Setup(document.AddEllipse(CadPointD.Origin, 5, 3),
                e => new SetEllipseGeometryCommand(e.Id, moved, 4, -2), e => (e.Center, e.RadiusX, e.RadiusY, e.Bounds)),
            "arc" => Setup(document.AddArc(CadPointD.Origin, 5, 0, 1),
                e => new SetArcGeometryCommand(e.Id, moved, -3, 0, 1), e => (e.Center, e.Radius, e.StartPoint, e.Bounds)),
            "ellipse arc" => Setup(document.AddEllipseArc(CadPointD.Origin, 5, 3, 0, 1),
                e => new SetEllipseArcGeometryCommand(e.Id, moved, 4, -2, 0, 1), e => (e.Center, e.RadiusX, e.StartPoint, e.Bounds)),
            _ => Setup(document.AddShapeText("A", CadPointD.Origin, 2),
                e => new SetShapeTextGeometryCommand(e.Id, moved, -1, 0, e.WidthFactor, e.CharacterSpacingFactor, e.ObliqueAngleRadians),
                e => (e.Position, e.Height, e.Bounds)),
        };
        var before = setup.State();

        Assert.ThrowsAny<ArgumentException>(() => setup.Command.Execute(document));

        Assert.Equal(before, setup.State());
    }

    // An image in the selection was rejected only after the entities before it had been
    // restyled, leaving them changed with no history entry.
    [Fact]
    public void SetGraphicStyleWithAnUnsupportedEntityChangesNothing()
    {
        var document = CadDocument.Create("Style");
        var style = document.CreateGraphicStyle("Red", CadColor.Red, CadLineWeight.Default, LineTypeId.Continuous);
        var line = document.AddLine(CadPointD.Origin, new CadPointD(1, 0));
        var image = document.AddImage(CadRectD.FromLTRB(0, 0, 1, 1), 1, 1, 4, [1, 2, 3, 255]);

        Assert.Throws<NotSupportedException>(() =>
            new SetEntityGraphicStyleCommand([line.Id, image.Id], style).Execute(document));

        Assert.Null(line.GraphicStyleId);
    }

    // Undo restored "no weight, use layer weight off" (take the style's weight) as "use the
    // layer weight", so the entity drew with a different width after undo.
    [Fact]
    public void UndoLineWeightRestoresTheGraphicStyleWeight()
    {
        var document = CadDocument.Create("Weight");
        var style = document.CreateGraphicStyle("Thick", CadColor.Red, new CadLineWeight(0.7), LineTypeId.Continuous);
        var line = document.AddLine(CadPointD.Origin, new CadPointD(1, 0), graphicStyleId: style);
        var command = new SetEntityLineWeightCommand([line.Id], new CadLineWeight(0.25));

        command.Execute(document);
        command.Undo(document);

        Assert.Null(line.LineWeight);
        Assert.False(line.UseLayerLineWeight);
    }

    // Switching to an explicit colour creates a style for entities that have none. Redo made
    // a new style each time (new id), and undo kept it while erased copies still used it.
    [Fact]
    public void ColorSourceRedoReusesItsStyleAndUndoRemovesIt()
    {
        var document = CadDocument.Create("Colour");
        var line = document.AddLine(CadPointD.Origin, new CadPointD(1, 0));
        var stylesBefore = document.Styles.Keys.ToHashSet();
        var command = new SetEntityColorSourceCommand([line.Id], CadColorSource.Explicit);

        command.Execute(document);
        var created = Assert.Single(document.Styles.Keys, id => !stylesBefore.Contains(id));
        var duplicate = new DuplicateEntitiesCommand([line.Id], new CadVectorD(5, 0));
        duplicate.Execute(document);
        duplicate.Undo(document);
        command.Undo(document);

        Assert.Equal(stylesBefore, document.Styles.Keys.ToHashSet());

        command.Execute(document);
        duplicate.Execute(document);

        Assert.Equal(created, ((CadLine)document.GetEntity(line.Id)).GraphicStyleId);
        Assert.Single(document.Styles.Keys, id => !stylesBefore.Contains(id));
    }

    // Undo restored a dimension's definition but recomputed its association as valid, so a
    // dimension whose line had moved into a block lost its "broken" mark. Normal undo hid
    // this by refreshing afterwards; a rolled-back command batch does not refresh.
    [Fact]
    public void UndoMoveKeepsABrokenDimensionAssociation()
    {
        var document = CadDocument.Create("Dimension");
        var line = document.AddLine(CadPointD.Origin, new CadPointD(100, 0));
        var dimension = document.AddDimension(new CadDimensionDefinition(CadDimensionKind.Aligned,
        [
            new CadDimensionAnchor(line.Start, new CadGeometryReference(line.Id.Value, line.OwnerBlockId.Value, CadReferenceFeature.LineStart)),
            new CadDimensionAnchor(line.End, new CadGeometryReference(line.Id.Value, line.OwnerBlockId.Value, CadReferenceFeature.LineEnd)),
        ], new CadPointD(50, 10), new CadDimensionStyle()));
        document.MoveEntityToBlock(line.Id, document.CreateBlockDefinition("Holder", CadPointD.Origin));
        dimension.RefreshAssociation(document);
        Assert.Equal(CadAssociationState.Broken, dimension.AssociationState);
        var text = dimension.DisplayText;
        var command = new MoveEntitiesCommand([dimension.Id], new CadVectorD(3, 4));

        command.Execute(document);
        command.Undo(document);

        Assert.Equal(CadAssociationState.Broken, dimension.AssociationState);
        Assert.Equal(text, dimension.DisplayText);
    }

    // Switching two entities of one layer to an explicit colour makes two styles of the same name. Renaming one and
    // undoing the rename then threw "Style name already exists", leaving the undo stack stuck.
    [Fact]
    public void UndoingARenameBringsBackANameAnotherStyleShares()
    {
        var document = CadDocument.Create("Names");
        var first = document.AddLine(CadPointD.Origin, new CadPointD(1, 0));
        var second = document.AddLine(CadPointD.Origin, new CadPointD(0, 1));
        new SetEntityColorSourceCommand([first.Id, second.Id], CadColorSource.Explicit).Execute(document);
        var style = document.Styles[first.GraphicStyleId!.Value];
        var sharedName = style.Name;
        Assert.Equal(sharedName, document.Styles[second.GraphicStyleId!.Value].Name);
        var rename = new RenameStyleCommand(style.Id, "Renamed");

        rename.Execute(document);
        rename.Undo(document);

        Assert.Equal(sharedName, style.Name);
        rename.Execute(document);
        Assert.Equal("Renamed", style.Name);
    }

    private static (CadEntity, ICadCommand, Func<object>) Setup<T>(T entity, Func<T, ICadCommand> command, Func<T, object> state)
        where T : CadEntity => (entity, command(entity), () => state(entity));
}
