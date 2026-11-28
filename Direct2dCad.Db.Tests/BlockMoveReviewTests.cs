using Direct2dCad.Db;
using Direct2dCad.Db.Cad;
using Direct2dCad.Db.Geometry;

namespace Direct2dCad.Db.Tests;

public sealed class BlockMoveReviewTests
{
    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    [InlineData(4)]
    [InlineData(5)]
    public void BulkMoveMatchesMovingOneByOne(int seed)
    {
        var random = new Random(seed);
        for (var round = 0; round < 40; round++)
        {
            var count = random.Next(1, 40);
            var picks = Enumerable.Range(0, random.Next(1, count + 3)).Select(_ => random.Next(count)).ToArray();
            int[]? indices = random.Next(3) switch
            {
                0 => null,
                // Strictly ascending (the merge path), sometimes past the end.
                1 => picks.Select((_, i) => i * random.Next(1, 3) + random.Next(2)).ToArray(),
                // Anything else, including repeats, descending and negative indices.
                _ => picks.Select(_ => random.Next(-2, count + 4)).ToArray()
            };
            var targetEntities = random.Next(0, 6);

            var (bulk, bulkIds, bulkTarget) = Build(count, targetEntities);
            var (single, singleIds, singleTarget) = Build(count, targetEntities);
            bulk.MoveEntitiesToBlock(picks.Select(p => bulkIds[p]).ToArray(), bulkTarget, indices);
            for (var i = 0; i < picks.Length; i++)
                single.MoveEntityToBlock(singleIds[picks[i]], singleTarget, indices?[i]);

            foreach (var block in new[] { BlockId.ModelSpace, bulkTarget })
                Assert.Equal(Order(single, block), Order(bulk, block));
            Assert.All(bulk.Entities.Values, e => Assert.Equal(single.GetEntity(e.Id).OwnerBlockId, e.OwnerBlockId));
        }
    }

    [Fact]
    public void BulkMoveChecksEveryEntityBeforeMovingAny()
    {
        var document = CadDocument.Create("cycle");
        var block = document.CreateBlockDefinition("B", CadPointD.Origin);
        var line = document.AddLine(new CadPointD(0, 0), new CadPointD(1, 0));
        var reference = document.AddBlockReference(block, CadPointD.Origin);

        Assert.ThrowsAny<InvalidOperationException>(() => document.MoveEntitiesToBlock([line.Id, reference.Id], block));

        Assert.Equal(BlockId.ModelSpace, document.GetEntity(line.Id).OwnerBlockId);
        Assert.Equal([line.Id, reference.Id], document.GetBlock(BlockId.ModelSpace).EntityIds);
        Assert.Empty(document.GetBlock(block).EntityIds);
    }

    [Fact]
    public void MovingRecentEntitiesOfALargeOwnerStaysLinear()
    {
        // Drawing into a block creates each entity in model space and moves it at once; removal used to search
        // the owner's whole draw order from the front, so this was quadratic in the drawing size: moving one new
        // line per 20 existing ones grows 16x for 4x the drawing.
        GrowthAssert.RoughlyLinear(50_000, size =>
        {
            var document = CadDocument.Create("large");
            for (var i = 0; i < size; i++)
                document.AddLine(new CadPointD(i, 0), new CadPointD(i, 1));
            var block = document.CreateBlockDefinition("Target", CadPointD.Origin);
            var moves = size / 20;
            return () =>
            {
                for (var i = 0; i < moves; i++)
                {
                    var line = document.AddLine(new CadPointD(i, 2), new CadPointD(i, 3));
                    document.MoveEntityToBlock(line.Id, block);
                }
                Assert.Equal(moves, document.GetBlock(block).EntityIds.Count);
            };
        }, "Moving new lines into a block");
    }

    private static (CadDocument Document, EntityId[] Ids, BlockId Target) Build(int count, int targetEntities)
    {
        var document = CadDocument.Create("move");
        var ids = Enumerable.Range(0, count)
            .Select(i => document.AddLine(new CadPointD(i, 0), new CadPointD(i, 1)).Id)
            .ToArray();
        var target = document.CreateBlockDefinition("Target", CadPointD.Origin);
        for (var i = 0; i < targetEntities; i++)
        {
            var existing = document.AddLine(new CadPointD(i, 5), new CadPointD(i, 6));
            document.MoveEntityToBlock(existing.Id, target);
        }
        return (document, ids, target);
    }

    private static long[] Order(CadDocument document, BlockId block) =>
        document.GetBlock(block).EntityIds.Select(id => (long)id.Value).ToArray();
}
