using Direct2dCad.ChangeTracking;
using Direct2dCad.Db;
using Direct2dCad.Db.Cad;
using Direct2dCad.Db.Data.Entities;
using Direct2dCad.Db.Geometry;
using Direct2dCad.Rendering;
using Direct2dCad.Rendering.Direct2D.Hosting;
using Direct2dCad.Rendering.Direct2D.Resources;
using Direct2dCad.Rendering.Direct2D.Scene;

namespace Direct2dCad.Windows.IntegrationTests;

[Collection("Native zoom pixel comparisons")]
public sealed class Direct2DPrecisionCacheRegressionTests
{
    [Fact]
    public void UnreferencedFarDefinitionKeepsNormalOwnerSceneAndChunkCachesEnabled()
    {
        using var fixture = new CacheFixture();
        var document = CadDocument.Create("Unreferenced far definition");
        for (var i = 0; i < 1200; i++)
            document.AddLine(new(i % 40, i / 40), new(i % 40 + .5, i / 40));
        var farDefinition = document.CreateBlockDefinition("Unused", new(1_000_000, 1_000_000));
        var far = document.AddLine(new(1_000_000, 1_000_000), new(1_000_000.01, 1_000_000));
        document.MoveEntityToBlock(far.Id, farDefinition);
        fixture.Resources.RebuildAll(document);
        Assert.True(fixture.Resources.HasLocalGeometry);
        var viewport = Viewport();
        var options = Options();
        using var order = new Direct2DEntityOrderCache();
        using var chunks = new Direct2DCommandListChunkCache(fixture.Resources, order, fixture.Statistics);
        using var tiles = new Direct2DSceneTileCache(fixture.Resources, fixture.Statistics);
        for (var step = 0; step < 300; step++)
        {
            var pendingChunks = chunks.Prepare(fixture.Target.Context!, document, viewport, options,
                order.GetOrderedEntities(document, BlockId.ModelSpace), 1200,
                static (_, _, _, _, _) => { }, true);
            var pendingTiles = tiles.Prepare(fixture.Target.Context!, document, viewport, options, 1200,
                static (_, _, _, _) => true, true);
            if (!pendingChunks && !pendingTiles) break;
        }
        Assert.True(chunks.EstimatedBytes > 0);
        Assert.True(tiles.EstimatedBytes > 0);
        Assert.True(chunks.CanReplayCompletely(document, viewport, options));
        Assert.True(tiles.CanDrawCompletely(viewport, options));
    }

    [Fact]
    public void UnreferencedFarDefinitionKeepsNormalBlockDefinitionCacheEnabled()
    {
        var document = CadDocument.Create("Mixed block definitions");
        var nearDefinition = document.CreateBlockDefinition("Near", CadPointD.Origin);
        var nearLine = document.AddLine(new(-4, 0), new(4, 0));
        document.MoveEntityToBlock(nearLine.Id, nearDefinition);
        document.AddBlockReference(nearDefinition, new(-15, 0));
        document.AddBlockReference(nearDefinition, new(15, 0));
        var farDefinition = document.CreateBlockDefinition("Unused", new(1_000_000, 1_000_000));
        var farLine = document.AddLine(new(1_000_000, 1_000_000), new(1_000_000.01, 1_000_000));
        document.MoveEntityToBlock(farLine.Id, farDefinition);
        using var host = Host(document, Viewport(), new CadRenderResourceBudget());
        Prepare(host);
        host.Render(CadRenderInvalidation.Full);
        Assert.True(host.RenderStatistics.BlockDefinitionCacheBytes > 0);
        Assert.True(host.RenderStatistics.BlockDefinitionCommandListReplayCount >= 2);
    }

    [Fact]
    public void DefinitionPrecisionFollowsNestedReferencesAndGeometryChanges()
    {
        using var fixture = new CacheFixture();
        var document = CadDocument.Create("Scoped precision");
        // Base points at the origin, so moving the far line home also brings the nested reference home.
        var farDefinition = document.CreateBlockDefinition("Far", CadPointD.Origin);
        var far = document.AddLine(new(1_000_000, 1_000_000), new(1_000_000.01, 1_000_000));
        document.MoveEntityToBlock(far.Id, farDefinition);
        var parent = document.CreateBlockDefinition("Nested", CadPointD.Origin);
        document.AddBlockReference(farDefinition, CadPointD.Origin, ownerBlockId: parent);
        document.AddBlockReference(parent, new(5000, 0));
        fixture.Resources.RebuildAll(document);
        Assert.True(fixture.Resources.RequiresPrecision(document, farDefinition));
        Assert.True(fixture.Resources.RequiresPrecision(document, parent));
        far.SetGeometry(CadPointD.Origin, new(.01, 0));
        document.RefreshBlockReferenceBounds();
        fixture.Resources.ApplyChanges(document, CadDocumentChangeSet.ForEntity(far.Id, CadEntityChangeKind.Geometry));
        Assert.False(fixture.Resources.RequiresPrecision(document, farDefinition));
        Assert.False(fixture.Resources.RequiresPrecision(document, parent));
    }

