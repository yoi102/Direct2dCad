using Direct2dCad.Commands;
using Direct2dCad.Db;
using Direct2dCad.Db.Cad;
using Direct2dCad.Db.Data.Entities;
using Direct2dCad.Db.Geometry;

namespace Direct2dCad.Commands.Tests;

public sealed class ArrayEntitiesCommandTests
{
    [Fact]
    public void RectangularArrayPlacesOneCopyPerCellExceptTheOrigin()
    {
        var document = CadDocument.Create("Rectangular");
        var source = document.AddLine(new CadPointD(1, 0), new CadPointD(2, 0));
        var command = new ArrayEntitiesCommand([source.Id], rows: 2, columns: 3, spacingX: 10, spacingY: 20);

        command.Execute(document);

        var starts = command.CreatedEntityIds.Select(id => ((CadLine)document.GetEntity(id)).Start).OrderBy(p => p.Y).ThenBy(p => p.X);
        Assert.Equal(
            new CadPointD[] { new(11, 0), new(21, 0), new(1, 20), new(11, 20), new(21, 20) },
            starts);
    }

    [Fact]
    public void RectangularArrayUndoRedoReusesTheSameCopies()
    {
        var document = CadDocument.Create("Redo");
        var source = document.AddLine(new CadPointD(1, 0), new CadPointD(2, 0));
        var command = new ArrayEntitiesCommand([source.Id], 1, 3, 10, 0);

        command.Execute(document);
        var created = command.CreatedEntityIds.ToArray();
        command.Undo(document);
        Assert.All(created, id => Assert.True(document.GetEntity(id).IsErased));

        command.Execute(document);

        Assert.Equal(created, command.CreatedEntityIds);
        Assert.All(created, id => Assert.False(document.GetEntity(id).IsErased));
        Assert.Equal(new CadPointD(21, 0), ((CadLine)document.GetEntity(created[^1])).Start);
        Assert.Equal(3, document.Entities.Count);
    }

