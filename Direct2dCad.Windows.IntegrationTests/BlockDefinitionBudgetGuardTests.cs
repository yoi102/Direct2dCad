using Direct2dCad.Db;
using Direct2dCad.Db.Cad;
using Direct2dCad.Db.Geometry;
using Direct2dCad.Rendering.Direct2D.Entities;
using Direct2dCad.Rendering.Direct2D.Hosting;
using Direct2dCad.Rendering.Direct2D.Scene;
using Vortice.Direct2D1;

namespace Direct2dCad.Windows.IntegrationTests;

public sealed class BlockDefinitionBudgetGuardTests
{
    [Fact]
    public void LayoutViewportsAtDifferentZoomsDoNotTakeTurnsRecordingWhatTheOtherEvicted()
    {
        // Two layout viewports at different zooms prepare in turn. Together their definitions exceed the budget,
        // so recording one viewport's evicts the other's. Forgetting those evictions at every zoom change made
        // each turn record what the previous turn had evicted, without end.
        using var target = new ImageSourceDirect2DResource();
        using var cache = new Direct2DBlockDefinitionCommandListCache(new Direct2DRenderStatisticsCollector());
        var document = CadDocument.Create("Definition budget");
        BlockId[] definitions = [document.CreateBlockDefinition("A", default), document.CreateBlockDefinition("B", default)];
        var records = 0;
        ID2D1CommandList? Record(Direct2DBlockDefinitionCacheRequest request, out int recordedEntityCount)
        {
            records++;
            // About 12 MB each by the cache's estimate: two viewports' worth do not fit in its 32 MB.
            recordedEntityCount = 48_000;
            var commandList = target.Context!.CreateCommandList();
            commandList.Close();
            return commandList;
        }

        Direct2DBlockDefinitionCacheRequest[] Requests(double zoom) =>
        [
            .. definitions.Select(definition => new Direct2DBlockDefinitionCacheRequest(
                new Direct2DBlockDefinitionCacheKey(definition, LayerId.Default, CadColor.White, 0,
                    BitConverter.DoubleToInt64Bits(zoom), 0, 0, false, false, false, false, true, 0, 0),
                default, zoom, 1, new HashSet<EntityId>()))
        ];
        var first = Requests(1);
        var second = Requests(4);

        cache.Prepare(first, buildStep: true, Record);
        cache.Prepare(second, buildStep: true, Record);
        var settled = records;
        for (var turn = 0; turn < 4; turn++)
        {
            cache.Prepare(first, buildStep: true, Record);
            cache.Prepare(second, buildStep: true, Record);
        }

        Assert.Equal(4, settled);
        Assert.Equal(settled, records);
        Assert.True(cache.EstimatedBytes <= Direct2DBlockDefinitionCommandListCache.CacheBudgetBytes);
    }
}