    [Theory]
    [InlineData(1_000_000, 1.0, false)]
    [InlineData(1_000_000, 64.0, false)]
    [InlineData(100_000_000, 1.0, false)]
    [InlineData(1_000_000, 64.0, true)]
    [InlineData(100_000_000, 1.0, true)]
    public void FarScenesReplayRetainedCachesWithTheSamePixelsAsAtTheOrigin(double offset, double zoom, bool bypassTiles)
    {
        // Hiding an entity inside an unused definition cannot be expressed as tile regions, so the frame
        // takes the chunk path, and since no chunk depends on that entity every chunk is replayed.
        byte[] Render(double sceneOffset)
        {
            var document = CreateMixedScene(sceneOffset, out var unusedDefinitionChild);
            var viewport = Viewport();
            viewport.SetView(zoom, new(48 - (sceneOffset + 20) * zoom, 48 + (sceneOffset + 15) * zoom));
            using var host = Host(document, viewport, new CadRenderResourceBudget());
            if (bypassTiles)
                host.SetRenderOptions(Options(hidden: new HashSet<EntityId> { unusedDefinitionChild }));
            Prepare(host);
            host.Render(CadRenderInvalidation.Full);
            var statistics = host.RenderStatistics;
            if (bypassTiles)
                Assert.True(statistics.CommandListReplayCount > 0);
            else
            {
                Assert.True(statistics.TileReplayCount > 0);
                Assert.Equal(0, statistics.EntitySubmissionCount);
            }
            return host.CaptureBackBufferPixels();
        }

        var near = Render(0);
        Assert.Contains(near.Where((_, i) => i % 4 == 2), value => value > 0);
        Assert.Equal(near, Render(offset));
    }