    [Theory]
    [InlineData(1, 2, 0, 5)]
    [InlineData(1, 2, double.NaN, 5)]
    [InlineData(2, 1, 5, 0)]
    [InlineData(2, 1, 5, double.PositiveInfinity)]
    [InlineData(1, 1, 5, 5)]
    [InlineData(0, 2, 5, 5)]
    [InlineData(2, 0, 5, 5)]
    [InlineData(1001, 1, 5, 5)]
    [InlineData(1, 1001, 5, 5)]
    [InlineData(101, 100, 5, 5)]
    public void RectangularArrayRejectsInvalidCountsAndSpacing(int rows, int columns, double spacingX, double spacingY)
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => new ArrayEntitiesCommand([new EntityId(1)], rows, columns, spacingX, spacingY));
    }

    [Theory]
    [InlineData(1, 2, 5, 0)]
    [InlineData(2, 1, 0, 5)]
    [InlineData(1000, 1, 0, 5)]
    [InlineData(1, 1000, 5, 0)]
    [InlineData(100, 100, 5, 5)]
    public void RectangularArrayAcceptsZeroSpacingOnASingleRowOrColumnAndTheLimits(int rows, int columns, double spacingX, double spacingY)
    {
        _ = new ArrayEntitiesCommand([new EntityId(1)], rows, columns, spacingX, spacingY);
    }

    [Fact]
    public void ArrayRejectsAnEmptySelectionAndTooManyResultingEntities()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => new ArrayEntitiesCommand([], 2, 2, 5, 5));
        Assert.Throws<ArgumentOutOfRangeException>(() => new ArrayEntitiesCommand([new EntityId(1), new EntityId(2)], 100, 51, 5, 5));
        _ = new ArrayEntitiesCommand([new EntityId(1), new EntityId(2)], 100, 50, 5, 5);
    }

    [Fact]
    public void FullCirclePolarArraySpreadsCopiesEvenlyAndRotatesThem()
    {
        var document = CadDocument.Create("Polar");
        var source = document.AddLine(new CadPointD(1, 0), new CadPointD(2, 0));
        var command = new ArrayEntitiesCommand([source.Id], CadPointD.Origin, 4, Math.PI * 2);

        command.Execute(document);

        var lines = command.CreatedEntityIds.Select(id => (CadLine)document.GetEntity(id)).ToArray();
        AssertPoints(lines.Select(line => line.Start), new(0, 1), new(-1, 0), new(0, -1));
        AssertPoints(lines.Select(line => line.End), new(0, 2), new(-2, 0), new(0, -2));
    }

    [Theory]
    [InlineData(Math.PI)]
    [InlineData(-Math.PI)]
    public void PartialPolarArrayPlacesTheLastCopyAtTheEndOfTheSweep(double sweep)
    {
        var document = CadDocument.Create("Partial polar");
        var source = document.AddLine(new CadPointD(1, 0), new CadPointD(2, 0));
        var command = new ArrayEntitiesCommand([source.Id], CadPointD.Origin, 3, sweep);

        command.Execute(document);

        var starts = command.CreatedEntityIds.Select(id => ((CadLine)document.GetEntity(id)).Start);
        AssertPoints(starts, new(0, Math.Sign(sweep)), new(-1, 0));
    }

    [Fact]
    public void PolarArrayWithoutRotationTranslatesCopiesAroundTheCentre()
    {
        var document = CadDocument.Create("Polar move");
        var source = document.AddLine(new CadPointD(1, 0), new CadPointD(2, 0));
        var command = new ArrayEntitiesCommand([source.Id], CadPointD.Origin, 2, Math.PI, rotateCopies: false);

        command.Execute(document);

        var copy = (CadLine)document.GetEntity(Assert.Single(command.CreatedEntityIds));
        Assert.Equal(-2, copy.Start.X, 9);
        Assert.Equal(0, copy.Start.Y, 9);
        Assert.Equal(-1, copy.End.X, 9);
        Assert.Equal(0, copy.End.Y, 9);
    }

    [Fact]
    public void PolarArrayOfAnUnrotatableEntityFailsBeforeCopyingUnlessRotationIsOff()
    {
        var document = CadDocument.Create("Polar ole");
        var ole = document.AddOleObject(CadRectD.FromLTRB(1, 0, 3, 1), [1, 2, 3]);

        Assert.Throws<NotSupportedException>(() => new ArrayEntitiesCommand([ole.Id], CadPointD.Origin, 3, Math.PI).Execute(document));
        Assert.Single(document.Entities);

        var moved = new ArrayEntitiesCommand([ole.Id], CadPointD.Origin, 3, Math.PI, rotateCopies: false);
        moved.Execute(document);
        Assert.Equal(2, moved.CreatedEntityIds.Count);
    }

    [Theory]
    [InlineData(0.0)]
    [InlineData(1e-11)]
    [InlineData(Math.PI * 2 + 1e-6)]
    [InlineData(-Math.PI * 3)]
    [InlineData(double.NaN)]
    public void PolarArrayRejectsInvalidSweeps(double sweep)
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => new ArrayEntitiesCommand([new EntityId(1)], CadPointD.Origin, 3, sweep));
    }

    [Fact]
    public void PolarArrayRejectsANonFiniteCentreAndTooFewCopies()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => new ArrayEntitiesCommand([new EntityId(1)], new CadPointD(double.NaN, 0), 3, Math.PI));
        Assert.Throws<ArgumentOutOfRangeException>(() => new ArrayEntitiesCommand([new EntityId(1)], new CadPointD(0, double.NaN), 3, Math.PI));
        Assert.Throws<ArgumentOutOfRangeException>(() => new ArrayEntitiesCommand([new EntityId(1)], CadPointD.Origin, 1, Math.PI));
    }

    [Fact]
    public void ArrayRejectsLockedEntitiesAndMixedOwnersWithoutCreatingCopies()
    {
        var document = CadDocument.Create("Array errors");
        var line = document.AddLine(new CadPointD(1, 0), new CadPointD(2, 0));
        var locked = document.AddLine(new CadPointD(1, 1), new CadPointD(2, 1));
        locked.SetLocked(true);
        var blockId = document.CreateBlockDefinition("Block", CadPointD.Origin);
        var inBlock = document.AddLine(new CadPointD(1, 2), new CadPointD(2, 2));
        document.MoveEntityToBlock(inBlock.Id, blockId);

        Assert.Throws<InvalidOperationException>(() => new ArrayEntitiesCommand([line.Id, locked.Id], 1, 2, 5, 0).Execute(document));
        Assert.Throws<InvalidOperationException>(() => new ArrayEntitiesCommand([line.Id, inBlock.Id], 1, 2, 5, 0).Execute(document));

        Assert.Equal(3, document.Entities.Count);
    }

    [Fact]
    public void RectangularArrayChecksAllExtremeCornerPlacementsForOverflow()
    {
        var document = CadDocument.Create("Array corner overflow");
        // Starts past CoordinateLimit; the final (1, 1) cell pulls both axes back inside the limit,
        // while the (0, 1) and (1, 0) cells remain outside the limit and must still be rejected.
        var line = document.AddLine(new CadPointD(5e307, 5e307), new CadPointD(5e307, 5e307));

        Assert.Throws<CadTransformRangeException>(() =>
            new ArrayEntitiesCommand([line.Id], rows: 2, columns: 2, spacingX: -2e307, spacingY: -2e307).Execute(document));
        Assert.Single(document.Entities);
    }

    private static void AssertPoints(IEnumerable<CadPointD> actual, params CadPointD[] expected)
    {
        var points = actual.ToArray();
        Assert.Equal(expected.Length, points.Length);
        for (var i = 0; i < expected.Length; i++)
        {
            Assert.Equal(expected[i].X, points[i].X, 9);
            Assert.Equal(expected[i].Y, points[i].Y, 9);
        }
    }
}
