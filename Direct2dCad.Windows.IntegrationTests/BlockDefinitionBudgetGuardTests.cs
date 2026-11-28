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

        // Each build step records for at most a few milliseconds; under load a step can stop after one
        // definition, so each zoom gets the steps it needs before the alternation is measured.
        void Settle(Direct2DBlockDefinitionCacheRequest[] requests)
        {
            for (var step = 0; step < 10; step++)
            {
                var before = records;
                cache.Prepare(requests, buildStep: true, Record);
                if (records == before) return;
            }
        }
        Settle(first);
        Settle(second);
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

    [Fact]
    public void DefinitionsEvictedAtAnotherZoomAreRecordedAgainOnReturn()
    {
        // Wheel zoom Z1 -> Z2 -> Z1: Z1's definitions were evicted while Z2 was prepared. Back at Z1 (once the
        // backoff has passed) they must be recorded again rather than stay on the immediate path.
        using var target = new ImageSourceDirect2DResource();
        using var cache = new Direct2DBlockDefinitionCommandListCache(new Direct2DRenderStatisticsCollector())
        {
            BudgetEvictionRetryDelay = TimeSpan.Zero
        };
        var document = CadDocument.Create("Definition return");
        BlockId[] definitions = [document.CreateBlockDefinition("A", default), document.CreateBlockDefinition("B", default)];
        var records = 0;
        ID2D1CommandList? Record(Direct2DBlockDefinitionCacheRequest request, out int recordedEntityCount)
        {
            records++;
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

        cache.Prepare(Requests(1), buildStep: true, Record);
        cache.Prepare(Requests(1.1), buildStep: true, Record);
        var beforeReturn = records;
        cache.Prepare(Requests(1), buildStep: true, Record);
        Assert.True(records > beforeReturn);
    }

    [Fact]
    public void RealizationEvictionKeepsTheCurrentZoomsDefinitions()
    {
        // Releasing a definition the view still uses only has it recorded again, with the realizations the
        // budget just evicted. Other zooms' recordings are what the release is for.
        using var target = new ImageSourceDirect2DResource();
        using var cache = new Direct2DBlockDefinitionCommandListCache(new Direct2DRenderStatisticsCollector());
        var document = CadDocument.Create("Definition release");
        var definition = document.CreateBlockDefinition("A", default);
        var child = new EntityId(42);
        ID2D1CommandList? Record(Direct2DBlockDefinitionCacheRequest request, out int recordedEntityCount)
        {
            recordedEntityCount = 1;
            var commandList = target.Context!.CreateCommandList();
            commandList.Close();
            return commandList;
        }
        Direct2DBlockDefinitionCacheRequest[] Requests(double zoom) =>
        [
            new(new Direct2DBlockDefinitionCacheKey(definition, LayerId.Default, CadColor.White, 0,
                    BitConverter.DoubleToInt64Bits(zoom), 0, 0, false, false, true, false, true, 0, 0),
                default, zoom, 1, new HashSet<EntityId> { child })
        ];

        cache.Prepare(Requests(1), buildStep: true, Record);
        cache.MarkFrameStart();
        var oneZoom = cache.EstimatedBytes;
        cache.ReleaseRealizationUsers([child]);
        Assert.Equal(oneZoom, cache.EstimatedBytes);

        cache.Prepare(Requests(2), buildStep: true, Record);
        cache.MarkFrameStart();
        cache.ReleaseRealizationUsers([child]);
        Assert.Equal(oneZoom, cache.EstimatedBytes);
    }
}
