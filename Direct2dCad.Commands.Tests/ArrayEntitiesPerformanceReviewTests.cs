using Direct2dCad.Commands;
using Direct2dCad.Db;
using Direct2dCad.Db.Cad;
using Direct2dCad.Db.Geometry;

namespace Direct2dCad.Commands.Tests;

public sealed class ArrayEntitiesPerformanceReviewTests
{
    [Fact]
    public void RectangularArrayExecutesUndoesAndRedoesLargePlacementSetCleanly()
    {
        var document = CadDocument.Create("LargeArray");
        var line = document.AddLine(new CadPointD(0, 0), new CadPointD(5, 0), LayerId.Default);
        var command = new ArrayEntitiesCommand([line.Id], rows: 25, columns: 40, spacingX: 10, spacingY: 10);

        var executeChanges = command.Execute(document);
        Assert.Equal(999, command.CreatedEntityIds.Count);
        Assert.Equal(1000, document.Entities.Values.Count(e => !e.IsErased));
        Assert.Equal(999, executeChanges.EntityChanges.Count);

        var undoChanges = command.Undo(document);
        Assert.Equal(1, document.Entities.Values.Count(e => !e.IsErased));
        Assert.Equal(999, undoChanges.EntityChanges.Count);

        var redoChanges = command.Execute(document);
        Assert.Equal(1000, document.Entities.Values.Count(e => !e.IsErased));
        Assert.Equal(999, redoChanges.EntityChanges.Count);
    }
}
