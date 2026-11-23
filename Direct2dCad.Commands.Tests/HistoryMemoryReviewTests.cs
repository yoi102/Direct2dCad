using System.Runtime.CompilerServices;
using Direct2dCad.Commands.Clipboard;
using Direct2dCad.Db;
using Direct2dCad.Db.Cad;
using Direct2dCad.Db.Data.Entities;
using Direct2dCad.Db.Geometry;

namespace Direct2dCad.Commands.Tests;

/// <summary>Heap measurements need a quiet process, so this collection runs alone.</summary>
[CollectionDefinition(nameof(HeapMeasurementCollection), DisableParallelization = true)]
public sealed class HeapMeasurementCollection;

[Collection(nameof(HeapMeasurementCollection))]
public sealed class HistoryMemoryReviewTests
{
    // Above the old 100,000-object cap that made the estimate jump to the whole 256 MB budget.
    private const int EntityCount = 120_000;

    [Theory]
    [InlineData("move")]
    [InlineData("rotate")]
    [InlineData("scale")]
    [InlineData("mirror")]
    [InlineData("paste")]
    public void LargeCommandEstimateTracksTheRetainedHeap(string kind)
    {
        var (document, ids) = CreateMixedDocument(EntityCount);
        Func<ICadCommand> create = kind switch
        {
            "move" => () => new MoveEntitiesCommand(ids, new CadVectorD(3.7, -1.3)),
            "rotate" => () => new RotateEntitiesCommand(ids, new CadPointD(5, 5), 0.3),
            "scale" => () => new ScaleEntitiesCommand(ids, new CadPointD(5, 5), 1.25),
            "mirror" => () => new MirrorEntitiesCommand(ids, new CadPointD(5, 5), 0.7),
            _ => () => new PasteEntitiesCommand(CadClipboardSnapshotFactory.Create(document, ids)!, new CadVectorD(1, 1)),
        };

        var (estimate, retained) = MeasureRetained(document, create, execute: kind != "paste");

        Assert.True(retained > 0, $"retained {retained}");
        Assert.InRange(estimate, retained / 2, retained * 2);
    }

    [Fact]
    public void MoveSnapshotCostsAFewBytesPerEntity()
    {
        var (document, ids) = CreateMixedDocument(EntityCount);

        var (_, retained) = MeasureRetained(document, () => new MoveEntitiesCommand(ids, new CadVectorD(3.7, -1.3)), execute: true);

        // Detached entity copies cost about 190-250 bytes per entity; the ids alone are 8.
        Assert.True(retained < ids.Length * 40L, $"{retained / (double)ids.Length:F1} bytes per entity");
    }

    [Fact]
    public void ManyDistinctObjectsAreSizedInsteadOfSaturating()
    {
        var nodes = Enumerable.Range(0, 300_000).Select(i => new Node(new double[4], null)).ToList();

        var estimate = CadCommandPayloadEstimate.Estimate(new Holder(nodes, null));

        // Per node: object 32 + two references 16, its array 24 + 32, and 8 for its list slot.
        Assert.InRange(estimate, 300_000 * 112L * 3 / 4, 300_000 * 112L * 5 / 4);
    }

    [Fact]
    public void SharedObjectsInSampledArraysAreCountedOnce()
    {
        var shared = new byte[8 * 1024 * 1024];
        var nodes = Enumerable.Range(0, 300_000).Select(i => new Node(new double[4], shared)).ToList();

        var estimate = CadCommandPayloadEstimate.Estimate(new Holder(nodes, nodes.ToArray()));

        // The second container holds the same nodes, and every node shares one buffer.
        var expected = 300_000 * 112L + 300_000 * 8L + shared.Length;
        Assert.InRange(estimate, expected * 3 / 4, expected * 5 / 4);
    }

    private sealed record Node(double[] Values, byte[]? Shared);
    private sealed record Holder(List<Node> Nodes, Node[]? Again);

    internal static (CadDocument Document, EntityId[] Ids) CreateMixedDocument(int count)
    {
        var document = CadDocument.Create("History memory");
        for (var index = 0; index < count; index++)
        {
            var (x, y) = (index % 400 * 7.31, index / 400 * 5.17);
            CadEntity _ = (index % 8) switch
            {
                0 or 1 or 2 => document.AddLine(new(x, y), new(x + 4.3, y + 1.7)),
                3 => document.AddCircle(new(x, y), 1.9),
                4 => document.AddArc(new(x, y), 2.1, 0.4, 2.3),
                5 => document.AddRectangle(CadRectD.FromXYWH(x, y, 3.3, 2.2)),
                6 => document.AddPolyline([new(x, y), new(x + 1.1, y + 2.2), new(x + 3.3, y + 0.7), new(x + 4.4, y + 3.1)]),
                _ => index % 40 == 7
                    ? document.AddSpline([new(x, y), new(x + 1.4, y + 2.6), new(x + 3.2, y + 0.4), new(x + 4.1, y + 2.9)])
                    : document.AddText("T" + index % 100, new(x, y), 1.8),
            };
        }
        return (document, [.. document.Entities.Keys]);
    }

    /// <summary>Estimate and retained heap of one command, measured with it alive and again after it is gone.</summary>
    internal static (long Estimate, long Retained) MeasureRetained(CadDocument document, Func<ICadCommand> create, bool execute)
    {
        var box = new StrongBox<ICadCommand?>();
        var estimate = Run(document, create, execute, box);
        var withCommand = Heap();
        Release(document, execute, box);
        var withoutCommand = Heap();
        return (estimate, withCommand - withoutCommand);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static long Run(CadDocument document, Func<ICadCommand> create, bool execute, StrongBox<ICadCommand?> box)
    {
        box.Value = create();
        if (execute) box.Value.Execute(document);
        return CadCommandPayloadEstimate.Estimate(box.Value);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void Release(CadDocument document, bool execute, StrongBox<ICadCommand?> box)
    {
        // Undo puts the document back to geometry of the same size before the command is dropped.
        if (execute) box.Value!.Undo(document);
        box.Value = null;
    }

    private static long Heap()
    {
        GC.Collect();
        GC.WaitForPendingFinalizers();
        GC.Collect();
        return GC.GetTotalMemory(forceFullCollection: true);
    }
}
