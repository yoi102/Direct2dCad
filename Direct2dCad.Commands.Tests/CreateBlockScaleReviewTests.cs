using Direct2dCad.Commands;
using Direct2dCad.Db;
using Direct2dCad.Db.Cad;
using Direct2dCad.Db.Geometry;

namespace Direct2dCad.Commands.Tests;

public sealed class CreateBlockScaleReviewTests
{
    [Fact]
    public void CreateBlockUndoAndRedoOfScatteredEntitiesStayLinearAndExact()
    {
        // Every other entity of a large drawing: each one used to be removed from, and on undo reinserted into,
        // the owner's draw order one at a time, and undo searched the block linearly per entity. Quadratic:
        // about 16 s for these three steps at 300k entities, and minutes at a million. Growth is checked instead
        // of a time budget: 16x for 4x the drawing when quadratic.
        GrowthAssert.RoughlyLinear(40_000, count =>
        {
            var document = CadDocument.Create("Large block");
            for (var i = 0; i < count; i++)
                document.AddLine(new CadPointD(i, 0), new CadPointD(i, 1));
            var original = document.GetBlock(BlockId.ModelSpace).EntityIds.ToArray();
            var selected = original.Where((_, index) => index % 2 == 0).ToArray();
            var command = new CreateBlockCommand(selected, "Half", CadPointD.Origin, BlockId.ModelSpace, LayerId.Default);
            return () =>
            {
                command.Execute(document);
                var blockId = command.CreatedBlockId!.Value;
                Assert.Equal(selected, document.GetBlock(blockId).EntityIds);
                command.Undo(document);
                Assert.Equal(original, document.GetBlock(BlockId.ModelSpace).EntityIds
                    .Where(id => !document.GetEntity(id).IsErased));
                command.Execute(document);
                Assert.Equal(selected, document.GetBlock(blockId).EntityIds);
            };
        }, "Create, undo and redo of a block");
    }
}