    [Fact]
    public void MovingContentAcrossThePrecisionBoundaryReplansItsChunks()
    {
        using var fixture = new CacheFixture();
        var document = CadDocument.Create("Boundary crossing");
        var lines = new List<CadLine>();
        for (var i = 0; i < 1200; i++)
            lines.Add(document.AddLine(new(i % 40, i / 40), new(i % 40 + .5, i / 40)));
        fixture.Resources.RebuildAll(document);
        var viewport = Viewport();
        var options = Options();
        using var order = new Direct2DEntityOrderCache();
        using var chunks = new Direct2DCommandListChunkCache(fixture.Resources, order, fixture.Statistics);
        void PrepareChunks()
        {
            for (var step = 0; step < 300; step++)
            {
                if (!chunks.Prepare(fixture.Target.Context!, document, viewport, options,
                        order.GetOrderedEntities(document, BlockId.ModelSpace), 1200,
                        static (_, _, _, _, _) => { }, true))
                    return;
            }
        }

        PrepareChunks();
        Assert.True(chunks.CanReplayCompletely(document, viewport, options));
        // Recording the moved line with its near neighbours would rebase them in float; the
        // owner is replanned so both groups are recorded again.
        var moved = lines[600];
        moved.SetGeometry(new(1_000_000, 1_000_000), new(1_000_000.5, 1_000_000));
        var changes = CadDocumentChangeSet.ForEntity(moved.Id, CadEntityChangeKind.Geometry);
        chunks.ApplyChanges(document, changes);
        fixture.Resources.ApplyChanges(document, changes);
        PrepareChunks();
        Assert.True(chunks.CanReplayCompletely(document, viewport, options));
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public void ReferencedFarDefinitionsKeepOriginPixelsInModelAndPaperOwners(bool nested, bool paper)
    {
        byte[] Render(double coordinate)
        {
            var document = CadDocument.Create("Visible rebased definition");
            document.GetLayer(LayerId.Default).SetColor(CadColor.Red);
            var definition = document.CreateBlockDefinition("Source", new(coordinate, coordinate));
            var line = document.AddLine(new(coordinate, coordinate), new(coordinate + .01, coordinate));
            line.SetLineWeight(new(2));
            document.MoveEntityToBlock(line.Id, definition);
            if (nested)
            {
                var parent = document.CreateBlockDefinition("Parent", CadPointD.Origin);
                document.AddBlockReference(definition, CadPointD.Origin, ownerBlockId: parent);
                definition = parent;
            }
            var owner = paper ? BlockId.PaperSpace : BlockId.ModelSpace;
            document.AddBlockReference(definition, new(-.02, 0), ownerBlockId: owner);
            document.AddBlockReference(definition, new(.02, 0), ownerBlockId: owner);
            var viewport = Viewport();
            viewport.SetView(1000, new(48, 48));
            using var host = Host(document, viewport, new CadRenderResourceBudget());
            host.SetRenderOptions(Options(owner));
            Prepare(host);
            host.Render(CadRenderInvalidation.Full);
            if (coordinate != 0) Assert.Equal(0, host.RenderStatistics.BlockDefinitionCacheBytes);
            return host.CaptureBackBufferPixels();
        }
        var near = Render(0);
        Assert.Contains(near.Where((_, i) => i % 4 == 2), value => value > 0);
        Assert.Equal(near, Render(1_000_000));
    }

    [Fact]
    public void BulkDeletionRefreshesOnlyTheDefinitionsThatOwnedTheDeletedEntities()
    {
        using var fixture = new CacheFixture();
        var document = CadDocument.Create("Bulk deletion");
        var farDefinition = document.CreateBlockDefinition("Far", CadPointD.Origin);
        var far = document.AddLine(new(1_000_000, 1_000_000), new(1_000_000.01, 1_000_000));
        document.MoveEntityToBlock(far.Id, farDefinition);
        var parent = document.CreateBlockDefinition("Nested", CadPointD.Origin);
        document.AddBlockReference(farDefinition, CadPointD.Origin, ownerBlockId: parent);
        document.AddBlockReference(parent, new(5000, 0));
        var otherFar = document.CreateBlockDefinition("Other far", CadPointD.Origin);
        document.MoveEntityToBlock(document.AddLine(new(2_000_000, 0), new(2_000_000.01, 0)).Id, otherFar);
        document.AddBlockReference(otherFar, CadPointD.Origin);
        var modelLines = Enumerable.Range(0, 2000).Select(i => document.AddLine(new(i, 0), new(i, 1)).Id).ToArray();
        fixture.Resources.RebuildAll(document);
        Assert.True(fixture.Resources.RequiresPrecision(document, parent));
        Assert.True(fixture.Resources.RequiresPrecision(document, otherFar));

        // One change set: the far child of a nested definition plus many model-space entities.
        EntityId[] deleted = [.. modelLines, far.Id];
        foreach (var id in deleted)
            document.RemoveEntity(id);
        document.RefreshBlockReferenceBounds();
        fixture.Resources.ApplyChanges(document, CadDocumentChangeSet.ForEntities(deleted, CadEntityChangeKind.Deleted));

        Assert.False(fixture.Resources.RequiresPrecision(document, farDefinition));
        Assert.False(fixture.Resources.RequiresPrecision(document, parent));
        Assert.True(fixture.Resources.RequiresPrecision(document, otherFar));
    }

    [Fact]
    public void DirectRebuildAndRemovalRefreshDefinitionPrecision()
    {
        using var fixture = new CacheFixture();
        var document = CadDocument.Create("Direct resource updates");
        var definition = document.CreateBlockDefinition("Definition", CadPointD.Origin);
        var line = document.AddLine(CadPointD.Origin, new(.01, 0));
        document.MoveEntityToBlock(line.Id, definition);
        document.AddBlockReference(definition, CadPointD.Origin);
        fixture.Resources.RebuildAll(document);
        Assert.False(fixture.Resources.RequiresPrecision(document, definition));
        line.SetGeometry(new(1_000_000, 1_000_000), new(1_000_000.01, 1_000_000));
        document.GetBlock(definition).SetBasePoint(new(1_000_000, 1_000_000));
        document.RefreshBlockReferenceBounds();
        fixture.Resources.RebuildEntityResources(document, line.Id);
        Assert.True(fixture.Resources.RequiresPrecision(document, definition));
        document.RemoveEntity(line.Id);
        document.RefreshBlockReferenceBounds();
        fixture.Resources.RemoveEntity(line.Id);
        Assert.False(fixture.Resources.RequiresPrecision(document, definition));
    }

    [Theory]
    [InlineData(0, 0)]
    [InlineData(1_000_000, 0)]
    [InlineData(100_000_000, .4)]
    public void ImageBudgetEvictionPreservesPixelsAfterRepeatedFramesMoveAndPayloadReplacement(double coordinate, double rotation)
    {
        var document = CadDocument.Create("Rebased image eviction");
        var image = document.AddImage(CadRectD.FromXYWH(coordinate - 20, coordinate - 20, 40, 40),
            64, 64, 256, ImagePixels(0), rotationRadians: rotation);
        var viewport = Viewport(coordinate);
        using var reference = Host(document, viewport, new CadRenderResourceBudget());
        using var constrained = Host(document, viewport, new CadRenderResourceBudget(4096, 4096));
        VerifyFrames();
        image.SetBounds(image.FrameBounds.Translate(new CadVectorD(5, -3)));
        Apply(CadEntityChangeKind.Geometry);
        VerifyFrames();
        image.SetImageData(64, 64, 256, ImagePixels(53));
        Apply(CadEntityChangeKind.EmbeddedData);
        VerifyFrames();

        void Apply(CadEntityChangeKind kind)
        {
            var changes = CadDocumentChangeSet.ForEntity(image.Id, kind);
            reference.ApplyChanges(document, changes);
            constrained.ApplyChanges(document, changes);
        }
        void VerifyFrames()
        {
            reference.Render(CadRenderInvalidation.Full);
            var expected = reference.CaptureBackBufferPixels();
            Assert.Contains(expected.Where((_, i) => i % 4 != 3), value => value > 0);
            for (var frame = 0; frame < 3; frame++)
            {
                constrained.Render(CadRenderInvalidation.Full);
                Assert.Equal(expected, constrained.CaptureBackBufferPixels());
                Assert.True(constrained.RenderStatistics.GpuCacheEvictionCount > 0);
                // The image the frame drew is kept (it would be uploaded again for the next); nothing else is.
                Assert.InRange(constrained.ResourceStatistics.EstimatedRetainedCacheBytes, 0, 4096 + 64 * 64 * 4);
            }
        }
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public void ReferenceSpanningFarDefinitionContentStaysImmediateInsideCachedTiles(bool directRebuild, bool nested)
    {
        // The reference spans the origin and a point a million units away, which no single anchor can
        // serve. It stays on the immediate path while the rest of the scene is cached, before and after
        // its far source moves into an unused definition.
        var document = CadDocument.Create("Owner transfer precision recovery");
        for (var i = 0; i < 1200; i++)
            document.AddLine(new(i % 40, i / 40), new(i % 40 + .5, i / 40));
        var definition = document.CreateBlockDefinition("Referenced", CadPointD.Origin);
        var near = document.AddLine(CadPointD.Origin, new(10, 0));
        var far = document.AddLine(new(1_000_000, 1_000_000), new(1_000_000.01, 1_000_000));
        document.MoveEntityToBlock(near.Id, definition);
        document.MoveEntityToBlock(far.Id, definition);
        var referenced = definition;
        if (nested)
        {
            referenced = document.CreateBlockDefinition("Parent", CadPointD.Origin);
            document.AddBlockReference(definition, CadPointD.Origin, ownerBlockId: referenced);
        }
        document.AddBlockReference(referenced, CadPointD.Origin);
        var unused = document.CreateBlockDefinition("Unused", CadPointD.Origin);
        using var host = Host(document, Viewport(), new CadRenderResourceBudget());
        using var immediate = Host(document, Viewport(), new CadRenderResourceBudget());
        void AssertCachedFrameMatchesImmediate()
        {
            Prepare(host);
            host.Render(CadRenderInvalidation.Full);
            immediate.Render(CadRenderInvalidation.Full);
            Assert.True(host.RenderStatistics.SceneTileCacheBytes > 0);
            Assert.True(host.RenderStatistics.TileReplayCount > 0);
            Assert.Equal(0, immediate.RenderStatistics.TileReplayCount);
            Assert.Equal(immediate.CaptureBackBufferPixels(), host.CaptureBackBufferPixels());
        }

        AssertCachedFrameMatchesImmediate();
        document.MoveEntityToBlock(far.Id, unused);
        document.RefreshBlockReferenceBounds();
        var changes = CadDocumentChangeSet.ForEntity(far.Id, CadEntityChangeKind.Geometry);
        if (directRebuild)
        {
            host.RebuildEntity(document, far.Id);
            immediate.RebuildEntity(document, far.Id);
        }
        else
        {
            host.ApplyChanges(document, changes);
            immediate.ApplyChanges(document, changes);
        }
        AssertCachedFrameMatchesImmediate();
    }

    private static CadDocument CreateMixedScene(double offset, out EntityId unusedDefinitionChild)
    {
        var document = CadDocument.Create("Rebased scene");
        document.GetLayer(LayerId.Default).SetColor(CadColor.Red);
        var definition = document.CreateBlockDefinition("Mark", CadPointD.Origin);
        document.MoveEntityToBlock(document.AddLine(new(-.4, -.4), new(.4, .4)).Id, definition);
        document.MoveEntityToBlock(document.AddCircle(CadPointD.Origin, .3).Id, definition);
        var unused = document.CreateBlockDefinition("Unused", CadPointD.Origin);
        unusedDefinitionChild = document.AddLine(CadPointD.Origin, new(1, 1)).Id;
        document.MoveEntityToBlock(unusedDefinitionChild, unused);
        for (var i = 0; i < 1200; i++)
        {
            var x = offset + i % 40 + .3;
            var y = offset + i / 40 + .3;
            CadEntity entity = (i % 3) switch
            {
                0 => document.AddLine(new(x, y), new(x + .55, y + .25)),
                1 => document.AddCircle(new(x + .2, y + .2), .17),
                _ => document.AddBlockReference(definition, new(x + .5, y + .5), scaleX: .4, scaleY: .4)
            };
        }
        return document;
    }

    private static byte[] ImagePixels(int shift)
    {
        var pixels = new byte[64 * 64 * 4];
        for (var y = 0; y < 64; y++)
            for (var x = 0; x < 64; x++)
            {
                var i = (y * 64 + x) * 4;
                pixels[i] = (byte)((x * 3 + shift) % 256);
                pixels[i + 1] = (byte)((y * 3 + shift) % 256);
                pixels[i + 2] = (byte)((x * 2 + y * 2 + shift) % 256);
                pixels[i + 3] = 255;
            }
        return pixels;
    }

    private static CadViewport Viewport(double coordinate = 0)
    {
        var viewport = new CadViewport();
        viewport.SetSize(96, 96);
        viewport.SetView(1, new(48 - coordinate, 48 + coordinate));
        return viewport;
    }

    private static CadRenderOptions Options(BlockId? owner = null, IReadOnlySet<EntityId>? hidden = null) => new()
    {
        ActiveOwnerBlockId = owner ?? BlockId.ModelSpace,
        DrawGrid = false, DrawOrigin = false, DrawGripHandles = false,
        IsAntialiasingEnabled = false, IsLevelOfDetailEnabled = false,
        EnableGeometryRealizations = false,
        HiddenEntityIds = hidden ?? CadRenderOptions.NoHiddenEntities
    };

    private static Direct2DImageRenderHost Host(CadDocument document, CadViewport viewport, CadRenderResourceBudget budget)
    {
        var host = new Direct2DImageRenderHost(null, budget);
        host.AttachImageSource(new ImageSource());
        host.SetSize(96, 96);
        host.SetScene(document, viewport, prepareResourcesInBackground: false);
        host.SetRenderOptions(Options());
        return host;
    }

    private static void Prepare(Direct2DImageRenderHost host)
    {
        var pending = true;
        for (var step = 0; step < 500 && pending; step++)
        {
            pending = host.PrepareRenderCacheStep();
            if (pending) Thread.Sleep(1);
        }
        Assert.False(pending);
    }

    private sealed class ImageSource : ID3D11ImageSource
    {
        public int SurfaceWidth => 96;
        public int SurfaceHeight => 96;
        public void SetSize(int width, int height) { }
        public void SetSurface(nint surface9Ptr) { }
        public void Present(Action presentAction, IReadOnlyList<IntRect>? dirtyRects = null) => presentAction();
        public void Invalidate() { }
        public void Invalidate(IntRect dirtyRect) { }
        public void Invalidate(IReadOnlyList<IntRect> dirtyRects) { }
    }

    private sealed class CacheFixture : IDisposable
    {
        public ImageSourceDirect2DResource Target { get; } = new();
        private readonly Direct2DStyleResourceCache _styles = new();
        private readonly Direct2DTextFormatResourceCache _text = new();
        public Direct2DRenderStatisticsCollector Statistics { get; } = new();
        public Direct2DResourceCache Resources { get; }
        public CacheFixture()
        {
            _styles.Reset(Target.Factory, Target.Context);
            _text.Reset(Target.DwriteFactory);
            Resources = new(_styles, _text, Statistics, Target.Factory, Target.DwriteFactory, Target.Context);
        }
        public void Dispose()
        {
            Resources.Dispose();
            _text.Dispose();
            _styles.Dispose();
            Target.Dispose();
        }
    }
}
